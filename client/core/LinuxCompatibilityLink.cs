using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// A fixed, derived compatibility alias, never an arbitrary publisher/journal path.
// No existing file or link is replaced. The alias remains useful after package
// uninstall because the public manager and verified maintenance cache remain.
internal static class LinuxCompatibilityLink
{
    internal const string StateKey = "linux_compatibility_link";

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static string? Plan(string root, JsonObject? before, string? yearFolder)
    {
        if (!OperatingSystem.IsLinux() || yearFolder is null)
            return null;
        string? path = before?[StateKey]?.GetValue<string>();
        if (path is null)
            path = ForRoot(
                root,
                yearFolder,
                Home,
                Environment.GetEnvironmentVariable("XDG_DATA_HOME")
            );
        if (path is not null)
            Require(root, path, yearFolder, Home);
        return path;
    }

    internal static string? ForRoot(string root, string yearFolder, string home, string? data)
    {
        string destination = Path.GetFullPath(
            InstallationDestination.ForRelease(yearFolder, "linux", home, null, data)
        );
        string alias = Path.GetFullPath(Path.Combine(home, "wpilib", yearFolder));
        return Path.GetFullPath(root) == destination && alias != destination ? alias : null;
    }

    internal static void Require(string root, string path, string yearFolder, string home)
    {
        // Validate the release folder even when checking a retained receipt.
        _ = InstallationDestination.ForRelease(yearFolder, "linux", home, null, null);
        Archive.Require(
            Path.IsPathFullyQualified(root)
                && path == Path.GetFullPath(Path.Combine(home, "wpilib", yearFolder))
                && path != root,
            "Invalid Linux compatibility link receipt"
        );
        RecoveryFiles.Directory(home);
        RecoveryFiles.Directory(Path.GetDirectoryName(path)!);
        if (RecoveryFiles.Attributes(path) is null)
            return;
        string? target = new FileInfo(path).LinkTarget;
        Archive.Require(
            target is not null && Path.GetFullPath(target, Path.GetDirectoryName(path)!) == root,
            "The WPILib compatibility path is already in use: "
                + path
                + ". Move the conflicting file, directory or link before continuing."
        );
    }

    internal static void Require(string root, JsonObject? before, JsonObject after)
    {
        string? path = after[StateKey]?.GetValue<string>();
        if (before?[StateKey] is not null)
            Archive.Require(
                JsonNode.DeepEquals(before[StateKey], after[StateKey]),
                "Linux compatibility receipt changed"
            );
        if (path is null)
            return;
        Archive.Require(
            OperatingSystem.IsLinux(),
            "Linux compatibility receipt on another platform"
        );
        string yearFolder = Installation.ReleaseYearFolder()
            ?? throw new IOException(
                "Linux compatibility receipt requires a release-configured manager"
            );
        Require(root, path, yearFolder, Home);
    }

    internal static void Publish(
        string root,
        JsonObject? before,
        JsonObject after,
        Action<string> checkpoint
    )
    {
        Require(root, before, after);
        if (after[StateKey] is not JsonValue value)
            return;
        string path = value.GetValue<string>();
        Publish(root, path, Installation.ReleaseYearFolder()!, Home, checkpoint);
    }

    internal static void Publish(
        string root,
        string path,
        string yearFolder,
        string home,
        Action<string> checkpoint
    )
    {
        Require(root, path, yearFolder, home);
        string parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        Require(root, path, yearFolder, home);
        if (RecoveryFiles.Attributes(path) is null)
            Directory.CreateSymbolicLink(path, root); // Atomic, fails if the name appeared.
        Require(root, path, yearFolder, home);
        DurableFile.DirectoryBarrier(parent);
        DurableFile.DirectoryBarrier(home);
        checkpoint("linux-compatibility-link");
    }
}
