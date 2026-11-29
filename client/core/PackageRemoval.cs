using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>
/// Removal depends on the packages actually installed, not a publisher's newer
/// catalog. Keep explicit choices and reject consumers whose dependency would go.
/// </summary>
public static class PackageRemoval
{
    public static JsonObject Remaining(
        JsonObject installed,
        IReadOnlySet<string> selected,
        bool uninstall
    )
    {
        Archive.Require(
            uninstall || selected.Count > 0,
            "Select at least one installed package to remove"
        );
        Archive.Require(
            selected.All(installed.ContainsKey),
            "Remove requires installed components"
        );
        var remaining = installed.DeepClone().AsObject();
        foreach (var id in selected)
        {
            remaining.Remove(id);
        }
        foreach (var (id, record) in remaining)
        {
            Archive.Require(
                !(record!["dependencies"]?.AsObject().Any(d => selected.Contains(d.Key)) ?? false),
                "Cannot remove dependency of installed package " + id
            );
        }
        Bundle.ValidatePlan(remaining);
        return remaining;
    }
}
