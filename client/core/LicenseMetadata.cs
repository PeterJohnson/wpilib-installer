using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>Plain text covered by the authenticated package record and plan approval.</summary>
public static class LicenseMetadata
{
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static int TextLength(string text)
    {
        try
        {
            return StrictUtf8.GetByteCount(text);
        }
        catch (EncoderFallbackException e)
        {
            throw new IOException("License text contains invalid Unicode", e);
        }
    }

    public static void Validate(JsonNode? value)
    {
        // Historical bundles predate inline notices and remain installable under
        // their archival authorization. The review UI identifies missing texts.
        if (value is null)
        {
            return;
        }
        Archive.Require(value is JsonArray, "Invalid package license list");
        var licenses = value.AsArray();
        Archive.Require(licenses.Count <= 256, "Too many package license texts");
        long total = 0;
        foreach (var item in licenses)
        {
            Archive.Require(
                item is JsonObject && item.AsObject().Count == 2,
                "Invalid license record"
            );
            var name = Files.Text(item!["name"]);
            var text = Files.Text(item["text"]);
            Archive.Require(
                !string.IsNullOrWhiteSpace(name)
                    && TextLength(name) <= 1024
                    && !name.Any(c => c < ' ' || c == '\u007f')
                    && !string.IsNullOrWhiteSpace(text)
                    && !text.Any(c =>
                        c < ' ' && c is not '\t' and not '\r' and not '\n' and not '\f'
                        || c == '\u007f'
                    ),
                "Invalid package license text or title"
            );
            int size = TextLength(text);
            Archive.Require(size <= 256 * 1024, "Package license text exceeds limit");
            total += size;
        }
        Archive.Require(total <= 2 * 1024 * 1024, "Combined package license text exceeds limit");
    }

    public static JsonArray ForReview(JsonObject packages, IEnumerable<string> selected)
    {
        var result = new JsonArray();
        foreach (var id in selected.Order(StringComparer.Ordinal))
        {
            var package = packages[id]!;
            Validate(package["licenses"]);
            var texts = package["licenses"] as JsonArray;
            if (texts is null || texts.Count == 0)
            {
                result.Add(
                    (JsonNode)
                        new JsonObject
                        {
                            ["package_id"] = id,
                            ["package_name"] = package["name"]?.DeepClone() ?? JsonValue.Create(id),
                            ["name"] = "License text not included in this catalog",
                            ["text"] =
                                "This catalog does not include inline license text. Review the license files supplied with this package before accepting its terms. No license text will be fetched from the internet.",
                            ["available"] = false,
                        }
                );
                continue;
            }
            foreach (var license in texts)
            {
                result.Add(
                    (JsonNode)
                        new JsonObject
                        {
                            ["package_id"] = id,
                            ["package_name"] = package["name"]?.DeepClone() ?? JsonValue.Create(id),
                            ["name"] = license!["name"]!.DeepClone(),
                            ["text"] = license["text"]!.DeepClone(),
                            ["available"] = true,
                        }
                );
            }
        }
        return result;
    }
}
