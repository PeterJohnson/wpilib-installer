using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class PerformanceContractTests
{
    static void Require(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
    }

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return;
        }
        throw new Exception("Invalid content was accepted");
    }

    static JsonObject Record(byte[] bytes) =>
        new() { ["size"] = (long)bytes.Length, ["sha256"] = Storage.Hash(bytes) };

    static void Zip(string path, params (string Name, byte[] Bytes)[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
            output.Write(bytes);
        }
    }

    public static async Task Run()
    {
        // Python-compatible scalar ordering differs from UTF-16 ordering here.
        var json = JsonNode.Parse(
            """{"😀":1,"\ue000":2,"a":"é\n\"\\\u0000","a!":[true,false,null,-9223372036854775808,18446744073709551615]}"""
        )!;
        var expected =
            """{"a":"\u00e9\n\"\\\u0000","a!":[true,false,null,-9223372036854775808,18446744073709551615],"\ue000":2,"\ud83d\ude00":1}""";
        Require(
            Encoding.ASCII.GetString(Archive.Canonical(json)) == expected,
            "Canonical signature bytes changed"
        );
        Reject(() => Archive.Canonical(JsonNode.Parse("{\"number\":1.5}")!));

        using var work = new Workspace();
        var malformed = Path.Combine(work.Path, "malformed.zip");
        File.WriteAllText(malformed, "not a ZIP directory");
        Reject(() =>
        {
            using var archive = new BundleArchive(malformed);
        });
        using (new FileStream(malformed, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // A constructor failure must release the input handle, including on Windows.
        }
        var source = Path.Combine(work.Path, "source");
        var destination = Path.Combine(work.Path, "destination");
        var bytes = Encoding.UTF8.GetBytes("authenticated copied bytes");
        File.WriteAllBytes(source, bytes);
        Files.CopyVerified(source, destination, Record(bytes));
        foreach (
            var bad in new[]
            {
                bytes[..^1],
                bytes.Concat(new byte[] { 0 }).ToArray(),
                bytes.Select(b => (byte)(b ^ 1)).ToArray(),
            }
        )
        {
            File.WriteAllBytes(source, bad);
            Reject(() => Files.CopyVerified(source, destination, Record(bytes)));
            Require(
                File.ReadAllBytes(destination).SequenceEqual(bytes),
                "Failed verification replaced the destination"
            );
            Require(
                !Directory.EnumerateFiles(work.Path, "*.tmp").Any(),
                "Failed verification retained a temporary copy"
            );
        }

        var zipPath = Path.Combine(work.Path, "bundle.zip");
        Zip(
            zipPath,
            ("bundle/registry.json", "{}"u8.ToArray()),
            ("bundle/repos/test/selected.zip", bytes),
            ("bundle/repos/test/unselected.zip", "corrupt"u8.ToArray())
        );
        using (var archive = new BundleArchive(zipPath))
        {
            var metadata = Path.Combine(work.Path, "metadata.json");
            archive.Metadata("registry.json", metadata);
            Require(File.ReadAllText(metadata) == "{}", "Metadata could not be read independently");
            archive.Materialize("repos/test/selected.zip", destination, Record(bytes));
            // Corruption in an unselected archive is deferred, never treated as verified.
            Reject(() =>
                archive.Materialize("repos/test/unselected.zip", destination, Record(bytes))
            );
            Require(
                File.ReadAllBytes(destination).SequenceEqual(bytes),
                "Bad payload replaced verified staging"
            );
        }
        int index = 0;
        foreach (
            var names in new[]
            {
                new[] { "bundle/../escape", "bundle/registry.json" },
                new[] { "bundle/file", "bundle/file/child" },
                new[] { "bundle/file", "bundle/FILE" },
                new[] { "bundle/file", "other/file" },
            }
        )
        {
            var invalid = Path.Combine(work.Path, $"invalid-{index++}.zip");
            Zip(invalid, names.Select(n => (n, bytes)).ToArray());
            Reject(() =>
            {
                using var archive = new BundleArchive(invalid);
            });
        }
        var oversized = Path.Combine(work.Path, "oversized.zip");
        Zip(oversized, ("bundle/registry.json", new byte[Storage.Limit + 1]));
        using (var archive = new BundleArchive(oversized))
        {
            Reject(() => archive.Metadata("registry.json", destination));
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0,
            peak = 0;
        var concurrencyGate = new object();
        var batch = TransferBatch.ForEach(Enumerable.Range(0, 12), async _ =>
        {
            int count = Interlocked.Increment(ref active);
            lock (concurrencyGate)
            {
                peak = Math.Max(peak, count);
            }
            if (count == 4)
                started.TrySetResult();
            await release.Task;
            Interlocked.Decrement(ref active);
        });
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Require(
                Volatile.Read(ref active) == 4,
                "Transfers did not respect the concurrency bound"
            );
        }
        finally
        {
            release.TrySetResult();
        }
        await batch;
        Require(peak == 4, "Transfers ran serially or exceeded their bound");

        using var objects = new TransferBatch();
        active = 0;
        await TransferBatch.ForEach(Enumerable.Range(0, 12), _ =>
            objects.Object("same-digest", async () =>
            {
                Require(Interlocked.Increment(ref active) == 1, "Same-digest transfers raced");
                await Task.Yield();
                Interlocked.Decrement(ref active);
            })
        );
        try
        {
            await objects.Object("same-digest", () => throw new IOException("transfer failed"));
        }
        catch (IOException) { }
        await objects
            .Object("same-digest", () => Task.CompletedTask)
            .WaitAsync(TimeSpan.FromSeconds(15));
        Console.WriteLine(
            "Passed canonical bytes, streaming verification, lazy bundle and bounded transfer contracts"
        );
    }
}
