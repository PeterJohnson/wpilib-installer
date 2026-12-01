using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Best-effort process inspection supplements OS file locking. It never terminates
// applications and cannot inspect another user's protected processes.
internal static class RunningApplications
{
    internal static void RequireClosed(
        string root,
        JsonObject? before,
        JsonObject after,
        IEnumerable<string> selected
    )
    {
        // A dependency already installed at the selected version is not being
        // replaced. Do not block an extension reinstall on an unchanged JDK.
        var changed = selected.Where(id =>
            before?[id] is null
            || after[id] is null
            || !JsonNode.DeepEquals(before[id]?["version"], after[id]?["version"])
            || !JsonNode.DeepEquals(before[id]?["file_records"], after[id]?["file_records"])
        );
        RequireClosed(root, before, changed);
    }

    internal static HashSet<string> Executables(JsonObject? packages, IEnumerable<string> selected)
    {
        var paths = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        if (packages is null)
        {
            return paths;
        }
        var components = selected.ToHashSet(StringComparer.Ordinal);
        // Language servers and extension hosts run inside the installed editor.
        if (components.Any(id => id.StartsWith("org.wpilib.vscode.", StringComparison.Ordinal)))
        {
            components.Add("org.wpilib.vscode");
        }
        foreach (string id in components)
        {
            if (packages[id]?["file_records"] is not JsonObject records)
            {
                continue;
            }
            foreach (var (name, record) in records)
            {
                if (
                    record?["type"]?.GetValue<string>() == "file"
                    && (
                        record["executable"]?.GetValue<bool>() == true
                        || OperatingSystem.IsWindows()
                            && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    paths.Add(name);
                }
            }
        }
        return paths;
    }

    internal static void RequireClosed(
        string root,
        JsonObject? packages,
        IEnumerable<string> selected
    )
    {
        var executables = Executables(packages, selected);
        if (executables.Count == 0)
        {
            return;
        }
        var active = new List<int>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    string? path = process.MainModule?.FileName;
                    if (
                        path is not null
                        && executables.Contains(Path.GetRelativePath(root, path).Replace('\\', '/'))
                    )
                    {
                        active.Add(process.Id);
                    }
                }
                catch (Win32Exception) { } // Protected processes are outside this inspection's authority.
                catch (InvalidOperationException) { } // A process may exit during enumeration.
            }
        }
        Archive.Require(
            active.Count == 0,
            "Close running installed applications and stop Gradle daemons before changing these packages. Process IDs: "
                + string.Join(", ", active.Order())
        );
    }
}
