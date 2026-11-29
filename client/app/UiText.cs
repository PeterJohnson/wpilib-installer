using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer.Ui;

/// <summary>
/// Embedded UI translations, independent of machine protocols and TUF data.
/// Source English remains readable at call sites and is the fallback for partial
/// translations. No OS language packs, ICU installation or external text files
/// are required. Numeric display currently retains invariant formatting.
/// </summary>
internal static class UiText
{
    const string Prefix = "wpilib.ui.";
    static IReadOnlyDictionary<string, string> messages = new Dictionary<string, string>();
    static bool pseudo;
    public static string Language { get; private set; } = "en";

    public static void Initialize(string? language = null, bool testing = false)
    {
        language = string.IsNullOrWhiteSpace(language) ? "en" : language.ToLowerInvariant();
        var baseline = Load("en");
        if (language == "qps-ploc")
        {
            if (!testing)
            {
                throw new IOException("The expanded test language requires a UI test report");
            }
            messages = baseline;
            pseudo = true;
        }
        else
        {
            if (language.Length > 32 || language.Any(c => !char.IsAsciiLetter(c) && c != '-'))
            {
                throw new IOException("Invalid UI language identifier");
            }
            var translated = language == "en" ? baseline : Load(language);
            foreach (var (key, value) in translated)
            {
                if (!baseline.ContainsKey(key))
                {
                    throw new IOException("Translation contains an unknown source message");
                }
                ValidateTranslation(key, value);
            }
            messages = baseline
                .Concat(translated)
                .GroupBy(p => p.Key)
                .ToDictionary(p => p.Key, p => p.Last().Value);
            pseudo = false;
        }
        Language = language;
    }

    internal static void ValidateTranslation(string source, string translated)
    {
        static HashSet<int> Slots(string text)
        {
            _ = CompositeFormat.Parse(text); // Validate alignment, escaping and format syntax first.
            var indices = new HashSet<int>();
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '{')
                {
                    continue;
                }
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i++;
                    continue;
                }
                int start = ++i;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                {
                    i++;
                }
                indices.Add(
                    int.Parse(
                        text.AsSpan(start, i - start),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture
                    )
                );
                i = text.IndexOf('}', i);
            }
            return indices;
        }
        if (!Slots(source).SetEquals(Slots(translated)))
        {
            throw new IOException("Translation changes the message arguments");
        }
    }

    static Dictionary<string, string> Load(string language)
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream(
            Prefix + language + ".json"
        ) ?? throw new IOException("UI language is not included in this application: " + language);
        if (stream.Length > 256 * 1024)
        {
            throw new IOException("UI translation catalog exceeds its size bound");
        }
        var root = JsonNode.Parse(stream)?.AsObject()
            ?? throw new IOException("Invalid UI catalog");
        if (
            root["schema"]?.GetValue<int>() != 1
            || root["language"]?.GetValue<string>() != language
        )
        {
            throw new IOException("UI catalog identity mismatch");
        }
        return root["messages"]!
            .AsObject()
            .ToDictionary(p => p.Key, p => p.Value!.GetValue<string>(), StringComparer.Ordinal);
    }

    public static string T(string source)
    {
        var translated = messages.TryGetValue(source, out var value) ? value : source;
        return pseudo ? Expand(translated) : translated;
    }

    public static string F(string source, params object?[] arguments) =>
        string.Format(CultureInfo.InvariantCulture, T(source), arguments);

    // Expanded/accented English exercises wrapping and glyphs without claiming a
    // human translation. Preserve composite-format tokens and their arguments.
    static string Expand(string source)
    {
        var result = new StringBuilder("[ ");
        bool argument = false;
        foreach (var c in source)
        {
            if (c == '{')
            {
                argument = true;
            }
            result.Append(
                argument
                    ? c.ToString()
                    : c switch
                    {
                        'a' => "áa",
                        'e' => "ée",
                        'i' => "íi",
                        'o' => "óo",
                        'u' => "úu",
                        'A' => "ÁA",
                        'E' => "ÉE",
                        'I' => "ÍI",
                        'O' => "ÓO",
                        'U' => "ÚU",
                        _ => c.ToString(),
                    }
            );
            if (c == '}')
            {
                argument = false;
            }
        }
        return result.Append(" ]").ToString();
    }
}
