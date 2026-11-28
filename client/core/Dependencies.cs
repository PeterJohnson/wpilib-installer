using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>Signed version constraints shared by the planner and Qt metadata checks.</summary>
public static class Dependencies
{
    static string VersionText(JsonNode? value)
    {
        Archive.Require(
            value is JsonValue scalar && scalar.TryGetValue<string>(out _),
            "Dependency version must be a string"
        );
        return Files.Text(value);
    }

    public static (string Operator, string Version)[] Bounds(JsonNode? value)
    {
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var legacy))
        {
            Files.Version(legacy);
            return [(">=", legacy)];
        }
        Archive.Require(value is JsonObject, "Invalid dependency constraint");
        var constraint = value!.AsObject();
        if (constraint.Count == 1 && constraint.ContainsKey("exact"))
        {
            var exact = VersionText(constraint["exact"]);
            Files.Version(exact);
            return [("=", exact)];
        }
        Archive.Require(
            constraint.Count == 2
                && constraint.ContainsKey("minimum")
                && constraint.ContainsKey("maximum_exclusive"),
            "Dependency requires exact or minimum and maximum_exclusive"
        );
        var minimum = VersionText(constraint["minimum"]);
        var maximum = VersionText(constraint["maximum_exclusive"]);
        Archive.Require(
            Files.Version(minimum) < Files.Version(maximum),
            "Dependency range must be nonempty"
        );
        return [(">=", minimum), ("<", maximum)];
    }

    public static bool Satisfies(string actual, JsonNode? constraint)
    {
        var version = Files.Version(actual);
        return Bounds(constraint)
            .All(bound =>
                bound.Operator switch
                {
                    "=" => version == Files.Version(bound.Version),
                    ">=" => version >= Files.Version(bound.Version),
                    _ => version < Files.Version(bound.Version),
                }
            );
    }

    public static IEnumerable<string> QtExpressions(JsonObject? dependencies)
    {
        // Full bounds are enforced before worker execution. Qt receives one lower
        // bound per ID: duplicate predicates cause IFW to reselect installed packages.
        foreach (var (id, constraint) in dependencies ?? new JsonObject())
            yield return id + "->=" + Bounds(constraint)[0].Version;
    }
}
