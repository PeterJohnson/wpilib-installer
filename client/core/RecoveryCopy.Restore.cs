using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    public static void RestoreFile(
        string backup,
        JsonObject saved,
        string destination,
        JsonObject? expected,
        string staging,
        CancellationToken token = default,
        Action<string>? checkpoint = null
    )
    {
        token.ThrowIfCancellationRequested();
        Archive.Require(
            Path.IsPathFullyQualified(destination),
            "Recovery requires an absolute path"
        );
        RecoveryFiles.Directory(Path.GetDirectoryName(destination)!);
        RecoveryFiles.Directory(Path.GetDirectoryName(staging)!);
        void VerifyDestination()
        {
            if (expected is null)
                Archive.Require(
                    RecoveryFiles.Attributes(destination) is null,
                    "Recovery destination appeared"
                );
            else
                Verify(destination, expected, token);
        }
        Verify(backup, saved, token);
        VerifyDestination();
        // Never rename the only backup. Prepare a second, independently verified
        // copy before replacing the installed name. A crash can leave this owned
        // staging file; the journal preserves it rather than guessing at cleanup.
        Compare(
            saved,
            Create(backup, staging, token),
            "Recovery source changed while staging restoration"
        );
        checkpoint?.Invoke("file-staged");
        VerifyDestination();
        Verify(staging, saved, token);
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && expected is not null)
            File.SetAttributes(
                destination,
                File.GetAttributes(destination) & ~FileAttributes.ReadOnly
            );
        DurableFile.Move(staging, destination, overwrite: expected is not null);
        // Windows rename can set FILE_ATTRIBUTE_ARCHIVE even when the saved
        // file had it cleared. Restore the complete attributes after publication.
        if (OperatingSystem.IsWindows())
            File.SetAttributes(
                destination,
                (FileAttributes)saved["metadata"]!["attributes"]!.GetValue<int>()
            );
        checkpoint?.Invoke("file-published");
        Verify(destination, saved, token);
    }

    // The journal owns scope, preservation of the interrupted state and ordering.
    // This primitive restores one object only; it never removes a conflicting
    // object, traverses children, follows a link or grants authority from a record.
    public static void RestoreStructure(
        string path,
        JsonObject saved,
        JsonObject? expected,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        Archive.Require(Path.IsPathFullyQualified(path), "Recovery requires an absolute path");
        RecoveryFiles.Directory(Path.GetDirectoryName(path)!);
        string kind = Files.Text(saved["kind"]);
        bool link = kind == "link";
        Archive.Require(kind is "directory" or "link", "Invalid recovery structure kind");
        Archive.Require(
            Files.Text(saved["platform"])
                == (
                    OperatingSystem.IsWindows() ? "windows"
                    : OperatingSystem.IsMacOS() ? "macos"
                    : "linux"
                )
                && Archive.Canonical(saved).Length <= AttributeTotalLimit,
            "Invalid recovery structure platform or size"
        );
        if (expected is null)
            Archive.Require(
                RecoveryFiles.Attributes(path) is null,
                "Recovery destination appeared"
            );
        else
            Compare(
                expected,
                InspectStructure(path, link, token),
                "Recovery structure changed after review"
            );
        if (OperatingSystem.IsWindows())
            RestoreWindowsStructure(path, saved, expected is null, token);
        else
            RestoreUnixStructure(path, saved, expected is null, token);
        Compare(
            saved,
            InspectStructure(path, link, token),
            "Restored structure differs from its recovery record"
        );
        DurableFile.DirectoryBarrier(Path.GetDirectoryName(path)!);
    }
}
