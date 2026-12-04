namespace Wpilib.Installer;

/// <summary>Matches running windows to the same per-installation desktop entry
/// used by maintenance shortcuts. Wayland shells resolve icons through this ID.</summary>
public static class LinuxDesktopIdentity
{
    public static string ForRoot(string root) =>
        "org.wpilib.manager-" + ShortcutIntegration.Identity(Path.GetFullPath(root)) + "-manager";

    public static void Prepare(string root, string application, string home, string? data = null)
    {
        root = Path.GetFullPath(root);
        string profile = RecoveryFiles.Under(
            home,
            ".wpilib-manager/shortcuts/" + ShortcutIntegration.Identity(root)
        );
        RecoveryFiles.Directory(profile);
        Directory.CreateDirectory(profile);
        string basePath = string.IsNullOrWhiteSpace(data)
            ? RecoveryFiles.Under(home, ".local/share")
            : Path.GetFullPath(data);
        string destination = RecoveryFiles.Under(basePath, "applications");
        string receipt = RecoveryFiles.Under(
            profile,
            "entries-" + ShortcutIntegration.Identity(destination) + ".json"
        );
        bool installed =
            File.Exists(Path.Combine(root, ".wpilib-manager.json"))
            && File.Exists(Installation.AppPath(root));
        var entry = new ShortcutIntegration.Entry(
            ForRoot(root) + ".desktop",
            ShortcutIntegration.Desktop(
                root,
                "manager",
                "WPILib Manager",
                installed ? Installation.ReleaseYearFolder() ?? "" : "",
                ShortcutIntegration.Icon(profile),
                installed ? null : Path.GetFullPath(application),
                installer: !installed
            )
        );
        // Register before the first surface is mapped. A downloaded installer gets
        // a hidden entry; installation promotes it to the visible maintenance entry.
        // Opening the GUI must not prune the editor/tool shortcuts or adopt edits.
        var conflicts = ShortcutIntegration.Reconcile(
            destination,
            receipt,
            [entry],
            keepOtherEntries: true
        );
        Archive.Require(
            conflicts.Count == 0,
            "The manager desktop entry was changed or belongs to another application"
        );
    }
}
