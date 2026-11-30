using System.Buffers.Binary;
using System.Text;

namespace Wpilib.Installer;

// Narrow reader for the pinned Qt IFW maintenance configuration. QSettings stores
// Variables as @Variant(QVariantHash), using the Qt 4.0 data-stream format even in
// Qt 6. Do not interpret it as ordinary INI ProductUUID/AllUsers assignments.
internal static class QtSavedVariables
{
    const int Limit = 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly UnicodeEncoding BigEndianUtf16 = new(true, false, true);

    public static Dictionary<string, string?> Read(string path)
    {
        Files.RejectLink(path);
        return Parse(Storage.ReadBounded(path, Limit, "Qt maintenance settings"));
    }

    internal static Dictionary<string, string?> Parse(byte[] bytes)
    {
        Archive.Require(bytes.Length <= Limit, "Qt maintenance settings exceeded their limit");
        string text = Utf8.GetString(bytes).TrimStart('\ufeff');
        bool general = false;
        string? variables = null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0)
                continue;
            if (line == "[General]" && !general)
            {
                general = true;
                continue;
            }
            int equals = line.IndexOf('=');
            Archive.Require(general && equals > 0, "Unsupported Qt maintenance INI structure");
            string key = line[..equals];
            // Accept the writer's canonical keys only: aliases, extra sections or
            // duplicate keys could make Qt resolve a different Variables value.
            Archive.Require(
                key is "Variables" or "DefaultRepositories" or "FilesForDelayedDeletion"
                    && keys.Add(key),
                "Unsupported or duplicate Qt maintenance setting"
            );
            if (key == "Variables")
                variables = line[(equals + 1)..];
        }
        Archive.Require(variables is not null, "Qt maintenance variables are missing");
        byte[] data = Unescape(variables!);
        var prefix = "@Variant("u8;
        Archive.Require(
            data.AsSpan().StartsWith(prefix) && data[^1] == ')',
            "Unsupported Qt variable encoding"
        );
        ReadOnlySpan<byte> stream = data.AsSpan(prefix.Length, data.Length - prefix.Length - 1);
        Archive.Require(Number(ref stream) == 28, "Expected Qt QVariantHash maintenance variables");
        uint count = Number(ref stream);
        Archive.Require(count <= 4096, "Too many Qt maintenance variables");
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (uint i = 0; i < count; i++)
        {
            string? key = String(ref stream);
            Archive.Require(
                key is not null && key.Length is > 0 and <= 1024,
                "Invalid Qt variable name"
            );
            // IFW converts its saved values to QString. Reject unfamiliar variants
            // rather than trying to skip an unbounded/unknown native object graph.
            Archive.Require(Number(ref stream) == 10, "Unsupported Qt maintenance variable type");
            Archive.Require(
                result.TryAdd(key!, String(ref stream)),
                "Duplicate Qt maintenance variable"
            );
        }
        Archive.Require(stream.IsEmpty, "Trailing Qt maintenance variable data");
        return result;
    }

    static uint Number(ref ReadOnlySpan<byte> stream)
    {
        Archive.Require(stream.Length >= 4, "Truncated Qt maintenance variables");
        uint value = BinaryPrimitives.ReadUInt32BigEndian(stream);
        stream = stream[4..];
        return value;
    }

    static string? String(ref ReadOnlySpan<byte> stream)
    {
        uint length = Number(ref stream);
        if (length == uint.MaxValue)
            return null; // Null QString differs from an empty QString.
        Archive.Require(
            length <= 65536 && length % 2 == 0 && length <= stream.Length,
            "Invalid Qt maintenance string length"
        );
        string value = BigEndianUtf16.GetString(stream[..(int)length]);
        stream = stream[(int)length..];
        return value;
    }

    static byte[] Unescape(string value)
    {
        bool quoted = value.StartsWith('"');
        if (quoted)
        {
            Archive.Require(
                value.Length >= 2 && value.EndsWith('"'),
                "Unterminated Qt settings quote"
            );
            value = value[1..^1];
        }
        var result = new List<byte>(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c != '\\')
            {
                Archive.Require(
                    c is >= ' ' and <= '~' && c != '"' && (quoted || c is not (',' or ';' or '=')),
                    "Unsupported Qt settings character"
                );
                result.Add((byte)c);
                continue;
            }
            Archive.Require(++i < value.Length, "Truncated Qt settings escape");
            c = value[i];
            if (c == 'x')
            {
                int start = i + 1,
                    number = 0;
                while (i + 1 < value.Length && char.IsAsciiHexDigit(value[i + 1]))
                {
                    char digit = value[++i];
                    number =
                        number * 16
                        + (digit <= '9' ? digit - '0' : char.ToLowerInvariant(digit) - 'a' + 10);
                    Archive.Require(i - start < 2, "Oversized Qt hexadecimal escape");
                }
                Archive.Require(i >= start && number <= 255, "Invalid Qt hexadecimal escape");
                result.Add((byte)number);
            }
            else if (c is >= '0' and <= '7')
            {
                int number = c - '0',
                    digits = 1;
                while (digits < 3 && i + 1 < value.Length && value[i + 1] is >= '0' and <= '7')
                {
                    number = number * 8 + value[++i] - '0';
                    digits++;
                }
                Archive.Require(number <= 255, "Oversized Qt octal escape");
                result.Add((byte)number);
            }
            else
                result.Add(
                    c switch
                    {
                        'a' => 7,
                        'b' => 8,
                        'f' => 12,
                        'n' => 10,
                        'r' => 13,
                        't' => 9,
                        'v' => 11,
                        '"' => (byte)'"',
                        '\\' => (byte)'\\',
                        _ => throw new IOException("Unsupported Qt settings escape"),
                    }
                );
        }
        return result.ToArray();
    }
}
