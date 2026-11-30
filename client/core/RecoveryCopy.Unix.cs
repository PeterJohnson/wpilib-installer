using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    // Limits are deliberate rejection boundaries, not permission to omit metadata.
    const int AttributeListLimit = 65536;
    const int AttributeValueLimit = 16 * 1024 * 1024;
    const int AttributeTotalLimit = 64 * 1024 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    sealed record UnixFileInfo(
        uint Owner,
        uint Group,
        uint Mode,
        uint Flags,
        long Seconds,
        long Nanoseconds
    );

    static UnixFileInfo UnixInfo(string path, string kind = "file")
    {
        if (OperatingSystem.IsMacOS())
        {
            // getattrlist has the same packed attribute layout on Intel and ARM.
            // Avoid Darwin's architecture-dependent stat/inode64 ABI.
            var request = new AttributeList { Count = 5, Common = 0x00078408 };
            var bytes = new byte[40]; // length, type, mtime, owner, group, mode, flags
            CheckNative(
                GetAttributes(path, ref request, bytes, (nuint)bytes.Length, 1),
                "read file attributes"
            );
            Archive.Require(
                U32(bytes, 0) == 40
                    && U32(bytes, 4)
                        == (
                            kind == "file" ? 1u
                            : kind == "directory" ? 2u
                            : 5u
                        ),
                "Backup source has an unexpected filesystem type"
            );
            return new(
                U32(bytes, 24),
                U32(bytes, 28),
                U32(bytes, 32),
                U32(bytes, 36),
                I64(bytes, 8),
                I64(bytes, 16)
            );
        }
        Archive.Require(OperatingSystem.IsLinux(), "Unsupported backup platform");
        var stat = new byte[256];
        const uint fields = 1 | 2 | 8 | 16 | 64; // type, mode, uid, gid, mtime
        CheckNative(Statx(-100, path, 0x100, fields, stat), "read file attributes");
        uint mode = BinaryPrimitives.ReadUInt16LittleEndian(stat.AsSpan(28));
        Archive.Require(
            (U32(stat, 0) & fields) == fields
                && (mode & 0xf000)
                    == (
                        kind == "file" ? 0x8000u
                        : kind == "directory" ? 0x4000u
                        : 0xa000u
                    ),
            "Backup source has an unexpected filesystem type"
        );
        // Linux immutable/append-only flags need separate ioctl restore support.
        // Reject rather than silently converting such a file to an ordinary one.
        Archive.Require(
            (BinaryPrimitives.ReadUInt64LittleEndian(stat.AsSpan(8)) & 0x30) == 0,
            "Immutable or append-only files cannot yet be backed up"
        );
        return new(U32(stat, 20), U32(stat, 24), mode, 0, I64(stat, 112), U32(stat, 120));
    }

    static uint U32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));

    static long I64(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset));

    static int Descriptor(FileStream stream) =>
        stream.SafeFileHandle.DangerousGetHandle().ToInt32();

    static JsonObject UnixMetadata(string path, FileStream stream, CancellationToken token)
    {
        var info = UnixInfo(path);
        var attributes = new JsonObject();
        foreach (var (name, bytes) in ReadAttributes(Descriptor(stream), token))
        {
            attributes[name] = new JsonObject
            {
                ["size"] = bytes.Length,
                ["sha256"] = Storage.Hash(bytes),
            };
        }
        return new JsonObject
        {
            ["uid"] = info.Owner,
            ["gid"] = info.Group,
            ["mode"] = info.Mode,
            ["flags"] = info.Flags,
            ["mtime_seconds"] = info.Seconds,
            ["mtime_nanoseconds"] = info.Nanoseconds,
            ["xattrs"] = attributes,
            ["acl"] = OperatingSystem.IsMacOS() ? MacAcl(Descriptor(stream)) : null,
        };
    }

    static SortedDictionary<string, byte[]> ReadAttributes(
        int descriptor,
        CancellationToken token
    ) =>
        ReadAttributes(
            names =>
                OperatingSystem.IsMacOS()
                    ? MacListAttributes(descriptor, names, (nuint)names.Length, 0)
                    : LinuxListAttributes(descriptor, names, (nuint)names.Length),
            (name, value, size) => GetAttribute(descriptor, name, value, size),
            token
        );

    static SortedDictionary<string, byte[]> ReadAttributes(
        Func<byte[], long> list,
        Func<string, byte[]?, nuint, long> get,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var names = new byte[AttributeListLimit];
        long size = list(names);
        if (size < 0)
            throw NativeFailure("list extended attributes");
        Archive.Require(size <= names.Length, "Extended attribute list exceeded its bound");
        var result = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        int start = 0;
        long total = 0;
        for (int end = 0; end < size; end++)
        {
            if (names[end] != 0)
                continue;
            token.ThrowIfCancellationRequested();
            Archive.Require(end > start, "Invalid extended attribute name");
            string name = StrictUtf8.GetString(names, start, end - start);
            start = end + 1;
            long length = get(name, null, 0);
            if (length < 0)
                throw NativeFailure("measure extended attribute");
            total += length;
            Archive.Require(
                length <= AttributeValueLimit && total <= AttributeTotalLimit,
                "Extended attributes exceeded backup limits"
            );
            var value = new byte[Math.Max(1, length)];
            long actual = get(name, value, (nuint)value.Length);
            if (actual < 0)
                throw NativeFailure("read extended attribute");
            Archive.Require(
                actual == length && !result.ContainsKey(name),
                "Extended attributes changed while reading"
            );
            result.Add(name, value.AsSpan(0, (int)length).ToArray());
        }
        Archive.Require(start == size, "Unterminated extended attribute name");
        return result;
    }

    static long GetAttribute(int descriptor, string name, byte[]? value, nuint size) =>
        OperatingSystem.IsMacOS()
            ? MacGetAttribute(descriptor, name, value, size, 0, 0)
            : LinuxGetAttribute(descriptor, name, value, size);

    static void CopyLinux(
        FileStream input,
        FileStream output,
        CancellationToken token,
        Action<long>? progress
    )
    {
        var info = UnixInfo(input.Name);
        var attributes = ReadAttributes(Descriptor(input), token);
        var buffer = new byte[65536];
        long length = input.Length;
        long copied = 0;
        while (copied < length)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length - copied));
            Archive.Require(count > 0, "Backup source was truncated while copying");
            output.Write(buffer, 0, count);
            copied += count;
            progress?.Invoke(copied);
        }
        // Flush managed buffers before setting timestamps. Ownership changes can
        // clear capabilities and set-ID bits, so apply them before xattrs/mode.
        output.Flush();
        int target = Descriptor(output);
        var targetInfo = UnixInfo(output.Name);
        if (info.Owner != targetInfo.Owner || info.Group != targetInfo.Group)
            CheckNative(ChangeOwner(target, info.Owner, info.Group), "preserve file ownership");
        foreach (var name in ReadAttributes(target, token).Keys)
        {
            if (!attributes.ContainsKey(name))
                CheckNative(RemoveAttribute(target, name), "remove inherited extended attribute");
        }
        foreach (var (name, value) in attributes)
        {
            token.ThrowIfCancellationRequested();
            CheckNative(
                SetAttribute(target, name, value, (nuint)value.Length, 0),
                "preserve extended attribute"
            );
        }
        CheckNative(ChangeMode(target, info.Mode & 0xfff), "preserve file permissions");
        // Access time changes when we read the source and is not snapshot identity.
        // UTIME_OMIT leaves the destination access time alone; retain exact mtime.
        var times = new long[] { 0, 1073741822, info.Seconds, info.Nanoseconds };
        CheckNative(SetTimes(target, times), "preserve modification time");
    }

    static void CheckNative(int result, string operation)
    {
        if (result < 0)
            throw NativeFailure(operation);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AttributeList
    {
        public ushort Count;
        public ushort Reserved;
        public uint Common,
            Volume,
            Directory,
            File,
            Fork;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    static extern int Statx(
        int directory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags,
        uint mask,
        [Out] byte[] stat
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getattrlist", SetLastError = true)]
    static extern int GetAttributes(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref AttributeList attributes,
        [Out] byte[] buffer,
        nuint size,
        uint options
    );

    [DllImport("libc", EntryPoint = "flistxattr", SetLastError = true)]
    static extern nint LinuxListAttributes(int descriptor, [Out] byte[] names, nuint size);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "flistxattr", SetLastError = true)]
    static extern nint MacListAttributes(
        int descriptor,
        [Out] byte[] names,
        nuint size,
        int options
    );

    [DllImport("libc", EntryPoint = "fgetxattr", SetLastError = true)]
    static extern nint LinuxGetAttribute(
        int descriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[]? value,
        nuint size
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "fgetxattr", SetLastError = true)]
    static extern nint MacGetAttribute(
        int descriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[]? value,
        nuint size,
        uint position,
        int options
    );

    [DllImport("libc", EntryPoint = "fsetxattr", SetLastError = true)]
    static extern int SetAttribute(
        int descriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        int flags
    );

    [DllImport("libc", EntryPoint = "fremovexattr", SetLastError = true)]
    static extern int RemoveAttribute(
        int descriptor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name
    );

    [DllImport("libc", EntryPoint = "fchown", SetLastError = true)]
    static extern int ChangeOwner(int descriptor, uint owner, uint group);

    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    static extern int ChangeMode(int descriptor, uint mode);

    [DllImport("libc", EntryPoint = "futimens", SetLastError = true)]
    static extern int SetTimes(int descriptor, long[] times);
}
