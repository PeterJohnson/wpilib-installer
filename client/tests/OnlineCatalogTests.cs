using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class OnlineCatalogTests
{
    public static async Task Run()
    {
        var invalid = new Request
        {
            Command = "install",
            Online = true,
            ReuseCatalogForPreview = true,
        };
        try
        {
            await Installation.Execute(invalid, _ => { });
            throw new Exception("A modifying operation reused review metadata");
        }
        catch (IOException) { }
        try
        {
            CoordinatorRequest.Encode(invalid);
            throw new Exception("Coordinator silently discarded review-only policy");
        }
        catch (IOException) { }
        var directory = Path.Combine(
            Path.GetTempPath(),
            "wpilib-catalog-test-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            var state = Path.Combine(directory, "state");
            var origin = Path.Combine(directory, "origin");
            Directory.CreateDirectory(Path.Combine(origin, "metadata"));
            Directory.CreateDirectory(Path.Combine(origin, "targets"));
            var root = Archive.Canonical(
                new JsonObject { ["signed"] = new JsonObject { ["version"] = 1 } }
            );
            // Exercise the transport adapter separately from signature verification;
            // the native online suite supplies real signed/rotated/expired metadata.
            using var online = new Online(root, origin, state, "live", 1024);
            byte[] original = "{\"catalog\":1}"u8.ToArray();
            var name = Storage.Hash(original) + ".catalog.json";
            var source = Path.Combine(origin, "targets", name);
            File.WriteAllBytes(source, original);
            Require(
                (await online.FetchTargetAsync(name))!.SequenceEqual(original),
                "Cold target fetch failed"
            );
            File.Delete(source);
            Require(
                (await online.FetchTargetAsync(name))!.SequenceEqual(original),
                "Verified target bytes were fetched again"
            );
            var saved = Path.Combine(state, "responses", "targets", name);
            File.WriteAllText(saved, "changed");
            try
            {
                await online.FetchTargetAsync(name);
                throw new Exception("Corrupt hash-named target was accepted");
            }
            catch (IOException) { }
            File.WriteAllBytes(saved, original);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                await online.FetchTargetAsync(name, canceled.Token);
                throw new Exception("Cached target ignored cancellation");
            }
            catch (OperationCanceledException) { }
            // A new content identity cannot select an old body.
            Require(
                await online.FetchTargetAsync(new string('a', 64) + ".catalog.json") is null,
                "Missing new target reused an old generation"
            );
            var floating = Path.Combine(origin, "targets", "catalog.json");
            File.WriteAllBytes(floating, original);
            await online.FetchTargetAsync("catalog.json");
            File.WriteAllText(floating, "changed");
            Require(
                System.Text.Encoding.UTF8.GetString(
                    (await online.FetchTargetAsync("catalog.json"))!
                ) == "changed",
                "Unversioned target was reused"
            );
            // A cached 'no next root' result must never suppress a new rotation.
            Require(await online.FetchMetadataAsync("root", 2) is null, "Unexpected root fixture");
            File.WriteAllText(Path.Combine(origin, "metadata", "2.root.json"), "new root");
            Require(
                await online.FetchMetadataAsync("root", 2) is not null,
                "Root freshness was cached"
            );
            File.WriteAllText(
                Path.Combine(origin, "metadata", "timestamp.json"),
                "{\"signed\":{\"version\":1}}"
            );
            var timestamp = await online.FetchMetadataAsync("timestamp");
            File.WriteAllText(
                Path.Combine(origin, "metadata", "timestamp.json"),
                "{\"signed\":{\"version\":2}}"
            );
            Require(
                !(await online.FetchMetadataAsync("timestamp"))!.SequenceEqual(timestamp!),
                "Timestamp freshness was cached"
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
        Console.WriteLine("Online catalog transport contracts passed");
    }

    static void Require(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
    }
}
