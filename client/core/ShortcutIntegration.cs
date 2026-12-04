using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// User-specific OS entries are derived from committed inventory, never publisher
// paths. Their independent receipt can resume after package commit or process loss.
internal static class ShortcutIntegration
{
    internal sealed record Entry(string Name, byte[]? Bytes, string? Link = null);

    internal static string Identity(string root) =>
        Storage.Hash(Encoding.UTF8.GetBytes(root))[..24];

    internal static Dictionary<string, string> Applications(JsonObject packages)
    {
        var names = new Dictionary<string, string> { ["manager"] = "WPILib Manager" };
        if (packages["org.wpilib.vscode"] is not null)
        {
            names["editor"] = "WPILib VS Code";
        }
        foreach (string name in ToolIntegration.Names)
        {
            if (packages["org.wpilib." + name] is not null)
            {
                names[name] = name switch
                {
                    "glass" => "Glass",
                    "outlineviewer" => "OutlineViewer",
                    "sysid" => "SysId",
                    "datalogtool" => "Data Log Tool",
                    "wpical" => "WPIcal",
                    "elastic" => "Elastic (WPILib)",
                    _ => "AdvantageScope (WPILib)",
                };
            }
        }
        if (packages["org.wpilib.docs.guide"] is not null)
            names["documentation"] = "WPILib Documentation";
        return names;
    }

    internal static string[] Arguments(string root, string id) =>
        id == "manager"
            ? ["--maintenance-action", "modify", "--root", root]
            : ["--command", "launch-" + id, "--root", root];

    internal static string DesktopArgument(string value)
    {
        Archive.Require(!value.Any(char.IsControl), "Control character in shortcut argument");
        // Desktop Entry string unescaping precedes Exec quoting. Percent is a
        // field-code escape, not shell expansion; no shell is used here.
        string quoted = value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("`", "\\`")
            .Replace("$", "\\$")
            .Replace("%", "%%");
        return "\"" + quoted.Replace("\\", "\\\\") + "\"";
    }

    internal static byte[] Desktop(
        string root,
        string id,
        string label,
        string year,
        string? icon = null,
        string? application = null,
        bool installer = false,
        string? windowClass = null
    )
    {
        string manager = application ?? Installation.AppPath(root);
        // GIO checks the executable token before expanding literal percent codes.
        // A fixed env executable lets even percent-containing roots be arguments.
        string command = string.Join(
            ' ',
            new[] { "/usr/bin/env", "--", manager }
                .Concat(installer ? ["--root", root] : Arguments(root, id))
                .Select(DesktopArgument)
        );
        return Encoding.UTF8.GetBytes(
            "[Desktop Entry]\nType=Application\nVersion=1.0\nName="
                + (label + " " + year).Trim()
                + "\nExec="
                + command
                + "\nTerminal=false\nCategories=Development;Science;\nStartupNotify=false\n"
                + (icon is null ? "" : "Icon=" + icon.Replace("\\", "\\\\") + "\n")
                + (
                    windowClass is not null || id == "manager"
                        ? "StartupWMClass="
                            + (windowClass ?? LinuxDesktopIdentity.ForRoot(root))
                            + "\n"
                        : ""
                )
                + (installer ? "NoDisplay=true\n" : "")
        );
    }

    // Receipts contain bounded single filenames, never paths outside this OS entry directory.
    static bool ValidName(string name) =>
        name.Length is > 0 and < 180
        && name.All(c => char.IsAsciiLetterOrDigit(c) || "-_. ()".Contains(c))
        && !name.StartsWith('.')
        && (
            name.EndsWith(".desktop")
            || name.EndsWith(".lnk")
            || name.EndsWith(".app")
            || name.EndsWith(".sh")
            || name.EndsWith(".bat")
            || name.EndsWith(".ps1")
        );

    static string? Fingerprint(string path)
    {
        var attributes = RecoveryFiles.Attributes(path);
        if (attributes is null)
        {
            return null;
        }
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            return "link:"
                + Storage.Hash(Encoding.UTF8.GetBytes(new FileInfo(path).LinkTarget ?? ""));
        }
        Archive.Require(
            (attributes & FileAttributes.Directory) == 0,
            "Shortcut name is a directory"
        );
        return "file:" + Storage.Hash(Storage.ReadBounded(path, 128 * 1024, "shortcut"));
    }

    // Save both old and prospective identities before a mutation. An interrupted
    // write is recognized on retry, without adopting a foreign or edited entry.
    internal static JsonArray Reconcile(
        string destination,
        string receipt,
        IReadOnlyList<Entry> desired,
        Action<string>? checkpoint = null,
        bool keepOtherEntries = false
    )
    {
        RecoveryFiles.Directory(destination);
        RecoveryFiles.Directory(Path.GetDirectoryName(receipt)!);
        Directory.CreateDirectory(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
        if (RecoveryFiles.Attributes(receipt) is not null)
        {
            Files.RejectLink(receipt);
        }
        if (RecoveryFiles.Attributes(receipt + ".lock") is not null)
        {
            Files.RejectLink(receipt + ".lock");
        }
        using var gate = new FileStream(
            receipt + ".lock",
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        JsonObject owned = File.Exists(receipt)
            ? Storage.Object(Storage.ReadBounded(receipt, 128 * 1024, "shortcut receipt"))
            : new JsonObject();
        Archive.Require(
            owned.Count <= 32
                && owned.All(p =>
                    ValidName(p.Key)
                    && p.Value is JsonArray a
                    && a.Count is > 0 and <= 2
                    && a.All(v =>
                        v is JsonValue value
                        && value.TryGetValue<string>(out var hash)
                        && hash.Length == 69
                        && (hash.StartsWith("file:") || hash.StartsWith("link:"))
                        && hash[5..].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
                    )
                ),
            "Invalid shortcut ownership receipt"
        );
        Archive.Require(
            desired.Count <= 16
                && desired.All(e => ValidName(e.Name) && (e.Bytes is null) != (e.Link is null)),
            "Invalid derived shortcut entries"
        );
        var entries = desired.ToDictionary(e => e.Name, StringComparer.Ordinal);
        var conflicts = new JsonArray();
        foreach (
            string name in owned
                .Select(p => p.Key)
                .Union(entries.Keys)
                .Order(StringComparer.Ordinal)
                .ToArray()
        )
        {
            if (keepOtherEntries && !entries.ContainsKey(name))
                continue;
            string path = RecoveryFiles.Under(destination, name);
            string? actual;
            try
            {
                actual = Fingerprint(path);
            }
            catch (IOException)
            {
                conflicts.Add((JsonNode)JsonValue.Create(name)!);
                continue;
            }
            var prior = owned[name] as JsonArray;
            if (actual is not null && (prior is null || !prior.Any(v => Files.Text(v) == actual)))
            {
                conflicts.Add((JsonNode)JsonValue.Create(name)!);
                continue;
            }
            if (!entries.TryGetValue(name, out var entry))
            {
                if (actual is not null)
                {
                    File.Delete(path);
                    DurableFile.DirectoryBarrier(destination);
                }
                owned.Remove(name);
                DurableFile.Write(receipt, Archive.Canonical(owned));
                continue;
            }
            string next = entry.Bytes is not null
                ? "file:" + Storage.Hash(entry.Bytes)
                : "link:" + Storage.Hash(Encoding.UTF8.GetBytes(entry.Link!));
            if (actual != next)
            {
                owned[name] =
                    actual is null || actual == next
                        ? new JsonArray(next)
                        : new JsonArray(actual, next);
                DurableFile.Write(receipt, Archive.Canonical(owned));
                checkpoint?.Invoke("prepared");
                string temporary = Path.Combine(
                    destination,
                    ".wpilib-shortcut-" + Guid.NewGuid().ToString("N")
                );
                try
                {
                    if (entry.Bytes is not null)
                    {
                        using var file = new FileStream(
                            temporary,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None
                        );
                        file.Write(entry.Bytes);
                        DurableFile.Flush(file);
                    }
                    else
                    {
                        Directory.CreateSymbolicLink(temporary, entry.Link!);
                    }
                    Archive.Require(
                        Fingerprint(path) == actual,
                        "Shortcut changed during publication"
                    );
                    // A link is a directory entry, not a directory to traverse.
                    if (entry.Link is not null)
                    {
                        if (actual is not null)
                        {
                            File.Delete(path);
                        }
                        Directory.Move(temporary, path);
                    }
                    else
                    {
                        File.Move(temporary, path, actual is not null);
                    }
                    DurableFile.DirectoryBarrier(destination);
                    checkpoint?.Invoke("published");
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
            owned[name] = new JsonArray(next);
            DurableFile.Write(receipt, Archive.Canonical(owned));
        }
        return conflicts;
    }

    internal static string Icon(string profile)
    {
        using var source = typeof(ShortcutIntegration).Assembly.GetManifestResourceStream(
            "shortcut-icon.png"
        )!;
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        byte[] bytes = buffer.ToArray();
        string path = RecoveryFiles.Under(profile, "wpilib-" + Storage.Hash(bytes) + ".png");
        if (RecoveryFiles.Attributes(path) is null)
        {
            using var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None
            );
            file.Write(bytes);
            DurableFile.Flush(file);
        }
        else
        {
            Files.RejectLink(path);
            Archive.Require(
                Storage.Hash(Storage.ReadBounded(path, 128 * 1024, "shortcut icon"))
                    == Storage.Hash(bytes),
                "Shortcut icon changed"
            );
        }
        Archive.Require(!path.Any(char.IsControl), "Control character in shortcut icon path");
        return path;
    }

    internal static JsonObject Refresh(
        string root,
        JsonObject packages,
        string year,
        string home,
        string? data = null,
        string? programs = null,
        string? desktop = null
    )
    {
        _ = InstallationDestination.ForRelease(year, "linux", home, null, data);
        string identity = Identity(root);
        string profile = RecoveryFiles.Under(home, ".wpilib-manager/shortcuts/" + identity);
        Directory.CreateDirectory(profile);
        string destination;
        var entries = new List<Entry>();
        var names = Applications(packages);
        string editorDesktopId = EditorIntegration.LinuxDesktopId(
            packages["org.wpilib.vscode"]?.AsObject()
        )
            ?? "org.wpilib.manager-" + identity + "-editor";
        if (OperatingSystem.IsMacOS())
        {
            destination = RecoveryFiles.Under(home, "Applications");
            string app = Path.GetDirectoryName(
                Path.GetDirectoryName(Path.GetDirectoryName(Installation.AppPath(root)))
            )!;
            entries.Add(new Entry("WPILib Manager " + year + " " + identity + ".app", null, app));
        }
        else if (OperatingSystem.IsWindows())
        {
            Archive.Require(
                !string.IsNullOrWhiteSpace(programs) && Path.IsPathFullyQualified(programs),
                "No per-user Start menu folder"
            );
            destination = Path.Combine(programs!, "WPILib " + year + " " + identity);
            RecoveryFiles.Directory(programs!);
            foreach (var (id, label) in names)
            {
                entries.Add(
                    new Entry(
                        label + ".lnk",
                        WindowsShortcut.Create(
                            Installation.AppPath(root),
                            Arguments(root, id),
                            profile
                        )
                    )
                );
            }
        }
        else
        {
            string basePath = string.IsNullOrWhiteSpace(data)
                ? RecoveryFiles.Under(home, ".local/share")
                : Path.GetFullPath(data);
            destination = RecoveryFiles.Under(basePath, "applications");
            string icon = Icon(profile);
            foreach (var (id, label) in names)
            {
                entries.Add(
                    new Entry(
                        (
                            id == "editor"
                                ? editorDesktopId
                                : "org.wpilib.manager-" + identity + "-" + id
                        ) + ".desktop",
                        Desktop(
                            root,
                            id,
                            label,
                            year,
                            icon,
                            windowClass: id == "editor" ? editorDesktopId : null
                        )
                    )
                );
            }
        }
        string receipt = RecoveryFiles.Under(profile, "entries-" + Identity(destination) + ".json");
        var conflicts = Reconcile(destination, receipt, entries);
        if (!OperatingSystem.IsMacOS())
        {
            desktop ??=
                OperatingSystem.IsWindows()
                && home == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                    ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
                    : Path.Combine(home, "Desktop");
            var desktopEntries = OperatingSystem.IsWindows()
                ? entries
                    .Select(e => new Entry(
                        Path.GetFileNameWithoutExtension(e.Name)
                            + " "
                            + year
                            + " "
                            + identity
                            + ".lnk",
                        e.Bytes
                    ))
                    .ToList()
                : entries.Where(e => e.Name == editorDesktopId + ".desktop").ToList();
            var extra = Reconcile(
                desktop,
                RecoveryFiles.Under(profile, "desktop-" + Identity(desktop) + ".json"),
                desktopEntries
            );
            if (OperatingSystem.IsLinux())
                foreach (var entry in desktopEntries)
                {
                    string path = RecoveryFiles.Under(desktop, entry.Name);
                    if (
                        entry.Bytes is not null
                        && Fingerprint(path) == "file:" + Storage.Hash(entry.Bytes)
                    )
                        File.SetUnixFileMode(
                            path,
                            File.GetUnixFileMode(path) | UnixFileMode.UserExecute
                        );
                }
            foreach (var conflict in extra)
                conflicts.Add(conflict!.DeepClone());
        }
        return new JsonObject
        {
            ["status"] = conflicts.Count == 0 ? "ok" : "conflict",
            ["directory"] = destination,
            ["preserved"] = conflicts,
        };
    }

    internal static JsonObject TryRefresh(string root, JsonObject packages, Action<string> log)
    {
        string? year = Installation.ReleaseYearFolder();
        if (year is null)
        {
            return new JsonObject { ["status"] = "not-configured" };
        }
        var integrationErrors = new JsonArray();
        void Configure(Action action)
        {
            try
            {
                action();
            }
            catch (Exception error)
                when (error
                        is IOException
                            or UnauthorizedAccessException
                            or System.Text.Json.JsonException
                )
            {
                integrationErrors.Add((JsonNode?)JsonValue.Create(error.Message));
                log("Packages are committed, but user setup needs attention: " + error.Message);
            }
        }
        Configure(() => ShellIntegration.Refresh(root, packages, year));
        if (packages["org.wpilib.vscode"] is not null)
            Configure(() =>
                EditorIntegration.Prepare(
                    root,
                    packages,
                    RecoveryFiles.Under(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".wpilib-manager/editor/" + Identity(root)
                    )
                )
            );
        try
        {
            var result = Refresh(
                root,
                packages,
                year,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            );
            if (Files.Text(result["status"]) != "ok")
            {
                log(
                    "User-edited or foreign shortcuts were preserved. Run refresh-shortcuts after moving conflicts."
                );
            }
            if (integrationErrors.Count > 0)
            {
                result["status"] = "error";
                result["integration_errors"] = integrationErrors;
            }
            return result;
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or System.ComponentModel.Win32Exception
                        or System.Runtime.InteropServices.COMException
                        or System.Text.Json.JsonException
            )
        {
            log(
                "Packages are committed, but shortcuts could not be refreshed. Retry with --command refresh-shortcuts. "
                    + error.Message
            );
            return new JsonObject { ["status"] = "error", ["error"] = error.Message };
        }
    }
}
