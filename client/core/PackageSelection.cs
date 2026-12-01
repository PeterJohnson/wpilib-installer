using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>
/// Keeps explicit user choices separate from dependencies. Profiles initialize
/// those choices; editing a profile never silently removes a required package.
/// </summary>
public sealed class PackageSelection(JsonObject packages, IEnumerable<string> initialRoots)
{
    readonly HashSet<string> roots = new(initialRoots, StringComparer.Ordinal);
    public IReadOnlySet<string> Roots => roots;
    public HashSet<string> Included => Expand(packages, roots);
    public HashSet<string> Required => Included.Except(roots).ToHashSet(StringComparer.Ordinal);

    public void Set(string id, bool selected)
    {
        Archive.Require(packages.ContainsKey(id), "Unknown requested component: " + id);
        Archive.Require(
            selected || !Required.Contains(id),
            "Package is required by the selection: " + id
        );
        if (selected)
        {
            roots.Add(id);
        }
        else
        {
            roots.Remove(id);
        }
    }

    public void ChooseProfile(JsonObject profiles, string name) => ChooseProfiles(profiles, [name]);

    public void ChooseProfiles(JsonObject profiles, IEnumerable<string> names)
    {
        var next = names
            .SelectMany(name =>
                (
                    profiles[name] as JsonArray ?? throw new IOException("Unknown profile: " + name)
                ).Select(Files.Text)
            )
            .ToHashSet(StringComparer.Ordinal);
        Expand(packages, next); // Validate before replacing the current choices.
        roots.Clear();
        roots.UnionWith(next);
    }

    public static HashSet<string> Expand(JsonObject packages, IEnumerable<string> selected)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var todo = new Stack<string>(selected);
        while (todo.TryPop(out var id))
        {
            if (!result.Add(id))
            {
                continue;
            }
            var package = packages[id]
                ?? throw new IOException("Unknown requested component: " + id);
            foreach (var dependency in package["dependencies"]?.AsObject().Select(x => x.Key) ?? [])
            {
                todo.Push(dependency);
            }
        }
        return result;
    }
}
