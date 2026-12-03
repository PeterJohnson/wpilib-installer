using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// A fixed, derived compatibility alias, never an arbitrary publisher/journal path.
// No existing file or link is replaced. The alias remains useful after package
// uninstall because the public manager and verified maintenance cache remain.
internal static class InstallationCompatibilityLink
{
    internal static string StateKey =>
        OperatingSystem.IsMacOS() ? "macos_compatibility_link" : "linux_compatibility_link";
    static string Platform => OperatingSystem.IsMacOS() ? "macos" : "linux";

    static string Alias(string home, string yearFolder, string platform) =>
        Path.GetFullPath(
            Path.Combine(home, platform == "macos" ? ".wpilib" : "wpilib", yearFolder)
        );

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static string? Plan(string root, JsonObject? before, string? yearFolder)
    {
        if ((!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) || yearFolder is null)
            return null;
        string? path = before?[StateKey]?.GetValue<string>();
        if (path is null)
            path = ForRoot(
                root,
                yearFolder,
                Home,
                Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
                Platform
            );
        if (path is not null)
            Require(root, path, yearFolder, Home, Platform);
        return path;
    }

    internal static string? ForRoot(
        string root,
        string yearFolder,
        string home,
        string? data,
        string platform = "linux"
    )
    {
        string destination = Path.GetFullPath(
            InstallationDestination.ForRelease(yearFolder, platform, home, null, data)
        );
        string alias = Alias(home, yearFolder, platform);
        return Path.GetFullPath(root) == destination && alias != destination ? alias : null;
    }

    internal static void Require(
        string root,
        string path,
        string yearFolder,
        string home,
        string platform = "linux"
    )
    {
        // Validate the release folder even when checking a retained receipt.
        Archive.Require(platform is "linux" or "macos", "Unsupported compatibility platform");
        _ = InstallationDestination.ForRelease(yearFolder, platform, home, null, null);
        Archive.Require(
            Path.IsPathFullyQualified(root)
                && path == Alias(home, yearFolder, platform)
                && path != root,
            "Invalid installation compatibility link receipt"
        );
        RecoveryFiles.Directory(home);
        if (ParentProvidesAlias(root, path))
            return;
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

    static bool ParentProvidesAlias(string root, string path)
    {
        string parent = Path.GetDirectoryName(path)!;
        string? target = new DirectoryInfo(parent).LinkTarget;
        if (target is null)
        {
            RecoveryFiles.Directory(parent);
            return false;
        }
        // Existing installers/users may link the entire wpilib directory. In
        // that layout path already names root; creating a year link would create
        // a self-link in the actual installation. Never mutate this parent link.
        target = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(target, Path.GetDirectoryName(parent)!)
        );
        Archive.Require(
            Path.Combine(target, Path.GetFileName(path)) == root,
            "The WPILib compatibility path is already in use: "
                + parent
                + ". Its link must point directly to "
                + Path.GetDirectoryName(root)
                + "."
        );
        RecoveryFiles.Directory(target);
        RecoveryFiles.Directory(root);
        return true;
    }

    internal static void Require(string root, JsonObject? before, JsonObject after)
    {
        foreach (var key in new[] { "linux_compatibility_link", "macos_compatibility_link" })
            if (key != StateKey)
                Archive.Require(
                    before?[key] is null && after[key] is null,
                    "Compatibility receipt on another platform"
                );
        string? path = after[StateKey]?.GetValue<string>();
        if (before?[StateKey] is not null)
            Archive.Require(
                JsonNode.DeepEquals(before[StateKey], after[StateKey]),
                "Installation compatibility receipt changed"
            );
        if (path is null)
            return;
        Archive.Require(
            OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Installation compatibility receipt on another platform"
        );
        string yearFolder = Installation.ReleaseYearFolder()
            ?? throw new IOException(
                "Installation compatibility receipt requires a release-configured manager"
            );
        Require(root, path, yearFolder, Home, Platform);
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
        Publish(root, path, Installation.ReleaseYearFolder()!, Home, checkpoint, Platform);
    }

    internal static void Publish(
        string root,
        string path,
        string yearFolder,
        string home,
        Action<string> checkpoint,
        string platform = "linux"
    )
    {
        Require(root, path, yearFolder, home, platform);
        if (ParentProvidesAlias(root, path))
        {
            checkpoint(platform + "-compatibility-link");
            return;
        }
        string parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        Require(root, path, yearFolder, home, platform);
        if (RecoveryFiles.Attributes(path) is null)
            Directory.CreateSymbolicLink(path, root); // Atomic, fails if the name appeared.
        Require(root, path, yearFolder, home, platform);
        DurableFile.DirectoryBarrier(parent);
        DurableFile.DirectoryBarrier(home);
        checkpoint(platform + "-compatibility-link");
    }
}
