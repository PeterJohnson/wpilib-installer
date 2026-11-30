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
            Archive.Require(
                JsonNode.DeepEquals(before, Record(destination, copied, token)),
                "Backup copy did not preserve the file and its metadata: " + source
            );
            Archive.Require(
                JsonNode.DeepEquals(before, Record(source, input, token)),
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
