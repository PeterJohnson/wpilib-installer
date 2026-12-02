using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    [SupportedOSPlatform("windows")]
    static void RestoreWindowsStructure(
        string path,
        JsonObject saved,
        bool create,
        CancellationToken token
    )
    {
        bool link = Files.Text(saved["kind"]) == "link";
        var metadata = saved["metadata"]!.AsObject();
        uint attributes = metadata["attributes"]!.GetValue<uint>();
        bool directory = (attributes & 0x10) != 0;
        Archive.Require(
            link == ((attributes & 0x400) != 0) && (link || directory),
            "Invalid structure attributes"
        );
        byte[] security = Convert.FromBase64String(Files.Text(metadata["security"]));
        var descriptor = new RawSecurityDescriptor(security, 0);
        byte[]? reparse = link ? Convert.FromBase64String(Files.Text(metadata["reparse"])) : null;
        if (reparse is not null)
            Archive.Require(
                reparse.Length is >= 8 and <= 16384
                    && U32(reparse, 0) is 0xa000000c or 0xa0000003
                    && 8 + (U32(reparse, 4) & 0xffff) == reparse.Length,
                "Invalid recovery reparse data"
            );
        var streams = metadata["streams"]!
            .AsObject()
            .ToDictionary(
                pair => pair.Key,
                pair => Convert.FromBase64String(Files.Text(pair.Value)),
                StringComparer.Ordinal
            );
        Archive.Require(
            streams.Count <= 1024
                && streams.All(pair =>
                    pair.Key.StartsWith(':')
                    && pair.Key.EndsWith(":$DATA", StringComparison.Ordinal)
                    && pair.Key.Length > 7
                    && pair.Key[1..^6].IndexOfAny([':', '/', '\\', '\0']) < 0
                    && pair.Value.Length <= AttributeValueLimit
                )
                && streams.Sum(pair => (long)pair.Value.Length) <= AttributeTotalLimit,
            "Invalid recovery structure streams"
        );
        if (create)
        {
            if (directory)
                Directory.CreateDirectory(path);
            else
                using (DurableFile.NewFile(path)) { }
        }
        if (create && reparse is not null)
        {
            using var creation = OpenRestoreStructure(path, 0x40000000);
            if (
                !WriteReparse(
                    creation,
                    0x900a4,
                    reparse,
                    (uint)reparse.Length,
                    IntPtr.Zero,
                    0,
                    out _,
                    IntPtr.Zero
                )
            )
                throw NativeFailure("restore recovery reparse point");
        }
        // WRITE_DAC | WRITE_OWNER | READ_CONTROL | READ/WRITE_ATTRIBUTES.
        using var handle = OpenRestoreStructure(path, 0xe0180);
        var current = WindowsStructure(path, link, token)["metadata"]!.AsObject();
        if (link)
            Archive.Require(
                Files.Text(current["reparse"]) == Files.Text(metadata["reparse"]),
                "Recovery reparse point must be restored before its metadata"
            );
        var identity = WindowsInformation(handle, 18, 24);
        // Temporarily clear read-only on this object, never on its target.
        SetStructureBasic(handle, 0, 0, current["attributes"]!.GetValue<uint>() & ~1u);
        foreach (var (name, _) in current["streams"]!.AsObject())
        {
            token.ThrowIfCancellationRequested();
            if (streams.ContainsKey(name))
                continue;
            using var stream = OpenRestoreStructure(path + name, 0x10000); // DELETE
            RequireStreamIdentity(stream, identity);
            if (!SetHandleInformation(stream, 4, [1], 1)) // FileDispositionInfo
                throw NativeFailure("remove changed recovery stream");
        }
        foreach (var (name, value) in streams)
        {
            token.ThrowIfCancellationRequested();
            using var stream = OpenRestoreStructure(path + name, 0x40000000, 4); // OPEN_ALWAYS, no truncation yet
            RequireStreamIdentity(stream, identity);
            RandomAccess.SetLength(stream, value.Length);
            RandomAccess.Write(stream, value, 0);
            RandomAccess.FlushToDisk(stream);
        }
        SetStructureBasic(
            handle,
            metadata["creation_time"]!.GetValue<long>(),
            metadata["modification_time"]!.GetValue<long>(),
            attributes
        );
        byte[] currentSecurity = Convert.FromBase64String(Files.Text(current["security"]));
        if (security.AsSpan().SequenceEqual(currentSecurity))
            return;
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0)
        {
            using var securityHandle = OpenRestoreStructure(path, 0x02000000); // MAXIMUM_ALLOWED suppresses child propagation.
            WindowsSecurity.ApplyAutomatic(securityHandle, 1, security, currentSecurity);
        }
        else
        {
            uint protection =
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0
                    ? 0x80000000u
                    : 0x20000000u;
            if (!SetHandleSecurity(handle, 7 | protection, security))
                throw NativeFailure("restore structure security");
        }
    }

    static SafeFileHandle OpenRestoreStructure(string path, uint access, uint disposition = 3)
    {
        var handle = OpenStructureHandle(
            ExtendedPath(path),
            access,
            7,
            IntPtr.Zero,
            disposition,
            0x02000000 | 0x00200000,
            IntPtr.Zero
        );
        if (handle.IsInvalid)
        {
            var failure = NativeFailure("open recovery structure for restoration");
            handle.Dispose();
            throw failure;
        }
        return handle;
    }

    static void RequireStreamIdentity(SafeFileHandle stream, byte[] identity) =>
        Archive.Require(
            identity.AsSpan().SequenceEqual(WindowsInformation(stream, 18, 24)),
            "Recovery stream lookup followed or replaced a link"
        );

    static void SetStructureBasic(
        SafeFileHandle handle,
        long created,
        long modified,
        uint attributes
    )
    {
        var basic = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(basic, created);
        BinaryPrimitives.WriteInt64LittleEndian(basic.AsSpan(16), modified);
        BinaryPrimitives.WriteUInt32LittleEndian(
            basic.AsSpan(32),
            attributes == 0 ? 0x80u : attributes
        );
        if (!SetHandleInformation(handle, 0, basic, (uint)basic.Length))
            throw NativeFailure("restore structure attributes and timestamps");
    }

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetHandleInformation(
        SafeFileHandle handle,
        int kind,
        byte[] information,
        uint length
    );

    [DllImport("advapi32.dll", EntryPoint = "SetKernelObjectSecurity", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetHandleSecurity(
        SafeFileHandle handle,
        uint information,
        byte[] descriptor
    );

    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WriteReparse(
        SafeFileHandle handle,
        uint code,
        byte[] input,
        uint inputSize,
        IntPtr output,
        uint outputSize,
        out uint used,
        IntPtr overlapped
    );
}
