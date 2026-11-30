using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class RecoverySnapshotTests
{
    static void Require(bool value, string message)
    {
        if (!value)
            throw new IOException("Snapshot contract failed: " + message);
    }

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }
        throw new IOException("Invalid recovery snapshot was accepted");
    }

    static string CopyPath(string directory, string name) =>
        Path.Combine(directory, "snapshot-data", Storage.Hash(Encoding.UTF8.GetBytes(name)));

    public static void Run()
    {
        using var work = new Workspace();
        var root = Path.Combine(work.Path, "installation");
        var journal = Path.Combine(work.Path, "journal");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(journal);
        var payload = Path.Combine(root, "payload.txt");
        File.WriteAllText(payload, "actual user modifications, not pristine publisher bytes");
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        var names = new List<string> { "payload.txt", "missing.txt", "empty" };
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(root, "link"), "payload.txt");
            names.Add("link");
        }
        long estimate = RecoverySnapshot.StorageBytes(root, names);
        Require(
            estimate > new FileInfo(payload).Length,
            "actual backup allocation and bookkeeping counted"
        );
        File.AppendAllText(payload, new string('x', 65536));
        Require(
            RecoverySnapshot.StorageBytes(root, names) >= estimate + 65536,
            "user changes increase the estimate"
        );
        var hash = RecoverySnapshot.Create(root, journal, names, CancellationToken.None);
        RecoverySnapshot.VerifySaved(journal, hash);
        RecoverySnapshot.VerifyOriginal(root, journal, hash);
        var saved = CopyPath(journal, "payload.txt");
        Require(
            File.ReadAllText(saved) == File.ReadAllText(payload),
            "actual user bytes backed up"
        );
        File.AppendAllText(payload, "new user change");
        Reject(() => RecoverySnapshot.VerifyOriginal(root, journal, hash));
        RecoverySnapshot.VerifySaved(journal, hash);
        File.AppendAllText(saved, "damaged backup");
        Reject(() => RecoverySnapshot.VerifySaved(journal, hash));
        var unknown = Path.Combine(journal, "snapshot-data", "unknown-user-file");
        File.WriteAllText(unknown, "preserve me");
        RecoverySnapshot.Remove(journal, hash);
        Require(
            File.Exists(saved) && File.Exists(unknown),
            "cleanup preserves changed and unknown files"
        );
        Require(
            File.Exists(Path.Combine(journal, "snapshot.json")),
            "leftover backup mappings preserved"
        );
        Require(
            File.ReadAllText(payload).EndsWith("new user change", StringComparison.Ordinal),
            "cleanup never writes installation"
        );

        var second = Path.Combine(work.Path, "second");
        Directory.CreateDirectory(second);
        var secondHash = RecoverySnapshot.Create(root, second, names, CancellationToken.None);
        var manifestPath = Path.Combine(second, "snapshot.json");
        File.AppendAllText(manifestPath, " ");
        Reject(() => RecoverySnapshot.VerifySaved(second, secondHash));
        Reject(() => RecoverySnapshot.Remove(second, secondHash));
        Require(
            File.Exists(CopyPath(second, "payload.txt")),
            "corrupt manifest cannot authorize deletion"
        );

        var third = Path.Combine(work.Path, "third");
        Directory.CreateDirectory(third);
        var thirdHash = RecoverySnapshot.Create(root, third, names, CancellationToken.None);
        RecoverySnapshot.Remove(third, thirdHash);
        Require(
            !Directory.EnumerateFileSystemEntries(third).Any(),
            "verified known snapshot collected"
        );

        var cancelled = Path.Combine(work.Path, "cancelled");
        Directory.CreateDirectory(cancelled);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            RecoverySnapshot.Create(root, cancelled, names, cancellation.Token);
            throw new IOException("Cancelled snapshot was created");
        }
        catch (OperationCanceledException) { }
        Require(
            !Directory.EnumerateFileSystemEntries(cancelled).Any(),
            "cancelled preparation leaves no partial snapshot"
        );

        var package = new JsonObject
        {
            ["owned_files"] = new JsonArray("tools/nested/payload.txt"),
        };
        var paths = RecoverySnapshot.Paths(
            root,
            new JsonObject(),
            new JsonObject { ["tool"] = package },
            ["tool"],
            ["manager/app"]
        );
        Require(
            paths.Contains("tools")
                && paths.Contains("tools/nested")
                && paths.Contains("manager")
                && paths.Contains(".wpilib-manager.json"),
            "package and maintenance ancestors captured"
        );
        Console.WriteLine(
            "Passed actual preimages, structure, backup storage, cancellation, tamper rejection and conservative snapshot cleanup contracts"
        );
    }
}
