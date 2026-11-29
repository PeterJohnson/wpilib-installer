using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>
/// Removes only recognized download files in this installation's reserved cache
/// directories. Trust metadata is deliberately outside the cleanup namespace:
/// deleting rollback checkpoints would turn cleanup into a trust reset.
/// </summary>
public static class CacheCleanup
{
    public const string Consequence =
        "Cached offline installation and reinstallation may no longer work. Keep the original bundles and upstream archives, or use online downloads again. Installed packages, user files, the maintenance application and trust history will remain.";

    static bool Hex(string text, int length) =>
        text.Length == length && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    static string? Kind(string name, bool bundle)
    {
        string? copy = null;
        if (name.EndsWith(".tmp", StringComparison.Ordinal))
        {
            var parts = name.Split('.');
            if (parts.Length < 3 || !Hex(parts[^2], 32))
            {
                return null;
            }
            name = string.Join('.', parts[..^2]);
            copy = "interrupted copy";
        }
        if (bundle)
        {
            return name.EndsWith(".zip", StringComparison.Ordinal) && Hex(name[..^4], 64)
                ? copy ?? "offline bundle"
                : null;
        }
        if (Hex(name, 64))
        {
            return copy ?? "download";
        }
        return
            copy is null
            && name.EndsWith(".partial", StringComparison.Ordinal)
            && Hex(name[..^8], 64)
            ? "partial download"
            : null;
    }

    static FileAttributes? Attributes(string path)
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

    static bool DirectoryWithoutLinks(string path)
    {
        if (Attributes(path) is not FileAttributes attributes)
        {
            return false;
        }
        Archive.Require(
            (attributes & FileAttributes.ReparsePoint) == 0,
            "Cache path is a symbolic link or reparse point: " + path
        );
        Archive.Require(
            (attributes & FileAttributes.Directory) != 0,
            "Cache directory is blocked by a file: " + path
        );
        return true;
    }

    static (string Bundles, string Objects) Directories(string root)
    {
        // Check the selected parent and every directory below it. Do not reject
        // OS aliases above the selected parent, such as macOS /var -> /private/var.
        var parent = Path.GetDirectoryName(root)
            ?? throw new IOException("Invalid installation root");
        DirectoryWithoutLinks(parent);
        DirectoryWithoutLinks(root);
        var online = Path.Combine(parent, "." + Path.GetFileName(root) + ".online");
        DirectoryWithoutLinks(online);
        return (Path.Combine(root, ".wpilib-manager"), Path.Combine(online, "objects"));
    }

    static JsonObject Record(string path, string kind)
    {
        var attributes = File.GetAttributes(path);
        Archive.Require(
            (attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0,
            "Cache candidate is not a regular file: " + path
        );
        var info = new FileInfo(path);
        return new JsonObject
        {
            ["path"] = path,
            ["kind"] = kind,
            ["size"] = info.Length,
            ["modified_utc_ticks"] = info.LastWriteTimeUtc.Ticks,
            ["created_utc_ticks"] = info.CreationTimeUtc.Ticks,
        };
    }

    public static JsonObject Plan(
        string root,
        JsonObject inventory,
        CancellationToken cancellationToken = default
    )
    {
        root = Path.GetFullPath(root);
        var (bundles, objects) = Directories(root);
        var files = new JsonArray();
        long bytes = 0;
        foreach (var (directory, bundle) in new[] { (bundles, true), (objects, false) })
        {
            if (!DirectoryWithoutLinks(directory))
            {
                continue;
            }
            // Bound enumeration before sorting; Order would otherwise buffer an
            // arbitrarily large directory before the per-entry check could run.
            var entries = Directory.EnumerateFileSystemEntries(directory).Take(10001).ToArray();
            Archive.Require(entries.Length <= 10000, "Cache directory contains too many entries");
            // Do not recurse: unknown files, folders and metadata are never candidates.
            foreach (var path in entries.Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var kind = Kind(Path.GetFileName(path), bundle);
                if (kind is null)
                {
                    continue;
                }
                var record = Record(path, kind);
                bytes = checked(bytes + record["size"]!.GetValue<long>());
                files.Add((JsonNode)record);
            }
        }
        var binding = new JsonObject
        {
            ["schema"] = 1,
            ["operation"] = "clean-cache",
            ["installation"] = root,
            ["inventory"] = inventory.DeepClone(),
            ["files"] = files,
        };
        return new JsonObject
        {
            ["protocol_version"] = 1,
            ["status"] = "ok",
            ["operation"] = "clean-cache",
            ["installation"] = root,
            ["plan_id"] = Storage.Hash(Archive.Canonical(binding)),
            ["files"] = files.DeepClone(),
            ["selected_cache_bytes"] = bytes,
            ["inventory"] = inventory.DeepClone(),
            ["consequence"] = Consequence,
            ["changed"] = files.Count > 0,
        };
    }

    public static JsonObject Apply(
        string root,
        JsonObject inventory,
        string? expectedPlan,
        bool confirmed,
        OperationControl control,
        Action<string> log
    )
    {
        Archive.Require(confirmed, "Confirm download-cache removal with --confirm-cache-cleanup");
        Archive.Require(
            expectedPlan is not null,
            "Review a cache cleanup plan and supply --expected-plan"
        );
        var plan = Plan(root, inventory, control.Token);
        Archive.Require(
            Files.Text(plan["plan_id"]) == expectedPlan,
            "The cache or installation changed. Review a new cache cleanup plan."
        );
        control.BeginApply();
        control.Stage(OperationStage.CleaningCache);
        int removed = 0;
        long bytes = 0;
        foreach (var entry in plan["files"]!.AsArray())
        {
            var path = Files.Text(entry!["path"]);
            // Check again immediately before each unlink. Other manager operations
            // hold the same installation lock; never follow substituted cache links.
            Directories(Path.GetFullPath(root));
            DirectoryWithoutLinks(Path.GetDirectoryName(path)!);
            Archive.Require(
                JsonNode.DeepEquals(entry, Record(path, Files.Text(entry["kind"]))),
                "A cache file changed during cleanup; inspect the remaining files and review again."
            );
            File.Delete(path);
            removed++;
            bytes = checked(bytes + entry["size"]!.GetValue<long>());
            log("Removed cached " + Files.Text(entry["kind"]) + ": " + Path.GetFileName(path));
        }
        return new JsonObject
        {
            ["status"] = "ok",
            ["operation"] = "clean-cache",
            ["changed"] = removed > 0,
            ["removed_files"] = removed,
            ["removed_bytes"] = bytes,
            ["inventory"] = inventory.DeepClone(),
            ["consequence"] = Consequence,
        };
    }
}
