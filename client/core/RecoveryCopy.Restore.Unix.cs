using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    [UnsupportedOSPlatform("windows")]
    static void RestoreUnixStructure(
        string path,
        JsonObject saved,
        bool create,
        CancellationToken token
    )
    {
        bool link = Files.Text(saved["kind"]) == "link";
        var metadata = saved["metadata"]!.AsObject();
        uint owner = metadata["uid"]!.GetValue<uint>();
        uint group = metadata["gid"]!.GetValue<uint>();
        uint mode = metadata["mode"]!.GetValue<uint>();
        uint flags = metadata["flags"]!.GetValue<uint>();
        long seconds = metadata["mtime_seconds"]!.GetValue<long>();
        long nanos = metadata["mtime_nanoseconds"]!.GetValue<long>();
        Archive.Require(nanos is >= 0 and < 1000000000, "Invalid recovery timestamp");
        if (!OperatingSystem.IsMacOS())
            Archive.Require(
                flags == 0 && (!link || (mode & 0xfff) == 511),
                "Unsupported Linux recovery metadata"
            );
        string target = link ? Files.Text(saved["target"]) : "";
        Archive.Require(
            !link || (target.Length is > 0 and <= 32768 && !target.Contains('\0')),
            "Invalid recovery link target"
        );
        var attributes = metadata["xattrs"]!
            .AsObject()
            .ToDictionary(
                pair => pair.Key,
                pair => Convert.FromBase64String(Files.Text(pair.Value)),
                StringComparer.Ordinal
            );
        Archive.Require(
            attributes.All(pair =>
                pair.Key.Length > 0
                && !pair.Key.Contains('\0')
                && pair.Value.Length <= AttributeValueLimit
            )
                && attributes.Sum(pair => (long)pair.Value.Length) <= AttributeTotalLimit,
            "Invalid recovery extended attributes"
        );
        if (create)
        {
            if (link)
                File.CreateSymbolicLink(path, target);
            else
                Directory.CreateDirectory(path, (UnixFileMode)448);
        }
        else if (link)
            Archive.Require(
                new FileInfo(path).LinkTarget == target,
                "Recovery link target must be restored before its metadata"
            );
        var current = UnixStructure(path, link, token)["metadata"]!.AsObject();
        if (current["uid"]!.GetValue<uint>() != owner || current["gid"]!.GetValue<uint>() != group)
            CheckNative(LinkChangeOwner(path, owner, group), "restore structure ownership");
        foreach (var (name, _) in current["xattrs"]!.AsObject())
        {
            token.ThrowIfCancellationRequested();
            if (!attributes.ContainsKey(name))
                CheckNative(
                    OperatingSystem.IsMacOS()
                        ? MacRemoveLinkAttribute(path, name, 1)
                        : LinuxRemoveLinkAttribute(path, name),
                    "remove changed structure attribute"
                );
        }
        foreach (var (name, value) in attributes)
        {
            token.ThrowIfCancellationRequested();
            CheckNative(
                OperatingSystem.IsMacOS()
                    ? MacSetLinkAttribute(path, name, value, (nuint)value.Length, 0, 1)
                    : LinuxSetLinkAttribute(path, name, value, (nuint)value.Length, 0),
                "restore structure attribute"
            );
        }
        if (OperatingSystem.IsMacOS())
        {
            CheckNative(MacLinkChangeMode(path, mode & 0xfff), "restore structure mode");
            string aclText = Files.Text(metadata["acl"]);
            if (aclText != Files.Text(current["acl"]))
                RestoreMacStructureAcl(path, link, aclText);
            var request = new AttributeList { Count = 5, Common = 0x400 }; // ATTR_CMN_MODTIME
            CheckNative(
                MacSetPathAttributes(path, ref request, [seconds, nanos], 16, 1),
                "restore structure modification time"
            );
            CheckNative(MacLinkChangeFlags(path, flags), "restore structure flags");
        }
        else
        {
            if (!link)
            {
                // O_DIRECTORY | O_NOFOLLOW: a replaced pathname cannot make chmod
                // follow a link. This descriptor only changes the directory itself.
                int descriptor = OpenRestoreDirectory(path, 0x10000 | 0x20000);
                CheckNative(descriptor, "open recovery directory");
                try
                {
                    CheckNative(ChangeMode(descriptor, mode & 0xfff), "restore directory mode");
                }
                finally
                {
                    CloseRestoreDirectory(descriptor);
                }
            }
            CheckNative(
                LinkSetTimes(-100, path, [0, 1073741822, seconds, nanos], 0x100),
                "restore structure modification time"
            );
        }
    }

    [DllImport("libc", EntryPoint = "lchown", SetLastError = true)]
    static extern int LinkChangeOwner(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint owner,
        uint group
    );

    [DllImport("libc", EntryPoint = "lsetxattr", SetLastError = true)]
    static extern int LinuxSetLinkAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        int flags
    );

    [DllImport("libc", EntryPoint = "lremovexattr", SetLastError = true)]
    static extern int LinuxRemoveLinkAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name
    );

    [DllImport("libc", EntryPoint = "utimensat", SetLastError = true)]
    static extern int LinkSetTimes(
        int directory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        long[] times,
        int flags
    );

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    static extern int OpenRestoreDirectory(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags
    );

    [DllImport("libc", EntryPoint = "close")]
    static extern int CloseRestoreDirectory(int descriptor);

    [DllImport(MacLibrary, EntryPoint = "setxattr", SetLastError = true)]
    static extern int MacSetLinkAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        uint position,
        int options
    );

    [DllImport(MacLibrary, EntryPoint = "removexattr", SetLastError = true)]
    static extern int MacRemoveLinkAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int options
    );

    [DllImport(MacLibrary, EntryPoint = "lchmod", SetLastError = true)]
    static extern int MacLinkChangeMode(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint mode
    );

    [DllImport(MacLibrary, EntryPoint = "lchflags", SetLastError = true)]
    static extern int MacLinkChangeFlags(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        uint flags
    );

    [DllImport(MacLibrary, EntryPoint = "setattrlist", SetLastError = true)]
    static extern int MacSetPathAttributes(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref AttributeList request,
        long[] values,
        nuint size,
        uint options
    );

    [DllImport(MacLibrary, EntryPoint = "acl_from_text", SetLastError = true)]
    static extern IntPtr AclFromText([MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    static void RestoreMacStructureAcl(string path, bool link, string text)
    {
        // Darwin's acl_delete_link_np and acl_set_link_np on symlinks are
        // ENOTSUP stubs. O_SYMLINK opens the link itself; descriptor-based file
        // security also supports removing an ACL without changing its target.
        int descriptor = MacOpenRestoreStructure(path, 0x100 | (link ? 0x200000 : 0x100000));
        CheckNative(descriptor, "open structure ACL without following links");
        try
        {
            if (text.Length == 0)
            {
                var security = FileSecurityAllocate();
                if (security == IntPtr.Zero)
                    throw NativeFailure("allocate structure security");
                try
                {
                    CheckNative(
                        SetFileSecurityProperty(security, 5, new IntPtr(1)),
                        "prepare empty structure ACL"
                    );
                    CheckNative(
                        ChangeFileSecurity(descriptor, security),
                        "remove changed structure ACL"
                    );
                }
                finally
                {
                    FileSecurityFree(security);
                }
            }
            else
            {
                var acl = AclFromText(text);
                if (acl == IntPtr.Zero)
                    throw NativeFailure("decode recovery ACL");
                try
                {
                    CheckNative(SetDescriptorAcl(descriptor, acl), "restore structure ACL");
                }
                finally
                {
                    AclFree(acl);
                }
            }
        }
        finally
        {
            CloseRestoreDirectory(descriptor);
        }
    }

    [DllImport(MacLibrary, EntryPoint = "open", SetLastError = true)]
    static extern int MacOpenRestoreStructure(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags
    );

    [DllImport(MacLibrary, EntryPoint = "acl_set_fd", SetLastError = true)]
    static extern int SetDescriptorAcl(int descriptor, IntPtr acl);

    [DllImport(MacLibrary, EntryPoint = "filesec_init", SetLastError = true)]
    static extern IntPtr FileSecurityAllocate();

    [DllImport(MacLibrary, EntryPoint = "filesec_free")]
    static extern void FileSecurityFree(IntPtr security);

    [DllImport(MacLibrary, EntryPoint = "filesec_set_property", SetLastError = true)]
    static extern int SetFileSecurityProperty(IntPtr security, int property, IntPtr value);

    [DllImport(MacLibrary, EntryPoint = "fchmodx_np", SetLastError = true)]
    static extern int ChangeFileSecurity(int descriptor, IntPtr security);
}
