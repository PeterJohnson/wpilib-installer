using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Wpilib.Installer;

// Signed per-package file records are the durable claims. Never infer consumers
// from an installed POM or a Gradle cache, and never share arbitrary payloads.
internal static class MavenArtifacts
{
    internal static bool Shareable(string name, JsonNode? record)
    {
        var parts = name.Split('/');
        if (
            parts.Length < 5
            || parts[0] != "maven"
            || parts
                .Skip(1)
                .Any(p =>
                    p.Length == 0
                    || p is "." or ".."
                    || !p.All(c => char.IsAsciiLetterOrDigit(c) || "-_.+".Contains(c))
                )
            || record?["type"]?.GetValue<string>() != "file"
            || record["executable"]?.GetValue<bool>() != false
            || record["xattrs"] is not null
        )
            return false;
        string artifact = parts[^3],
            version = parts[^2],
            file = parts[^1];
        return file.StartsWith(artifact + "-" + version + ".", StringComparison.Ordinal)
            || file.StartsWith(artifact + "-" + version + "-", StringComparison.Ordinal)
            || version.EndsWith("-SNAPSHOT", StringComparison.Ordinal)
                && (
                    file == "maven-metadata.xml"
                    || file.StartsWith("maven-metadata.xml.", StringComparison.Ordinal)
                    || Regex.IsMatch(
                        file,
                        "^"
                            + Regex.Escape(artifact + "-" + version[..^9])
                            + @"-\d{8}\.\d{6}-\d+[.-]",
                        RegexOptions.CultureInvariant
                    )
                );
    }

    internal static void AddClaim(
        Dictionary<string, (string Name, JsonNode? Record)> claims,
        string name,
        JsonNode? record
    )
    {
        if (claims.TryGetValue(name, out var previous))
            Archive.Require(
                previous.Name == name
                    && Shareable(name, record)
                    && JsonNode.DeepEquals(previous.Record, record),
                "Conflicting package ownership or Maven artifact content: " + name
            );
        else
            claims.Add(name, (name, record));
    }

    internal static Dictionary<string, JsonNode> Records(JsonObject packages)
    {
        var result = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var (_, package) in packages)
        foreach (var (name, record) in package!["file_records"]?.AsObject() ?? new JsonObject())
            if (Shareable(name, record))
            {
                Archive.Require(
                    !result.TryGetValue(name, out var old) || JsonNode.DeepEquals(old, record),
                    "Conflicting Maven artifact claims: " + name
                );
                result[name] = record!;
            }
        return result;
    }

    internal static void Reconcile(
        string root,
        JsonObject before,
        JsonObject after,
        IEnumerable<string> affected,
        Action<string, JsonNode> restore,
        Action<string>? checkpoint = null
    )
    {
        var previous = Records(before);
        var desired = Records(after);
        var owned = after
            .SelectMany(p => p.Value!["owned_files"]!.AsArray().Select(Files.Text))
            .ToHashSet(StringComparer.Ordinal);
        foreach (
            string name in affected.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
        )
        {
            if (!previous.ContainsKey(name) && !desired.ContainsKey(name))
                continue;
            string path = RecoveryFiles.Under(root, name);
            if (RecoveryFiles.Attributes(path) is not null)
                Files.RejectLink(path);
            if (desired.TryGetValue(name, out var record))
            {
                bool correct = false;
                try
                {
                    Files.Verify(path, record);
                    correct = true;
                }
                catch (IOException) { }
                if (!correct)
                {
                    Archive.Require(
                        previous.TryGetValue(name, out var old) && JsonNode.DeepEquals(old, record),
                        "Qt did not install the approved Maven artifact: " + name
                    );
                    // Qt can undo another component's original Extract operation.
                    // Restore only a verified preimage matching a surviving signed claim.
                    restore(name, record);
                    checkpoint?.Invoke("maven-restored");
                }
                Files.Verify(path, record);
            }
            else if (!owned.Contains(name) && File.Exists(path))
            {
                // Qt undo can resurrect an earlier extraction backup after the
                // last consumer is removed. It is no longer part of the plan.
                File.Delete(path);
                DurableFile.DirectoryBarrier(Path.GetDirectoryName(path)!);
                checkpoint?.Invoke("maven-removed");
            }
        }
    }
}
