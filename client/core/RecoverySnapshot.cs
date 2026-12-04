using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Verified pre-operation snapshots. Restoration also requires an authorized
// journal, a preserved interrupted snapshot and restoration of external OS state.
internal static partial class RecoverySnapshot
{
    const string Manifest = "snapshot.json";
    const string Data = "snapshot-data";
    const int Limit = 64 * 1024 * 1024;
    const int EntryLimit = 200000;

    static string CopyName(string path) => Storage.Hash(Encoding.UTF8.GetBytes(path));

    static string CopyPath(string directory, string name) =>
        RecoveryFiles.Under(directory, Data + "/" + CopyName(name));

    public static IReadOnlyList<string> Paths(
        string root,
        JsonObject before,
        JsonObject after,
        IEnumerable<string> selected,
        IEnumerable<string> assets,
        CancellationToken token = default
    )
    {
        var names = new SortedSet<string>(
            RecoveryFiles.Affected(before, after, selected),
            StringComparer.Ordinal
        );
        names.UnionWith(RecoveryFiles.QtPaths(root, token));
        names.UnionWith(assets);
        names.Add(".wpilib-manager.json");
        // Ancestors may be empty or pre-existing user directories. Keep their
        // structure rather than inferring it from whichever payloads survive Qt.
        Archive.Require(names.Count <= EntryLimit, "Too many recovery snapshot entries");
        foreach (var name in names.ToArray())
        {
            Files.Safe(name);
            int separator = name.LastIndexOf('/');
            while (separator >= 0)
            {
                names.Add(name[..separator]);
                separator = name.LastIndexOf('/', separator - 1);
            }
            Archive.Require(names.Count <= EntryLimit, "Too many recovery snapshot entries");
            token.ThrowIfCancellationRequested();
        }
        return names.ToArray();
    }

    static JsonObject Structure(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (RecoveryFiles.Attributes(path) is not { } attributes)
            return new JsonObject { ["kind"] = "absent" };
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return RecoveryCopy.InspectStructure(path, link: true, token);
        if ((attributes & FileAttributes.Directory) != 0)
            return RecoveryCopy.InspectStructure(path, link: false, token);
        return new JsonObject { ["kind"] = "file" };
    }

    public static long StorageBytes(
        string root,
        IEnumerable<string> paths,
        CancellationToken token = default
    )
    {
        RecoveryFiles.Directory(root);
        long total = 8192 + Archive.Canonical(Structure(root, token)).Length;
        int count = 0;
        foreach (var name in paths)
        {
            token.ThrowIfCancellationRequested();
            Archive.Require(++count <= EntryLimit, "Too many recovery snapshot entries");
            var path = RecoveryFiles.Under(root, name);
            var structure = Structure(path, token);
            total = checked(
                total
                + 1024
                + Encoding.UTF8.GetByteCount(name)
                + Archive.Canonical(structure).Length
            );
            if (Files.Text(structure["kind"]) == "file")
                total = checked(total + RecoveryCopy.StorageBytes(path, token));
        }
        return total;
    }

    public static string Create(
        string root,
        string directory,
        IEnumerable<string> paths,
        CancellationToken token
    )
    {
        RecoveryFiles.Directory(root);
        var rootRecord = Structure(root, token);
        var entries = new JsonObject();
        string? digest = null;
        var data = RecoveryFiles.Under(directory, Data);
        Archive.Require(
            RecoveryFiles.Attributes(data) is null,
            "Recovery backup directory already exists"
        );
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(data);
        else
            Directory.CreateDirectory(data, (UnixFileMode)448);
        try
        {
            long manifestBytes = 64 + Archive.Canonical(rootRecord).Length;
            foreach (var name in paths.Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                Archive.Require(
                    entries.Count < EntryLimit && !entries.ContainsKey(name),
                    "Invalid recovery snapshot paths"
                );
                var path = RecoveryFiles.Under(root, name);
                var entry = Structure(path, token);
                entries.Add(name, entry);
                if (Files.Text(entry["kind"]) == "file")
                    entry["record"] = RecoveryCopy.Create(path, CopyPath(directory, name), token);
                manifestBytes = checked(
                    manifestBytes
                    + Archive.Canonical(entry).Length
                    + Archive.Canonical(JsonValue.Create(name)!).Length
                    + 2
                );
                Archive.Require(
                    manifestBytes <= Limit,
                    "Recovery snapshot manifest exceeds 64 MiB"
                );
            }
            var bytes = Archive.Canonical(
                new JsonObject
                {
                    ["schema"] = 2,
                    ["root"] = rootRecord,
                    ["entries"] = entries,
                }
            );
            Archive.Require(bytes.Length <= Limit, "Recovery snapshot manifest exceeds 64 MiB");
            digest = Storage.Hash(bytes);
            DurableFile.DirectoryBarrier(data);
            DurableFile.Write(RecoveryFiles.Under(directory, Manifest), bytes);
            VerifyOriginal(root, rootRecord, entries, token);
            return digest;
        }
        catch
        {
            // Only records actually produced by this call can be collected.
            // Failed/unrecognized files remain inert, outside the active journal.
            RemoveCopies(directory, entries);
            if (digest is not null)
                RemoveManifest(directory, digest);
            throw;
        }
    }

    static (JsonObject Root, JsonObject Entries) Load(string directory, string digest)
    {
        var path = RecoveryFiles.Under(directory, Manifest);
        Files.RejectLink(path);
        var bytes = Storage.ReadBounded(path, Limit, "recovery snapshot manifest");
        Archive.Require(Storage.Hash(bytes) == digest, "Recovery snapshot manifest changed");
        var manifest = Storage.Object(bytes);
        Archive.Require(
            manifest.Count == 3
                && manifest["schema"]?.GetValue<int>() == 2
                && manifest["root"] is JsonObject
                && manifest["entries"] is JsonObject,
            "Invalid recovery snapshot manifest"
        );
        var entries = manifest["entries"]!.AsObject();
        Archive.Require(entries.Count <= EntryLimit, "Too many recovery snapshot entries");
        var rootRecord = manifest["root"]!.AsObject();
        ValidateStructure(rootRecord);
        Archive.Require(
            Files.Text(rootRecord["kind"]) is "absent" or "directory",
            "Invalid recovery root metadata"
        );
        foreach (var (name, value) in entries)
        {
            Files.Safe(name);
            ValidateStructure(value?.AsObject() ?? throw new IOException("Missing snapshot entry"));
        }
        return (rootRecord, entries);
    }

    internal static Action<string, JsonNode> ClaimedFileRestorer(
        string root,
        string directory,
        string digest
    )
    {
        JsonObject? entries = null;
        return (name, expected) =>
        {
            entries ??= Load(directory, digest).Entries;
            var saved = entries[name];
            Archive.Require(
                saved?["kind"]?.GetValue<string>() == "file",
                "Missing Maven preimage: " + name
            );
            var source = CopyPath(directory, name);
            Files.Verify(source, expected);
            var destination = RecoveryFiles.Under(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            RecoveryCopy.RestoreFile(
                source,
                saved!["record"]!.AsObject(),
                destination,
                File.Exists(destination) ? RecoveryCopy.Inspect(destination) : null,
                RecoveryFiles.Under(directory, "maven-restore-" + Guid.NewGuid().ToString("N"))
            );
            Files.Verify(destination, expected);
        };
    }

    static void ValidateStructure(JsonObject entry)
    {
        var kind = Files.Text(entry["kind"]);
        string platform =
            OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";
        bool metadata =
            entry["platform"] is JsonValue tag
            && tag.TryGetValue<string>(out var actual)
            && actual == platform
            && entry["metadata"] is JsonObject;
        Archive.Require(
            kind switch
            {
                "absent" => entry.Count == 1,
                "directory" => entry.Count == 3 && metadata,
                "link" when OperatingSystem.IsWindows() => entry.Count == 3 && metadata,
                "link" => entry.Count == 4
                    && metadata
                    && entry["target"] is JsonValue
                    && Files.Text(entry["target"]).Length <= 32768,
                "file" => entry.Count == 2 && entry["record"] is JsonObject,
                _ => false,
            },
            "Invalid recovery snapshot entry"
        );
    }

    public static void VerifySaved(
        string directory,
        string digest,
        CancellationToken token = default
    )
    {
        var (_, entries) = Load(directory, digest);
        foreach (var (name, entry) in entries)
        {
            token.ThrowIfCancellationRequested();
            if (Files.Text(entry!["kind"]) == "file")
                RecoveryCopy.Verify(CopyPath(directory, name), entry["record"]!.AsObject(), token);
        }
    }

    public static void VerifyOriginal(
        string root,
        string directory,
        string digest,
        CancellationToken token = default
    )
    {
        var (rootRecord, entries) = Load(directory, digest);
        VerifyOriginal(root, rootRecord, entries, token);
    }

    static void VerifyOriginal(
        string root,
        JsonObject rootRecord,
        JsonObject entries,
        CancellationToken token
    )
    {
        RecoveryFiles.Directory(root);
        Archive.Require(
            JsonNode.DeepEquals(rootRecord, Structure(root, token)),
            "Installation root changed while preparing recovery data"
        );
        foreach (var (name, value) in entries)
        {
            token.ThrowIfCancellationRequested();
            var path = RecoveryFiles.Under(root, name);
            var entry = value!.AsObject();
            if (Files.Text(entry["kind"]) == "file")
                RecoveryCopy.Verify(path, entry["record"]!.AsObject(), token);
            else
                Archive.Require(
                    JsonNode.DeepEquals(entry, Structure(path, token)),
                    "Installation structure changed while preparing recovery data: " + name
                );
        }
    }

    public static void Remove(string directory, string digest)
    {
        // A corrupt manifest cannot authorize cleanup of any backup file.
        var (_, entries) = Load(directory, digest);
        RemoveCopies(directory, entries);
        RemoveManifest(directory, digest);
    }

    static void RemoveCopies(string directory, JsonObject entries)
    {
        foreach (var (name, value) in entries)
        {
            if (value?["record"] is not JsonObject record)
                continue;
            try
            {
                var path = CopyPath(directory, name);
                RecoveryCopy.Verify(path, record);
                if (OperatingSystem.IsWindows())
                    File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        try
        {
            Directory.Delete(RecoveryFiles.Under(directory, Data));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void RemoveManifest(string directory, string digest)
    {
        // Keep the mapping and expected records whenever a changed, unknown or
        // undeletable copy remains. An opaque digest filename alone loses useful
        // diagnostic evidence. A missing data directory means collection finished.
        if (RecoveryFiles.Attributes(RecoveryFiles.Under(directory, Data)) is not null)
            return;
        var path = RecoveryFiles.Under(directory, Manifest);
        try
        {
            Files.RejectLink(path);
            var bytes = Storage.ReadBounded(path, Limit, "recovery snapshot manifest");
            if (Storage.Hash(bytes) == digest)
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
