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

    static void VerifyStructureRecords()
    {
        using var work = new Workspace();
        var root = Path.Combine(work.Path, "installation");
        var child = Path.Combine(root, "empty");
        var journal = Path.Combine(work.Path, "journal");
        Directory.CreateDirectory(child);
        Directory.CreateDirectory(journal);
        void Metadata(string path, byte[] bytes)
        {
            if (OperatingSystem.IsWindows())
                File.WriteAllBytes(path + ":snapshot-metadata", bytes);
            else
                RecoveryCopyTests.SetAttribute(path, "user.snapshot-metadata", bytes);
        }
        Metadata(root, [1, 2, 3]);
        Metadata(child, [4, 5, 6]);
        var paths = new[] { "empty" };
        var estimate = RecoverySnapshot.StorageBytes(root, paths);
        Metadata(child, new byte[1024]);
        Require(
            RecoverySnapshot.StorageBytes(root, paths) > estimate,
            "directory metadata allocation included in storage review"
        );
        Metadata(child, [4, 5, 6]);
        var digest = RecoverySnapshot.Create(root, journal, paths, CancellationToken.None);
        var manifest = Storage.Object(Path.Combine(journal, "snapshot.json"));
        Require(manifest["schema"]!.GetValue<int>() == 2, "versioned metadata snapshot");
        Require(
            JsonNode.DeepEquals(manifest["root"], RecoveryCopy.InspectStructure(root, false)),
            "installation root metadata retained"
        );
        Require(
            JsonNode.DeepEquals(
                manifest["entries"]!["empty"],
                RecoveryCopy.InspectStructure(child, false)
            ),
            "directory metadata values retained"
        );
        Metadata(child, [9]);
        Reject(() => RecoverySnapshot.VerifyOriginal(root, journal, digest));
        RecoverySnapshot.VerifySaved(journal, digest);
        Metadata(child, [4, 5, 6]);
        // Stream writes can change directory timestamps on Windows. A fresh
        // snapshot separates the root-tamper check from that earlier mutation.
        RecoverySnapshot.Remove(journal, digest);
        digest = RecoverySnapshot.Create(root, journal, paths, CancellationToken.None);
        Metadata(root, [8]);
        Reject(() => RecoverySnapshot.VerifyOriginal(root, journal, digest));
        RecoverySnapshot.VerifySaved(journal, digest);
        RecoverySnapshot.Remove(journal, digest);
        Require(Directory.Exists(child), "snapshot cleanup cannot delete installed directories");
    }

    static void VerifyRestoration()
    {
        var barriers = new List<string>();
        void Exercise(string? stop)
        {
            using var work = new Workspace();
            string root = Path.Combine(work.Path, "installation");
            string journal = Path.Combine(work.Path, "journal");
            Directory.CreateDirectory(Path.Combine(root, "owned"));
            Directory.CreateDirectory(Path.Combine(root, "empty"));
            Directory.CreateDirectory(journal);
            File.WriteAllText(
                Path.Combine(root, "owned/payload"),
                "user modifications before the interrupted update"
            );
            File.WriteAllText(Path.Combine(root, "components.xml"), "original Qt inventory");
            var paths = new List<string>
            {
                "owned",
                "owned/payload",
                "new",
                "new/file",
                "empty",
                "components.xml",
            };
            if (!OperatingSystem.IsWindows())
            {
                File.CreateSymbolicLink(Path.Combine(root, "link"), "owned/payload");
                paths.Add("link");
            }
            string original = RecoverySnapshot.Create(root, journal, paths, CancellationToken.None);
            File.WriteAllText(
                Path.Combine(root, "owned/payload"),
                "partially updated payload with later user edits"
            );
            File.WriteAllText(Path.Combine(root, "components.xml"), "partial Qt inventory");
            Directory.CreateDirectory(Path.Combine(root, "new"));
            File.WriteAllText(Path.Combine(root, "new/file"), "new payload");
            Directory.Delete(Path.Combine(root, "empty"));
            Directory.CreateDirectory(Path.Combine(root, "installerResources"));
            File.WriteAllText(
                Path.Combine(root, "installerResources/new-resource"),
                "new private worker resource"
            );
            var user = Path.Combine(root, "owned/user-project.txt");
            File.WriteAllText(user, "unowned work must remain in place");
            var userRecord = RecoveryCopy.Inspect(user);
            if (!OperatingSystem.IsWindows())
            {
                File.Delete(Path.Combine(root, "link"));
                File.CreateSymbolicLink(Path.Combine(root, "link"), "missing-target");
            }
            var plan = RecoverySnapshot.PlanRestore(root, journal, original);
            string preserved = Path.Combine(journal, "interrupted");
            Directory.CreateDirectory(preserved);
            string preservedHash = RecoverySnapshot.PreserveInterrupted(
                root,
                journal,
                original,
                preserved,
                plan
            );
            Require(
                File.ReadAllText(CopyPath(preserved, "owned/payload"))
                    == "partially updated payload with later user edits",
                "interrupted user edits preserved before any mutation"
            );
            bool stopped = false;
            try
            {
                RecoverySnapshot.Restore(root, journal, original, preserved, preservedHash, point =>
                {
                    if (stop is null)
                        barriers.Add(point);
                    if (point == stop)
                    {
                        stopped = true;
                        throw new IOException("simulated interruption");
                    }
                });
            }
            catch (IOException) when (stopped) { }
            if (stop is not null)
            {
                Require(stopped, "requested rollback barrier reached: " + stop);
                var resumedPlan = RecoverySnapshot.PlanRestore(root, journal, original);
                var resumed = Path.Combine(journal, "resumed");
                Directory.CreateDirectory(resumed);
                var resumedHash = RecoverySnapshot.PreserveInterrupted(
                    root,
                    journal,
                    original,
                    resumed,
                    resumedPlan
                );
                RecoverySnapshot.Restore(root, journal, original, resumed, resumedHash);
            }
            RecoverySnapshot.VerifyRestored(root, journal, original);
            RecoverySnapshot.VerifySaved(journal, original);
            RecoverySnapshot.VerifySaved(preserved, preservedHash);
            RecoveryCopy.Verify(user, userRecord);
            Require(
                File.ReadAllText(Path.Combine(root, "owned/payload"))
                    == "user modifications before the interrupted update",
                "actual original edits restored"
            );
            Require(
                !Directory.Exists(Path.Combine(root, "new"))
                    && !Directory.Exists(Path.Combine(root, "installerResources")),
                "new payload and private worker entries removed"
            );
        }
        Exercise(null);
        foreach (string barrier in barriers)
            Exercise(barrier);
        Console.WriteLine(
            "Passed snapshot rollback and restart after " + barriers.Count + " mutation barriers"
        );
    }

    static void VerifyFreshRestoration()
    {
        using var work = new Workspace();
        string root = Path.Combine(work.Path, "installation");
        string journal = Path.Combine(work.Path, "journal");
        Directory.CreateDirectory(journal);
        string original = RecoverySnapshot.Create(
            root,
            journal,
            ["new", "new/payload"],
            CancellationToken.None
        );
        Directory.CreateDirectory(Path.Combine(root, "new"));
        File.WriteAllText(Path.Combine(root, "new/payload"), "partly installed");
        var user = Path.Combine(root, "new/user-project.txt");
        File.WriteAllText(user, "preserve this new user file");
        var plan = RecoverySnapshot.PlanRestore(root, journal, original);
        string preserved = Path.Combine(journal, "interrupted");
        Directory.CreateDirectory(preserved);
        File.AppendAllText(Path.Combine(root, "new/payload"), " later edit");
        Reject(() =>
            RecoverySnapshot.PreserveInterrupted(root, journal, original, preserved, plan)
        );
        plan = RecoverySnapshot.PlanRestore(root, journal, original);
        string hash = RecoverySnapshot.PreserveInterrupted(
            root,
            journal,
            original,
            preserved,
            plan
        );
        RecoverySnapshot.Restore(root, journal, original, preserved, hash);
        Require(
            File.ReadAllText(user) == "preserve this new user file"
                && !File.Exists(Path.Combine(root, "new/payload")),
            "fresh rollback retains unowned user directories"
        );
        RecoverySnapshot.VerifyRestored(root, journal, original);
        Console.WriteLine(
            "Passed stale rollback review rejection and fresh-install user-file preservation"
        );
    }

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
        VerifyStructureRecords();
        VerifyRestoration();
        VerifyFreshRestoration();
        Console.WriteLine(
            "Passed actual preimages, structure, backup storage, cancellation, tamper rejection and conservative snapshot cleanup contracts"
        );
    }
}
