using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class PackageRemovalTests
{
    static JsonObject Package(string id, params string[] dependencies) =>
        new()
        {
            ["id"] = id,
            ["name"] = id,
            ["version"] = "1.0.0",
            ["owned_files"] = new JsonArray(id + ".txt"),
            ["dependencies"] = new JsonObject(
                dependencies.Select(d => new KeyValuePair<string, JsonNode?>(
                    d,
                    JsonValue.Create("1.0.0")
                ))
            ),
        };

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }
        throw new Exception("Unsafe or empty selected-package removal was accepted");
    }

    public static void Run()
    {
        var packages = new JsonObject
        {
            ["runtime"] = Package("runtime"),
            ["sdk"] = Package("sdk", "runtime"),
            ["tools"] = Package("tools"),
        };
        var original = Archive.Canonical(packages);
        HashSet<string> Select(params string[] ids) => new(ids, StringComparer.Ordinal);
        Reject(() => PackageRemoval.Remaining(packages, Select("runtime"), false));
        Reject(() => PackageRemoval.Remaining(packages, Select("missing"), false));
        Reject(() => PackageRemoval.Remaining(packages, Select(), false));
        var remaining = PackageRemoval.Remaining(packages, Select("sdk"), false);
        if (
            remaining.Count != 2
            || !remaining.ContainsKey("runtime")
            || !remaining.ContainsKey("tools")
        )
        {
            throw new Exception("Removal silently discarded dependencies or unrelated tools");
        }
        remaining["tools"]!["version"] = "2.0.0";
        if (!original.SequenceEqual(Archive.Canonical(packages)))
        {
            throw new Exception("Planning removal mutated installed records");
        }
        remaining = PackageRemoval.Remaining(packages, Select("sdk", "runtime"), false);
        if (remaining.Count != 1 || !remaining.ContainsKey("tools"))
        {
            throw new Exception("An explicit dependent-and-runtime removal was not honored");
        }
        if (
            PackageRemoval.Remaining(packages, Select("sdk", "runtime", "tools"), true).Count != 0
            || PackageRemoval.Remaining(new JsonObject(), Select(), true).Count != 0
        )
        {
            throw new Exception("All-package uninstall was not complete and idempotent");
        }
        Console.WriteLine(
            "Passed installed dependency removal, explicit selection and immutable planning contracts"
        );
    }
}
