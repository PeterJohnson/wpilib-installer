using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class MavenArtifactsTests
{
    internal static void Run()
    {
        using var work = new Workspace();
        string root = Path.Combine(work.Path, "installation"),
            snapshot = Path.Combine(work.Path, "snapshot");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(snapshot);
        const string name = "maven/org/example/shared/1.0/shared-1.0.pom";
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "shared bytes");
        var record = new JsonObject
        {
            ["type"] = "file",
            ["size"] = new FileInfo(path).Length,
            ["sha256"] = Files.Hash(path),
            ["executable"] = false,
        };
        JsonObject Package(string id, string file = name) =>
            new()
            {
                ["id"] = id,
                ["version"] = "1.0",
                ["dependencies"] = new JsonObject(),
                ["owned_files"] = new JsonArray(file),
                ["file_records"] = new JsonObject { [file] = record.DeepClone() },
            };
        void Require(bool value, string message)
        {
            if (!value)
                throw new Exception(message);
        }
        void Reject(Action action)
        {
            try
            {
                action();
            }
            catch (IOException)
            {
                return;
            }
            throw new Exception("Invalid shared Maven operation accepted");
        }
        var before = new JsonObject { ["sdk"] = Package("sdk"), ["vendor"] = Package("vendor") };
        Bundle.ValidatePlan(before);
        InstallationPaths.Check(root, before, before, new[] { "vendor" });
        Reject(() => InstallationPaths.Check(root, new JsonObject(), before, new[] { "sdk" }));

        var after = PackageRemoval.Remaining(before, new HashSet<string> { "sdk" }, false);
        var affected = RecoveryFiles.Affected(before, after, new[] { "sdk" }).ToArray();
        string hash = RecoverySnapshot.Create(
            root,
            snapshot,
            RecoverySnapshot.Paths(root, before, after, new[] { "sdk" }, Array.Empty<string>()),
            default
        );
        var Restore = RecoverySnapshot.ClaimedFileRestorer(root, snapshot, hash);
        File.Delete(path); // Qt undid the original owner's extraction.
        MavenArtifacts.Reconcile(root, before, after, affected, Restore);
        Require(
            File.ReadAllText(path) == "shared bytes",
            "Removing original owner lost vendor dependency"
        );
        MavenArtifacts.Reconcile(root, before, after, affected, Restore);
        var changed = before.DeepClone().AsObject();
        changed["vendor"]!["file_records"]![name]!["sha256"] = new string('a', 64);
        Reject(() => Bundle.ValidatePlan(changed));
        changed["vendor"] = Package("vendor", name.ToUpperInvariant());
        Reject(() => Bundle.ValidatePlan(changed));
        changed = new JsonObject
        {
            ["sdk"] = Package("sdk", "tools/shared.jar"),
            ["vendor"] = Package("vendor", "tools/shared.jar"),
        };
        Reject(() => Bundle.ValidatePlan(changed));
        foreach (string field in new[] { "executable", "xattrs" })
        {
            changed = before.DeepClone().AsObject();
            foreach (var p in changed)
                p.Value!["file_records"]![name]![field] =
                    field == "executable" ? JsonValue.Create(true) : new JsonObject();
            Reject(() => Bundle.ValidatePlan(changed));
        }
        changed = new JsonObject { ["sdk"] = Package("sdk") };
        changed["sdk"]!["owned_files"]!.AsArray().Add((JsonNode?)JsonValue.Create(name));
        Reject(() => Bundle.ValidatePlan(changed));
        // Independent versions coexist, including a new SDK version while the vendor pins the old.
        const string newer = "maven/org/example/shared/2.0/shared-2.0.pom";
        changed = before.DeepClone().AsObject();
        changed["sdk"] = Package("sdk", newer);
        Bundle.ValidatePlan(changed);
        File.Delete(path);
        File.WriteAllText(path, "wrong Qt extraction backup");
        MavenArtifacts.Reconcile(root, before, after, affected, Restore);
        Require(File.ReadAllText(path) == "shared bytes", "Qt backup replaced a surviving claim");
        File.Delete(path);
        Reject(() => MavenArtifacts.Reconcile(root, new JsonObject(), after, affected, Restore));
        // A modified preimage cannot be used to satisfy a pristine signed claim.
        var incorrect = record.DeepClone().AsObject();
        incorrect["sha256"] = new string('f', 64);
        Reject(() => Restore(name, incorrect));
        Restore(name, record);
        Reject(() =>
            MavenArtifacts.Reconcile(root, before, new JsonObject(), affected, Restore, phase =>
                throw new IOException("interrupted after removal")
            )
        );
        Require(!File.Exists(path), "Last claim retained an unowned Qt backup");
        MavenArtifacts.Reconcile(root, before, new JsonObject(), affected, Restore);
        Console.WriteLine(
            "Passed shared Maven claims, conflicts, retained preimages, independent versions and interrupted reconciliation"
        );
    }
}
