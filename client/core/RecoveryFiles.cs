using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static class RecoveryFiles
{
    public static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static void Directory(string path)
    {
        if (Attributes(path) is { } attributes)
        {
            Archive.Require(
                (attributes & FileAttributes.ReparsePoint) == 0
                    && (attributes & FileAttributes.Directory) != 0,
                "Unsafe recovery directory: " + path
            );
        }
    }

    public static string Under(string root, string name)
    {
        Files.Safe(name);
        Directory(root);
        var current = root;
        foreach (var part in name.Split('/')[..^1])
        {
            current = Path.Combine(current, part);
            Directory(current);
        }
        return Storage.Under(root, name);
    }

    public static JsonNode? Record(string path, CancellationToken token = default)
    {
        if (Attributes(path) is not { } attributes)
            return null;
        Archive.Require(
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0,
            "Recovery file is not a regular file: " + path
        );
        return new JsonObject
        {
            ["size"] = new FileInfo(path).Length,
            ["sha256"] = Hash(path, token),
            ["mode"] = OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(path),
        };
    }

    static string Hash(string path, CancellationToken token)
    {
        Files.RejectLink(path);
        using var input = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static void Verify(string path, JsonNode record)
    {
        Archive.Require(
            JsonNode.DeepEquals(Record(path), record),
            "Recovery file changed: " + path
        );
    }

    public static IEnumerable<string> Affected(
        JsonObject before,
        JsonObject after,
        IEnumerable<string> selected
    )
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var id in selected)
        {
            foreach (var package in new[] { before[id], after[id] })
            {
                if (package is null)
                    continue;
                foreach (var item in package["owned_files"]!.AsArray())
                {
                    var name = Files.Text(item);
                    InstallationPaths.ValidateOwnedName(name);
                    names.Add(name);
                }
            }
        }
        return names;
    }

    // Snapshot actual bytes, including user-modified package files. Publisher
    // hashes alone cannot prove that a rollback restored the pre-operation state.
    public static string Fingerprint(
        string root,
        IEnumerable<string> names,
        CancellationToken token = default,
        bool directories = false
    )
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var path = Under(root, name);
            JsonNode? record;
            if (
                Attributes(path) is { } attributes
                && (attributes & FileAttributes.ReparsePoint) != 0
            )
            {
                record = new JsonObject { ["link"] = new FileInfo(path).LinkTarget };
            }
            else if (
                directories
                && Attributes(path) is { } directoryAttributes
                && (directoryAttributes & FileAttributes.Directory) != 0
            )
                record = new JsonObject
                {
                    ["directory"] = true,
                    ["mode"] = OperatingSystem.IsWindows() ? null : (int)File.GetUnixFileMode(path),
                };
            else
                record = Record(path, token);
            // Each canonical object is self-delimiting, including absent entries.
            hash.AppendData(
                Archive.Canonical(new JsonObject { ["path"] = name, ["record"] = record })
            );
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // The installed worker also reads its saved settings and component resources.
    // Keep absent optional entries in the proof so their later creation is detected.
    static readonly string[] QtFiles =
    [
        "components.xml",
        ".wpilib-engine.dat",
        ".wpilib-engine.ini",
        ".dat",
        "installer.dat",
        "network.xml",
        "InstallationLog.txt",
    ];

    public static string QtFingerprint(string root, CancellationToken token = default) =>
        Fingerprint(root, QtPaths(root, token), token, directories: true);

    public static IReadOnlyList<string> QtPaths(string root, CancellationToken token = default)
    {
        var names = new List<string>(QtFiles);
        foreach (var name in QtFiles)
        {
            var path = Under(root, name);
            if (Attributes(path) is { } attributes)
            {
                Archive.Require(
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0,
                    "Private maintenance file is not a regular file: " + path
                );
            }
        }
        var resources = Under(root, "installerResources");
        Directory(resources);
        var engine = Path.GetRelativePath(root, Installation.EnginePath(root)).Replace('\\', '/');
        var pending = new Stack<(string Name, int Depth)>();
        pending.Push((engine, 0));
        pending.Push(("installerResources", 0));
        while (pending.TryPop(out var entry))
        {
            token.ThrowIfCancellationRequested();
            Archive.Require(
                names.Count + pending.Count < 200000 && entry.Depth < 64,
                "Too many private maintenance entries or excessive nesting"
            );
            names.Add(entry.Name); // Include empty directories and never follow links.
            var path = Under(root, entry.Name);
            if (Attributes(path) is not { } attributes)
            {
                continue;
            }
            // This worker is built from a self-contained, link-free engine archive.
            // A link could point at mutable bytes outside this completion proof.
            Archive.Require(
                (attributes & FileAttributes.ReparsePoint) == 0,
                "Private maintenance entry is a symbolic link or reparse point: " + path
            );
            if ((attributes & FileAttributes.Directory) == 0)
            {
                continue;
            }
            foreach (var child in System.IO.Directory.EnumerateFileSystemEntries(path))
            {
                Archive.Require(
                    names.Count + pending.Count < 200000,
                    "Too many private maintenance entries"
                );
                pending.Push((entry.Name + "/" + Path.GetFileName(child), entry.Depth + 1));
            }
        }
        return names;
    }

    public static void VerifyQtMaintenance(string root)
    {
        void RequireFile(string name, bool executable = false)
        {
            var path = Under(root, name);
            Archive.Require(
                Attributes(path) is { } attributes
                    && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0
                    && new FileInfo(path).Length > 0,
                "Required private maintenance file is missing or invalid: " + path
            );
            if (executable && !OperatingSystem.IsWindows())
            {
                Archive.Require(
                    ((int)File.GetUnixFileMode(path) & 73) != 0,
                    "Private maintenance executable is not executable: " + path
                );
            }
        }

        // Normal removal retains the worker, even when the last package is gone.
        // A hash of absent files must never become evidence of successful maintenance.
        foreach (var name in new[] { "components.xml", ".wpilib-engine.dat", ".wpilib-engine.ini" })
        {
            RequireFile(name);
        }
        var engine = Path.GetRelativePath(root, Installation.EnginePath(root)).Replace('\\', '/');
        if (OperatingSystem.IsMacOS())
        {
            RequireFile(engine + "/Contents/Info.plist");
            RequireFile(engine + "/Contents/Resources/installer.dat");
            var binaries = Under(root, engine + "/Contents/MacOS");
            Directory(binaries);
            Archive.Require(
                System.IO.Directory.Exists(binaries),
                "Private Qt application has no executable directory"
            );
            var entries = System
                .IO.Directory.EnumerateFileSystemEntries(binaries)
                .Take(2)
                .ToArray();
            Archive.Require(
                entries.Length == 1,
                "Private Qt application must have exactly one executable"
            );
            RequireFile(
                engine + "/Contents/MacOS/" + Path.GetFileName(entries[0]),
                executable: true
            );
        }
        else
        {
            RequireFile("installer.dat");
            RequireFile(engine, executable: true);
        }
    }

    public static void VerifyInstalled(
        string root,
        JsonObject packages,
        IEnumerable<string> selected
    )
    {
        foreach (var id in selected)
        {
            if (packages[id] is not JsonNode package)
                continue;
            foreach (var (name, value) in package["file_records"]!.AsObject())
            {
                InstallationPaths.ValidateOwnedName(name);
                var path = Under(root, name);
                var record = value!;
                MacMetadata.ValidateRecord(record);
                if (Files.Text(record["type"]) == "symlink")
                {
                    Archive.Require(
                        new FileInfo(path).LinkTarget == Files.Text(record["target"]),
                        "Installed package link differs from the approved package: " + name
                    );
                }
                else
                {
                    Archive.Require(
                        Files.Text(record["type"]) == "file",
                        "Unsupported installed file record"
                    );
                    Files.Verify(path, record);
                    MacMetadata.Verify(path, record);
                    if (!OperatingSystem.IsWindows())
                    {
                        Archive.Require(
                            ((int)File.GetUnixFileMode(path) & 73) != 0
                                == record["executable"]!.GetValue<bool>(),
                            "Installed executable permissions differ from the approved package: "
                                + name
                        );
                    }
                }
            }
        }
    }
}
