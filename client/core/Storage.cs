using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public static class Storage
{
    public const int Limit = 8 * 1024 * 1024;

    public static byte[] Read(string path) => ReadBounded(path, Limit, "metadata");

    internal static byte[] ReadBounded(string path, int limit, string kind)
    {
        var error = $"{kind} exceeds {limit / (1024 * 1024)} MiB";
        using var stream = File.OpenRead(path);
        if (stream.Length > limit)
        {
            throw new IOException(error);
        }
        using var result = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int count;
        // Bound the actual read as well as the initial file length: a file that
        // grows while being read must not cause an unbounded allocation.
        while (
            (
                count = stream.Read(
                    buffer,
                    0,
                    Math.Min(buffer.Length, limit - (int)result.Length + 1)
                )
            ) > 0
        )
        {
            if (result.Length + count > limit)
            {
                throw new IOException(error);
            }
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }

    public static JsonObject Object(byte[] bytes) =>
        JsonNode.Parse(bytes) as JsonObject ?? throw new IOException("expected JSON object");

    public static JsonObject Object(string path) => Object(Read(path));

    public static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (
                var stream = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Under(string directory, string relative)
    {
        if (relative.Contains('\\') || relative.Split('/').Any(p => p is "" or "." or ".."))
        {
            throw new IOException("unsafe relative path");
        }
        var root = Path.GetFullPath(directory);
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new IOException("path escaped root");
        }
        return path;
    }
}
