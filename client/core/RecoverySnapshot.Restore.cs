using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static partial class RecoverySnapshot
{
    static JsonObject Current(string root, string name, CancellationToken token)
    {
        var path = name.Length == 0 ? root : RecoveryFiles.Under(root, name);
        var record = Structure(path, token);
        if (Files.Text(record["kind"]) == "file")
            record["record"] = RecoveryCopy.Inspect(path, token);
        return record;
    }

    // Internal review material, not UI output: includes restorable metadata and
    // hashes of actual current files, never their contents. The journal binds its
    // digest and registration record into explicit user approval.
    public static JsonObject PlanRestore(
        string root,
        string directory,
        string digest,
        CancellationToken token = default
    )
    {
        VerifySaved(directory, digest, token);
        var (_, saved) = Load(directory, digest);
        var paths = new SortedSet<string>(saved.Select(pair => pair.Key), StringComparer.Ordinal);
        paths.UnionWith(RecoveryFiles.QtPaths(root, token));
        Archive.Require(paths.Count <= EntryLimit, "Too many interrupted recovery entries");
        var current = new JsonObject();
        foreach (var name in paths)
        {
            token.ThrowIfCancellationRequested();
            var value = Current(root, name, token);
            string desiredKind = saved[name] is { } entry ? Files.Text(entry["kind"]) : "absent";
            if (Files.Text(value["kind"]) == "directory" && desiredKind is "file" or "link")
                Archive.Require(
                    !Directory.EnumerateFileSystemEntries(RecoveryFiles.Under(root, name)).Any(),
                    "A user directory blocks restoration: " + name
                );
            current[name] = value;
        }
        var plan = new JsonObject { ["root"] = Current(root, "", token), ["entries"] = current };
        Archive.Require(
            Archive.Canonical(plan).Length <= Limit,
            "Interrupted recovery metadata exceeds its limit"
        );
        return plan;
    }

    public static IEnumerable<SpaceRequest> RestoreAllocations(
        string root,
        string directory,
        string digest,
        JsonObject plan,
        CancellationToken token = default
    )
    {
        var (_, original) = Load(directory, digest);
        var files = original
            .Where(pair => Files.Text(pair.Value!["kind"]) == "file")
            .Select(pair => RecoveryCopy.StorageBytes(CopyPath(directory, pair.Key), token))
            .ToArray();
        // Reserve every original file at the installation volume, even if its
        // interrupted replacement is smaller or missing, plus one staging copy.
        return
        [
            new SpaceRequest(
                "Preserve interrupted files and stage restoration",
                directory,
                checked(
                    StorageBytes(root, plan["entries"]!.AsObject().Select(pair => pair.Key), token)
                    + files.DefaultIfEmpty().Max()
                )
            ),
            new SpaceRequest(
                "Restore original installation files",
                root,
                checked(files.Sum() + 8192)
            ),
        ];
    }

    public static string PreserveInterrupted(
        string root,
        string directory,
        string digest,
        string preservation,
        JsonObject plan,
        CancellationToken token = default
    )
    {
        Archive.Require(
            JsonNode.DeepEquals(plan, PlanRestore(root, directory, digest, token)),
            "Installation changed after rollback review"
        );
        var hash = Create(
            root,
            preservation,
            plan["entries"]!.AsObject().Select(pair => pair.Key),
            token
        );
        var (actualRoot, actualEntries) = Load(preservation, hash);
        Archive.Require(
            JsonNode.DeepEquals(plan["root"], actualRoot)
                && JsonNode.DeepEquals(plan["entries"], actualEntries),
            "Installation changed while preserving interrupted files"
        );
        return hash;
    }

    static bool SameExceptDirectoryTime(JsonObject expected, JsonObject actual)
    {
        if (
            Files.Text(expected["kind"]) != "directory"
            || Files.Text(actual["kind"]) != "directory"
        )
            return JsonNode.DeepEquals(expected, actual);
        var left = expected.DeepClone().AsObject();
        var right = actual.DeepClone().AsObject();
        foreach (var value in new[] { left, right })
        foreach (var name in new[] { "mtime_seconds", "mtime_nanoseconds", "modification_time" })
            value["metadata"]!.AsObject().Remove(name);
        return JsonNode.DeepEquals(left, right);
    }

    public static void Restore(
        string root,
        string directory,
        string digest,
        string preservation,
        string preservedHash,
        Action<string>? checkpoint = null
    )
    {
        VerifySaved(directory, digest);
        VerifySaved(preservation, preservedHash);
        var (originalRoot, original) = Load(directory, digest);
        var (interruptedRoot, interrupted) = Load(preservation, preservedHash);
        VerifyOriginal(root, interruptedRoot, interrupted, CancellationToken.None);
        // New private Qt paths are absent in the original state. Their current
        // bytes are already saved in the interrupted snapshot before removal.
        var desired = original.DeepClone().AsObject();
        foreach (var (name, _) in interrupted)
            if (!desired.ContainsKey(name))
                desired[name] = new JsonObject { ["kind"] = "absent" };
        var expected = interrupted.DeepClone().AsObject();
        JsonObject Check(string name)
        {
            var actual = Current(root, name, CancellationToken.None);
            Archive.Require(
                SameExceptDirectoryTime(expected[name]!.AsObject(), actual),
                "Installation changed during rollback: " + name
            );
            return actual;
        }
        void SetExpected(string name) =>
            expected[name] = Current(root, name, CancellationToken.None);
        void Remove(string name, JsonObject record, bool retainNonemptyDirectory)
        {
            string path = RecoveryFiles.Under(root, name);
            string kind = Files.Text(record["kind"]);
            if (kind == "absent")
                return;
            if (kind == "directory")
            {
                if (Directory.EnumerateFileSystemEntries(path).Any())
                {
                    Archive.Require(
                        retainNonemptyDirectory,
                        "A user directory blocks rollback: " + name
                    );
                    return;
                }
                Directory.Delete(path);
            }
            else if (
                kind == "link"
                && OperatingSystem.IsWindows()
                && (record["metadata"]!["attributes"]!.GetValue<uint>() & 0x10) != 0
            )
                Directory.Delete(path);
            else
            {
                if (OperatingSystem.IsWindows() && kind == "file")
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
            DurableFile.DirectoryBarrier(Path.GetDirectoryName(path)!);
            SetExpected(name);
            checkpoint?.Invoke("removed:" + name);
        }
        int Depth(string name) => name.Count(c => c == '/');
        if (Files.Text(interruptedRoot["kind"]) == "absent")
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(root);
            else
                Directory.CreateDirectory(root, (UnixFileMode)448);
            interruptedRoot = Current(root, "", CancellationToken.None);
            checkpoint?.Invoke("root-created");
        }
        // Directories precede their children; metadata follows them. No recursive
        // deletion is permitted, including within a newly installed payload tree.
        foreach (var (name, value) in desired.OrderBy(pair => Depth(pair.Key)))
        {
            if (Files.Text(value!["kind"]) != "directory")
                continue;
            var actual = Check(name);
            if (Files.Text(actual["kind"]) != "directory")
            {
                Remove(name, actual, false);
                string path = RecoveryFiles.Under(root, name);
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(path);
                else
                    Directory.CreateDirectory(path, (UnixFileMode)448);
                SetExpected(name);
                checkpoint?.Invoke("directory-created:" + name);
            }
        }
        foreach (var (name, value) in desired.OrderByDescending(pair => Depth(pair.Key)))
        {
            string kind = Files.Text(value!["kind"]);
            if (kind == "directory")
                continue;
            var actual = Check(name);
            if (JsonNode.DeepEquals(value, actual))
                continue;
            if (kind == "absent")
            {
                bool ancestor = desired.Any(pair =>
                    pair.Key.StartsWith(name + "/", StringComparison.Ordinal)
                );
                Remove(name, actual, ancestor);
            }
            else if (kind == "file")
            {
                if (Files.Text(actual["kind"]) is not ("file" or "absent"))
                {
                    Remove(name, actual, false);
                    actual = Check(name);
                }
                string staging = RecoveryFiles.Under(
                    preservation,
                    "restore-" + Guid.NewGuid().ToString("N")
                );
                RecoveryCopy.RestoreFile(
                    CopyPath(directory, name),
                    value["record"]!.AsObject(),
                    RecoveryFiles.Under(root, name),
                    actual["record"]?.AsObject(),
                    staging,
                    checkpoint: point => checkpoint?.Invoke(point + ":" + name)
                );
                SetExpected(name);
            }
            else
            {
                Remove(name, actual, false);
                RecoveryCopy.RestoreStructure(
                    RecoveryFiles.Under(root, name),
                    value.AsObject(),
                    null
                );
                SetExpected(name);
                checkpoint?.Invoke("link-restored:" + name);
            }
        }
        foreach (var (name, value) in desired.OrderByDescending(pair => Depth(pair.Key)))
        {
            if (Files.Text(value!["kind"]) != "directory")
                continue;
            var actual = Check(name);
            if (!JsonNode.DeepEquals(value, actual))
                RecoveryCopy.RestoreStructure(
                    RecoveryFiles.Under(root, name),
                    value.AsObject(),
                    actual
                );
            checkpoint?.Invoke("directory-restored:" + name);
        }
        var currentRoot = Current(root, "", CancellationToken.None);
        Archive.Require(
            SameExceptDirectoryTime(interruptedRoot, currentRoot),
            "Installation root changed during rollback"
        );
        if (Files.Text(originalRoot["kind"]) == "directory")
            RecoveryCopy.RestoreStructure(root, originalRoot, currentRoot);
        else if (!Directory.EnumerateFileSystemEntries(root).Any())
        {
            Directory.Delete(root);
            DurableFile.DirectoryBarrier(Path.GetDirectoryName(root)!);
        }
        checkpoint?.Invoke("root-restored");
        VerifyRestored(root, directory, digest);
    }

    public static void VerifyRestored(string root, string directory, string digest)
    {
        var (originalRoot, original) = Load(directory, digest);
        var actualRoot = Current(root, "", CancellationToken.None);
        Archive.Require(
            JsonNode.DeepEquals(originalRoot, actualRoot)
                || (
                    Files.Text(originalRoot["kind"]) == "absent"
                    && Files.Text(actualRoot["kind"]) == "directory"
                ),
            "Restored installation root differs from its pre-operation state"
        );
        foreach (var (name, entry) in original)
        {
            var actual = Current(root, name, CancellationToken.None);
            bool retainedUserDirectory =
                Files.Text(entry!["kind"]) == "absent"
                && Files.Text(actual["kind"]) == "directory"
                && original.Any(pair => pair.Key.StartsWith(name + "/", StringComparison.Ordinal));
            Archive.Require(
                JsonNode.DeepEquals(entry, actual) || retainedUserDirectory,
                "Restored installation differs from its pre-operation state: " + name
            );
        }
    }
}
