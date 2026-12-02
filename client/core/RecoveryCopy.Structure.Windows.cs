using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);

    [SupportedOSPlatform("windows")]
    static JsonObject WindowsStructure(string path, bool link, CancellationToken token)
    {
        // READ_CONTROL | FILE_READ_ATTRIBUTES. Metadata comes from a handle opened
        // with both BACKUP_SEMANTICS and OPEN_REPARSE_POINT, never from its target.
        using var handle = OpenStructure(path, 0x20080);
        var basic = WindowsInformation(handle, 0, 40); // FILE_BASIC_INFO
        uint attributes = U32(basic, 32);
        Archive.Require(
            link ? (attributes & 0x400) != 0 : (attributes & (0x400 | 0x10)) == 0x10,
            "Backup source has an unexpected filesystem type"
        );
        var security = new byte[1024 * 1024];
        if (!GetHandleSecurity(handle, 7, security, (uint)security.Length, out uint length))
            throw NativeFailure("read directory or link security");
        Archive.Require(length > 0 && length <= security.Length, "Invalid security record");
        var metadata = new JsonObject
        {
            ["attributes"] = attributes,
            ["creation_time"] = I64(basic, 0),
            ["modification_time"] = I64(basic, 16),
            ["security"] = Convert.ToBase64String(
                WindowsSecurity.Canonical(security.AsSpan(0, (int)length).ToArray())
            ),
            ["streams"] = WindowsStructureStreams(path, handle, token),
        };
        if (link)
        {
            var reparse = new byte[16384]; // MAXIMUM_REPARSE_DATA_BUFFER_SIZE
            if (
                !ReadReparse(
                    handle,
                    0x900a8,
                    IntPtr.Zero,
                    0,
                    reparse,
                    (uint)reparse.Length,
                    out uint used,
                    IntPtr.Zero
                )
            )
                throw NativeFailure("read recovery reparse point");
            Archive.Require(
                used >= 8
                    && used <= reparse.Length
                    && (U32(reparse, 0) == 0xa000000c || U32(reparse, 0) == 0xa0000003)
                    && 8 + (U32(reparse, 4) & 0xffff) == used,
                "Only symbolic links and junctions are supported recovery reparse points"
            );
            // Retain native flags and tag; a printable target alone loses relative
            // symlink semantics and cannot distinguish a junction from a symlink.
            metadata["reparse"] = Convert.ToBase64String(reparse, 0, (int)used);
        }
        return new JsonObject
        {
            ["kind"] = link ? "link" : "directory",
            ["platform"] = "windows",
            ["metadata"] = metadata,
        };
    }

    static SafeFileHandle OpenStructure(string path, uint access)
    {
        var handle = OpenStructureHandle(
            ExtendedPath(path),
            access,
            1,
            IntPtr.Zero,
            3,
            0x02000000 | 0x00200000,
            IntPtr.Zero
        );
        if (handle.IsInvalid)
        {
            var failure = NativeFailure("open recovery metadata without following links");
            handle.Dispose();
            throw failure;
        }
        return handle;
    }

    static byte[] WindowsInformation(SafeFileHandle handle, int kind, int size)
    {
        var bytes = new byte[size];
        if (!GetHandleInformation(handle, kind, bytes, (uint)bytes.Length))
            throw NativeFailure("read recovery object information");
        return bytes;
    }

    static JsonObject WindowsStructureStreams(
        string path,
        SafeFileHandle handle,
        CancellationToken token
    )
    {
        var streams = new JsonObject();
        var entries = new byte[1024 * 1024];
        if (!GetHandleInformation(handle, 7, entries, (uint)entries.Length)) // FileStreamInfo
        {
            if (Marshal.GetLastPInvokeError() == 38) // No streams on an ordinary directory.
                return streams;
            throw NativeFailure("enumerate recovery directory or link streams");
        }
        var identity = WindowsInformation(handle, 18, 24); // volume + 128-bit file ID
        long total = 0;
        int offset = 0;
        int count = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Archive.Require(
                ++count <= 1024 && offset <= entries.Length - 24,
                "Recovery stream list exceeded its bound"
            );
            uint next = U32(entries, offset);
            uint nameLength = U32(entries, offset + 4);
            long size = I64(entries, offset + 8);
            Archive.Require(
                nameLength > 0 && nameLength % 2 == 0 && nameLength <= entries.Length - offset - 24,
                "Invalid recovery stream name length"
            );
            string name = StrictUtf16.GetString(entries, offset + 24, (int)nameLength);
            if (name != "::$DATA")
            {
                Archive.Require(
                    name.StartsWith(':')
                        && name.EndsWith(":$DATA", StringComparison.Ordinal)
                        && name.Length > 7
                        && name[1..^6].IndexOfAny([':', '/', '\\', '\0']) < 0
                        && !streams.ContainsKey(name),
                    "Unsupported recovery stream name"
                );
                total = checked(total + size);
                Archive.Require(
                    size >= 0 && size <= AttributeValueLimit && total <= AttributeTotalLimit,
                    "Directory or link streams exceeded recovery metadata limits"
                );
                using var stream = OpenStructure(path + name, 0x80000000); // GENERIC_READ
                // Reject a filesystem that opens the target's stream, before
                // reading its bytes. Stream handles must have our object's ID.
                Archive.Require(
                    identity.AsSpan().SequenceEqual(WindowsInformation(stream, 18, 24)),
                    "Recovery stream lookup followed or replaced a link"
                );
                Archive.Require(
                    RandomAccess.GetLength(stream) == size,
                    "Recovery stream size changed"
                );
                var bytes = new byte[(int)size];
                int read = 0;
                while (read < bytes.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int n = RandomAccess.Read(
                        stream,
                        bytes.AsSpan(read, Math.Min(65536, bytes.Length - read)),
                        read
                    );
                    Archive.Require(n > 0, "Recovery stream was truncated");
                    read += n;
                }
                Archive.Require(
                    RandomAccess.GetLength(stream) == size,
                    "Recovery stream size changed"
                );
                streams[name] = Convert.ToBase64String(bytes);
            }
            if (next == 0)
                break;
            Archive.Require(
                next >= 24 + nameLength && next % 8 == 0 && next <= entries.Length - offset - 24,
                "Invalid recovery stream offset"
            );
            offset += (int)next;
        }
        return streams;
    }

    [DllImport(
        "kernel32.dll",
        EntryPoint = "CreateFileW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    static extern SafeFileHandle OpenStructureHandle(
        string path,
        uint access,
        uint share,
        IntPtr security,
        uint disposition,
        uint flags,
        IntPtr template
    );

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetHandleInformation(
        SafeFileHandle handle,
        int kind,
        [Out] byte[] buffer,
        uint size
    );

    [DllImport("advapi32.dll", EntryPoint = "GetKernelObjectSecurity", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetHandleSecurity(
        SafeFileHandle handle,
        uint information,
        [Out] byte[] descriptor,
        uint length,
        out uint needed
    );

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ReadReparse(
        SafeFileHandle handle,
        uint code,
        IntPtr input,
        uint inputSize,
        [Out] byte[] output,
        uint outputSize,
        out uint used,
        IntPtr overlapped
    );
}
