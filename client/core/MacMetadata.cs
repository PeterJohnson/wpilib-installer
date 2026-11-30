using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Publisher-declared signature metadata is part of the installed payload. Read
// only those names: quarantine, provenance and other OS-added attributes are not
// package bytes, and must not make otherwise valid maintenance fail.
internal static class MacMetadata
{
    const int MaximumValueBytes = 1024 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void ValidateAttributes(JsonNode? value)
    {
        Archive.Require(value is JsonObject, "Invalid macOS payload attributes");
        foreach (var (name, item) in value!.AsObject())
        {
            int nameBytes;
            try
            {
                nameBytes = StrictUtf8.GetByteCount(name);
            }
            catch (EncoderFallbackException error)
            {
                throw new IOException("Invalid macOS attribute name", error);
            }
            Archive.Require(
                nameBytes <= 127
                    && !name.Any(c => char.IsControl(c))
                    && (
                        name.StartsWith("com.apple.cs.", StringComparison.Ordinal)
                        || name is "com.apple.FinderInfo" or "com.apple.ResourceFork"
                    ),
                "Unsupported macOS payload attribute name"
            );
            Archive.Require(
                item is JsonObject record
                    && record.Count == 2
                    && record["size"] is JsonValue sizeValue
                    && sizeValue.TryGetValue<long>(out var size)
                    && size is >= 0 and <= MaximumValueBytes
                    && record["sha256"] is JsonValue hashValue
                    && hashValue.TryGetValue<string>(out var hash)
                    && hash.Length == 64
                    && hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'),
                "Invalid macOS payload attribute record"
            );
        }
    }

    public static void ValidateRecord(JsonNode record)
    {
        if (!record.AsObject().TryGetPropertyValue("xattrs", out var attributes))
        {
            return;
        }
        ValidateAttributes(attributes);
        Archive.Require(
            Files.Text(record["type"]) == "file",
            "Only regular package files may declare macOS attributes"
        );
        Archive.Require(
            attributes!.AsObject().Count == 0 || OperatingSystem.IsMacOS(),
            "macOS package attributes require a macOS installation"
        );
    }

    public static long StorageBytes(JsonNode record)
    {
        ValidateRecord(record);
        if (record["xattrs"] is not JsonObject attributes)
        {
            return 0;
        }
        long total = 0;
        foreach (var (_, value) in attributes)
        {
            // The resource fork may be much larger than the data fork. Reserve
            // its bytes and allocation overhead for extraction and old-file backup.
            total = checked(total + value!["size"]!.GetValue<long>() + 4096);
        }
        return total;
    }

    public static void Verify(string path, JsonNode record)
    {
        ValidateRecord(record);
        if (record["xattrs"] is not JsonObject attributes || attributes.Count == 0)
        {
            return;
        }
        Files.RejectLink(path);
        foreach (var (name, expected) in attributes)
        {
            var size = checked((int)expected!["size"]!.GetValue<long>());
            // A non-null, one-byte buffer also distinguishes an empty value from
            // getxattr's null-buffer size query. Larger/shorter values fail closed.
            var bytes = new byte[Math.Max(1, size)];
            var actual = GetXattr(path, name, bytes, (nuint)bytes.Length, 0, 1); // XATTR_NOFOLLOW
            Archive.Require(
                actual == size
                    && Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, size)))
                        == Files.Text(expected["sha256"]),
                "Installed macOS metadata is missing or differs from the approved package: "
                    + path
                    + " ("
                    + name
                    + ")"
            );
        }
    }

    // Darwin has two additional arguments compared with Linux's getxattr ABI.
    // Use the system library directly; no Python, shell helper or new runtime ships.
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getxattr", SetLastError = true)]
    static extern nint GetXattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[] value,
        nuint size,
        uint position,
        int options
    );
}
