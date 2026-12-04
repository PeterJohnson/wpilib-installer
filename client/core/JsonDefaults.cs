using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Add defaults without reserializing JSONC comments, formatting or user values.
internal static class JsonDefaults
{
    internal static string Apply(string text, JsonObject defaults)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(
            bytes,
            new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }
        );
        reader.Read();
        Archive.Require(
            reader.TokenType == JsonTokenType.StartObject,
            "Editor settings must be an object"
        );
        int insertion = (int)reader.BytesConsumed;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var edits = new List<(int Start, int End, byte[] Value)>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string key = reader.GetString()!;
            Archive.Require(seen.Add(key), "Duplicate editor setting: " + key);
            reader.Read();
            int begin = (int)reader.TokenStartIndex;
            using var value = JsonDocument.ParseValue(ref reader);
            int end = (int)reader.BytesConsumed;
            if (
                defaults[key] is JsonObject nested
                && value.RootElement.ValueKind == JsonValueKind.Object
            )
                edits.Add(
                    (
                        begin,
                        end,
                        Encoding.UTF8.GetBytes(
                            Apply(Encoding.UTF8.GetString(bytes[begin..end]), nested)
                        )
                    )
                );
            else if (
                defaults[key] is JsonArray wanted
                && value.RootElement.ValueKind == JsonValueKind.Array
            )
            {
                // Sync exclusions are additive. Preserve configured runtimes and their defaults.
                var existing = JsonNode
                    .Parse(
                        value.RootElement.GetRawText(),
                        documentOptions: new JsonDocumentOptions
                        {
                            AllowTrailingCommas = true,
                            CommentHandling = JsonCommentHandling.Skip,
                        }
                    )!
                    .AsArray();
                var missing = wanted
                    .Where(v =>
                        v is JsonValue
                            ? !existing.Any(e => JsonNode.DeepEquals(e, v))
                            : key == "java.configuration.runtimes"
                                && v is JsonObject runtime
                                && !existing.Any(e =>
                                    e is JsonObject configured
                                    && JsonNode.DeepEquals(configured["name"], runtime["name"])
                                )
                    )
                    .Select(v =>
                    {
                        var copy = v!.DeepClone();
                        if (
                            copy is JsonObject runtime
                            && existing.Any(e =>
                                e is JsonObject configured
                                && configured["default"]?.ToString() == "true"
                            )
                        )
                            runtime["default"] = false;
                        return copy;
                    })
                    .ToArray();
                if (missing.Length > 0)
                {
                    string added =
                        string.Join(",", missing.Select(v => v!.ToJsonString()))
                        + (existing.Count > 0 ? "," : "");
                    edits.Add((begin + 1, begin + 1, Encoding.UTF8.GetBytes(added)));
                }
            }
        }
        Archive.Require(
            reader.TokenType == JsonTokenType.EndObject && !reader.Read(),
            "Invalid editor settings"
        );
        string prefix = string.Join(
            ",",
            defaults
                .Where(p => !seen.Contains(p.Key))
                .Select(p =>
                    JsonValue.Create(p.Key)!.ToJsonString() + ":" + p.Value!.ToJsonString()
                )
        );
        if (prefix.Length > 0)
            edits.Add(
                (insertion, insertion, Encoding.UTF8.GetBytes(prefix + (seen.Count > 0 ? "," : "")))
            );
        foreach (var edit in edits.OrderByDescending(e => e.Start))
            bytes = [.. bytes[..edit.Start], .. edit.Value, .. bytes[edit.End..]];
        return Encoding.UTF8.GetString(bytes);
    }
}
