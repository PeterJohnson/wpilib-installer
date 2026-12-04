using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public static class WorkloadSelection
{
    public static readonly IReadOnlyList<string> Names = new[] { "java", "cpp", "tools" };

    static HashSet<string> Members(JsonObject profiles, string name) =>
        (profiles[name] as JsonArray ?? []).Select(Files.Text).ToHashSet(StringComparer.Ordinal);

    public static bool? State(JsonObject profiles, string name, IReadOnlySet<string> included)
    {
        var members = Members(profiles, name);
        if (members.Count == 0)
            return false;
        // Common editor/docs packages alone do not mean both languages are selected.
        var distinctive = members
            .Except(Names.Where(n => n != name).SelectMany(n => Members(profiles, n)))
            .ToHashSet();
        if (!(distinctive.Count == 0 ? members : distinctive).Overlaps(included))
            return false;
        return members.IsSubsetOf(included) ? true : null;
    }

    public static HashSet<string> Toggle(
        JsonObject packages,
        JsonObject profiles,
        IReadOnlySet<string> roots,
        string name,
        bool selected
    )
    {
        var next = roots.ToHashSet(StringComparer.Ordinal);
        var members = Members(profiles, name);
        if (selected)
            next.UnionWith(members.Where(packages.ContainsKey));
        else
        {
            var included = PackageSelection.Expand(packages, roots);
            var shared = Names
                .Where(n => n != name && State(profiles, n, included) != false)
                .SelectMany(n => Members(profiles, n))
                .ToHashSet();
            next.ExceptWith(members.Except(shared));
        }
        return next;
    }
}
