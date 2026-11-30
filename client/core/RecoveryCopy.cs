using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Copies actual installed bytes, not a publisher's pristine payload. Destinations
// must be new files in the caller's private staging directory. This primitive does
// not authorize restoring an installation or accepting a damaged journal.
internal static partial class RecoveryCopy
{
    public static JsonObject Create(
        string source,
        string destination,
        CancellationToken token = default,
        Action<long>? progress = null
    )
    {
        token.ThrowIfCancellationRequested();
        RecoveryFiles.Directory(Path.GetDirectoryName(destination)!);
        RequireRegular(source);
        bool created = false;
        bool complete = false;
        try
        {
            // On Windows, deny source writers/renames and destination replacement.
            // Native CopyFileEx may open another write handle to our new destination.
            using var input = new FileStream(
                source,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read
            );
            var before = Record(source, input, token);
            using (var output = NewFile(destination))
            {
                created = true;
                progress?.Invoke(0);
                token.ThrowIfCancellationRequested();
                if (OperatingSystem.IsWindows())
                {
                    CopyWindows(source, destination, token, progress);
                    // CopyFileEx overwrites our pre-created file; explicitly
                    // retain its timestamps through the still-open write handle.
                    File.SetCreationTimeUtc(
                        output.SafeFileHandle,
                        File.GetCreationTimeUtc(input.SafeFileHandle)
                    );
                    File.SetLastWriteTimeUtc(
                        output.SafeFileHandle,
                        File.GetLastWriteTimeUtc(input.SafeFileHandle)
                    );
                    // CopyFileEx marks the destination for archiving. Restore the
                    // source's complete attributes, including a cleared archive bit.
                    File.SetAttributes(destination, File.GetAttributes(source));
                }
                else if (OperatingSystem.IsMacOS())
                {
                    CopyMac(input, output, token, progress);
                }
                else
                {
                    CopyLinux(input, output, token, progress);
                }
                token.ThrowIfCancellationRequested();
                // The write handle predates copied read-only modes/ACLs.
                DurableFile.Flush(output);
            }
            using var copied = new FileStream(
                destination,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read
            );
            Compare(
                before,
                Record(destination, copied, token),
                "Backup copy did not preserve the file and its metadata: " + source
            );
            // A Unix pathname can be replaced while the original descriptor is
            // open. Reopen it so an unchanged old inode cannot hide that change.
            RequireRegular(source);
            using var current = new FileStream(
                source,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read
            );
            Compare(
                before,
                Record(source, current, token),
                "Installed file changed while preparing its backup: " + source
            );
            token.ThrowIfCancellationRequested();
            complete = true;
            return before;
        }
        finally
        {
            if (created && !complete)
            {
                // Only this invocation's new staging file is eligible for cleanup.
                // If metadata prevents deletion, leave it inert; never bless it as a backup.
                try
                {
                    File.SetAttributes(destination, FileAttributes.Normal);
                    File.Delete(destination);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public static JsonObject Inspect(string path, CancellationToken token = default)
    {
        RequireRegular(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Record(path, input, token);
    }

    public static void Verify(string path, JsonObject record, CancellationToken token = default) =>
        Compare(record, Inspect(path, token), "Recovery backup file changed: " + path);

    public static long StorageBytes(string path, CancellationToken token = default)
    {
        RequireRegular(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var metadata = OperatingSystem.IsWindows()
            ? WindowsMetadata(path, token)
            : UnixMetadata(path, input, token);
        // Include actual user modifications, alternate streams and attributes.
        // Publisher sizes cannot bound what is currently installed. The metadata
        // record and allocation rounding need space as well as the data stream.
        long total = checked(input.Length + 8192 + Archive.Canonical(metadata).Length);
        var values = metadata[OperatingSystem.IsWindows() ? "streams" : "xattrs"]!.AsObject();
        foreach (var (_, value) in values)
            total = checked(
                total
                + (
                    OperatingSystem.IsWindows()
                        ? value!["size"]!.GetValue<long>()
                        : value!["size"]!.GetValue<int>()
                )
                + 4096
            );
        token.ThrowIfCancellationRequested();
        return total;
    }

    static void Compare(JsonObject expected, JsonObject actual, string message)
    {
        if (JsonNode.DeepEquals(expected, actual))
            return;
        // Name only fields supplied by our schema. Do not log file content,
        // attribute values, stream names or security descriptors in diagnostics.
        var fields = expected
            .Where(pair => !JsonNode.DeepEquals(pair.Value, actual[pair.Key]))
            .Select(pair => pair.Key)
            .ToList();
        if (fields.Remove("metadata"))
        {
            fields.AddRange(
                expected["metadata"]!
                    .AsObject()
                    .Where(pair => !JsonNode.DeepEquals(pair.Value, actual["metadata"]![pair.Key]))
                    .Select(pair => "metadata." + pair.Key)
            );
        }
        throw new IOException(message + " (" + string.Join(", ", fields) + ")");
    }

    static FileStream NewFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = (UnixFileMode)384;
        }
        return new FileStream(path, options);
    }

    static void RequireRegular(string path)
    {
        var attributes = File.GetAttributes(path);
        Archive.Require(
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0,
            "Backup source must be a regular file: " + path
        );
        if (!OperatingSystem.IsWindows())
        {
            _ = UnixInfo(path); // Reject FIFOs/devices before opening a blocking data stream.
        }
    }

    static JsonObject Record(string path, FileStream stream, CancellationToken token) =>
        new()
        {
            ["size"] = stream.Length,
            ["sha256"] = Hash(stream, token),
            ["metadata"] = OperatingSystem.IsWindows()
                ? WindowsMetadata(path, token)
                : UnixMetadata(path, stream, token),
        };

    static string Hash(FileStream stream, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes = new byte[65536];
        long length = stream.Length;
        long offset = 0;
        while (offset < length)
        {
            token.ThrowIfCancellationRequested();
            int count = RandomAccess.Read(
                stream.SafeFileHandle,
                bytes.AsSpan(0, (int)Math.Min(bytes.Length, length - offset)),
                offset
            );
            Archive.Require(count > 0, "Backup source was truncated while reading");
            hash.AppendData(bytes, 0, count);
            offset += count;
        }
        token.ThrowIfCancellationRequested();
        Archive.Require(stream.Length == length, "Backup source length changed while reading");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    static IOException NativeFailure(string operation) =>
        new(
            "Could not " + operation,
            new Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError())
        );
}
