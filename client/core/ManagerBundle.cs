using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// A macOS signature seals the entire bundle. Replacing its files one at a time
// can make both the old and new manager unlaunchable after an interruption.
[SupportedOSPlatform("macos")]
internal static class ManagerBundle
{
    const string StagedName = "manager.app";

    static string Relative(string name) =>
        name == "application"
            ? "Contents/MacOS/wpilib-manager"
            : "Contents/" + MacManagerAssets.Paths[name];

    static Dictionary<string, JsonNode?> Records(JsonObject assets, string field) =>
        assets.ToDictionary(pair => Relative(pair.Key), pair => pair.Value![field]);

    internal static void Verify(string bundle, Dictionary<string, JsonNode?> records)
    {
        RecoveryFiles.Directory(bundle);
        Archive.Require(Directory.Exists(bundle), "Missing manager application bundle");
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (relative, record) in records)
        {
            if (record is null)
            {
                continue;
            }
            for (
                string? parent = Path.GetDirectoryName(relative);
                !string.IsNullOrEmpty(parent);
                parent = Path.GetDirectoryName(parent)
            )
            {
                directories.Add(parent.Replace('\\', '/'));
            }
        }
        var pending = new Queue<string>();
        pending.Enqueue(bundle);
        int files = 0;
        while (pending.TryDequeue(out string? directory))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                Archive.Require(
                    (attributes & FileAttributes.ReparsePoint) == 0,
                    "Manager bundle contains a link"
                );
                string relative = Path.GetRelativePath(bundle, path).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Archive.Require(
                        directories.Contains(relative),
                        "Unrecognized manager bundle directory"
                    );
                    pending.Enqueue(path);
                }
                else
                {
                    Archive.Require(
                        records.TryGetValue(relative, out var record) && record is not null,
                        "Unrecognized manager bundle file; preserve it before updating"
                    );
                    RecoveryFiles.Verify(path, record!);
                    files++;
                }
            }
        }
        Archive.Require(
            files == records.Count(pair => pair.Value is not null),
            "Incomplete manager bundle"
        );
    }

    internal static void Prepare(
        string root,
        string journal,
        JsonObject assets,
        CancellationToken token
    )
    {
        string installed = RecoveryFiles.Under(root, "WPILib Manager.app");
        Verify(installed, Records(assets, "before"));
        string staged = RecoveryFiles.Under(journal, StagedName);
        Directory.CreateDirectory(staged, (UnixFileMode)448);
        foreach (var (name, asset) in assets)
        {
            token.ThrowIfCancellationRequested();
            OperationJournal.Copy(
                RecoveryFiles.Under(journal, name),
                RecoveryFiles.Under(staged, Relative(name)),
                asset!["record"]!,
                token
            );
        }
        Verify(staged, Records(assets, "record"));
    }

    internal static void Commit(string root, string journal, JsonObject assets)
    {
        Archive.Require(OperatingSystem.IsMacOS(), "Atomic bundle replacement requires macOS");
        string installed = RecoveryFiles.Under(root, "WPILib Manager.app");
        string staged = RecoveryFiles.Under(journal, StagedName);
        var oldRecords = Records(assets, "before");
        var newRecords = Records(assets, "record");
        // Both complete trees must match the approved versions. A retry after the
        // swap sees the new bundle at its final name and never swaps it back.
        bool alreadyUpdated = assets.All(pair =>
            JsonNode.DeepEquals(
                RecoveryFiles.Record(RecoveryFiles.Under(installed, Relative(pair.Key))),
                pair.Value!["record"]
            )
        );
        Verify(installed, alreadyUpdated ? newRecords : oldRecords);
        Verify(staged, alreadyUpdated ? oldRecords : newRecords);
        if (!alreadyUpdated)
        {
            // RENAME_SWAP = 2: Apple xnu bsd/sys/stdio.h.
            // Unsupported volumes fail without a non-atomic rename fallback.
            if (Swap(staged, installed, 2) != 0)
            {
                throw new IOException(
                    "Could not atomically replace the manager bundle",
                    new Win32Exception(Marshal.GetLastPInvokeError())
                );
            }
            OperationJournal.Checkpoint?.Invoke("manager-bundle-swapped");
        }
        DurableFile.DirectoryBarrier(root);
        DurableFile.DirectoryBarrier(journal);
        using var file = new FileStream(
            Installation.AppPath(root),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read
        );
        DurableFile.Flush(file);
    }

    internal static void RemoveStaged(string journal)
    {
        string staged = RecoveryFiles.Under(journal, StagedName);
        if (!Directory.Exists(staged))
        {
            return;
        }
        // Only fixed regular files are ours to remove. Foreign additions and
        // reparse points survive in the retired journal for manual inspection.
        foreach (
            string relative in MacManagerAssets.Paths.Keys.Prepend("application").Select(Relative)
        )
        {
            string path = RecoveryFiles.Under(staged, relative);
            if (
                RecoveryFiles.Attributes(path) is { } attributes
                && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
            )
            {
                File.Delete(path);
            }
        }
        foreach (
            string relative in new[]
            {
                "Contents/MacOS",
                "Contents/Resources",
                "Contents/_CodeSignature",
                "Contents",
                "",
            }
        )
        {
            string path = relative.Length == 0 ? staged : RecoveryFiles.Under(staged, relative);
            if (Directory.Exists(path))
            {
                Directory.Delete(path); // Never recursive; preserves unexpected data.
            }
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true)]
    static extern int Swap(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to,
        uint flags
    );
}
