using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>Protects local files and path boundaries before handing a plan to Qt.</summary>
public static class InstallationPaths
{
    public static void ValidateOwnedName(string name)
    {
        Files.Safe(name);
        var top = name.Split('/')[0].ToLowerInvariant();
        Archive.Require(
            !top.StartsWith(".wpilib", StringComparison.Ordinal)
                && top
                    is not (
                        "wpilib-manager"
                        or "wpilibmanager.exe"
                        or "wpilib manager.app"
                        or "components.xml"
                        or ".dat"
                        or "installer.dat"
                        or "installerresources"
                        or "network.xml"
                        or "installationlog.txt"
                    ),
            "Package owns manager state: " + name
        );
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

    static void CheckDirectory(string path)
    {
        if (Attributes(path) is not FileAttributes attributes)
        {
            return;
        }
        Archive.Require(
            (attributes & FileAttributes.ReparsePoint) == 0,
            "Installation path contains a symbolic link or reparse point: " + path
        );
        Archive.Require(
            (attributes & FileAttributes.Directory) != 0,
            "Installation directory is blocked by an existing file: " + path
        );
    }

    public static void Check(
        string root,
        JsonObject before,
        JsonObject after,
        IEnumerable<string> selected,
        bool requireFresh = false
    )
    {
        CheckDirectory(root);
        if (requireFresh)
        {
            InstallationDestination.RequireFresh(root);
        }
        var claims = new Dictionary<string, (string Name, JsonNode? Record)>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var (_, package) in before)
        {
            foreach (var name in package!["owned_files"]!.AsArray().Select(Files.Text))
            {
                MavenArtifacts.AddClaim(claims, name, package["file_records"]?[name]);
            }
        }

        var previous = claims.ToDictionary(
            p => p.Key,
            p => p.Value.Record,
            StringComparer.OrdinalIgnoreCase
        );
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in selected)
        {
            foreach (var package in new[] { before[id], after[id] })
            {
                if (package is null)
                {
                    continue;
                }
                names.UnionWith(package["owned_files"]!.AsArray().Select(Files.Text));
            }
        }
        // Cache only within this pass. Apply performs a fresh pass after staging,
        // so a directory changed while reviewing/downloading is still rejected.
        var checkedDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            ValidateOwnedName(name);
            var parts = name.Split('/');
            var directory = root;
            foreach (var part in parts[..^1])
            {
                directory = Path.Combine(directory, part);
                if (checkedDirectories.Add(directory))
                {
                    CheckDirectory(directory);
                }
            }
            var path = Storage.Under(root, name);
            if (Attributes(path) is not FileAttributes attributes)
            {
                continue;
            }
            Archive.Require(
                previous.TryGetValue(name, out var old),
                "Package would overwrite a user-owned path: "
                    + path
                    + ". Move it before installing this package."
            );
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                // A recorded upstream link may be removed/replaced by its owning
                // package. A user-substituted link must never redirect extraction.
                Archive.Require(
                    old?["type"]?.GetValue<string>() == "symlink"
                        && new FileInfo(path).LinkTarget == old["target"]?.GetValue<string>(),
                    "Installed package path was replaced by a symbolic link or reparse point: "
                        + path
                );
            }
            else
            {
                Archive.Require(
                    (attributes & FileAttributes.Directory) == 0,
                    "Installed package file was replaced by a directory: " + path
                );
            }
        }
    }
}
