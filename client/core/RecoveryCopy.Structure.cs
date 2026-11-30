using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    // Keep restorable values, rather than hashes alone, for objects whose data is
    // their metadata. This reads one directory/link, never its children or target.
    // Callers still own ancestor validation, the installation lease, and durable
    // journal storage. This primitive grants no permission to restore anything.
    public static JsonObject InspectStructure(
        string path,
        bool link,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        JsonObject Read() =>
            OperatingSystem.IsWindows()
                ? WindowsStructure(path, link, token)
                : UnixStructure(path, link, token);
        var record = Read();
        Archive.Require(
            Archive.Canonical(record).Length <= 64 * 1024 * 1024,
            "Directory or link metadata exceeds the recovery record limit"
        );
        // Detect changes during enumeration, including a replaced Unix pathname.
        // This is not an atomic snapshot of files another process keeps modifying.
        Compare(record, Read(), "Directory or link changed while reading recovery metadata");
        token.ThrowIfCancellationRequested();
        return record;
    }

    static JsonObject UnixStructure(string path, bool link, CancellationToken token)
    {
        string kind = link ? "link" : "directory";
        var info = UnixInfo(path, kind);
        var values = ReadAttributes(
            names =>
                OperatingSystem.IsMacOS()
                    ? MacListPathAttributes(path, names, (nuint)names.Length, 1)
                    : LinuxListLinkAttributes(path, names, (nuint)names.Length),
            (name, value, size) =>
                OperatingSystem.IsMacOS()
                    ? MacGetPathAttribute(path, name, value, size, 0, 1)
                    : LinuxGetLinkAttribute(path, name, value, size),
            token
        );
        var attributes = new JsonObject();
        foreach (var (name, value) in values)
            attributes[name] = Convert.ToBase64String(value);
        var record = new JsonObject
        {
            ["kind"] = kind,
            ["platform"] = OperatingSystem.IsMacOS() ? "macos" : "linux",
            ["metadata"] = new JsonObject
            {
                ["uid"] = info.Owner,
                ["gid"] = info.Group,
                ["mode"] = info.Mode,
                ["flags"] = info.Flags,
                ["mtime_seconds"] = info.Seconds,
                ["mtime_nanoseconds"] = info.Nanoseconds,
                ["xattrs"] = attributes,
                ["acl"] = OperatingSystem.IsMacOS() ? MacAcl(GetLinkAcl(path, 0x100)) : null,
            },
        };
        if (link)
        {
            var target = new FileInfo(path).LinkTarget;
            Archive.Require(target is not null && target.Length <= 32768, "Invalid recovery link");
            record["target"] = target;
        }
        return record;
    }

    [DllImport("libc", EntryPoint = "llistxattr", SetLastError = true)]
    static extern nint LinuxListLinkAttributes(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [Out] byte[] names,
        nuint size
    );

    [DllImport("libc", EntryPoint = "lgetxattr", SetLastError = true)]
    static extern nint LinuxGetLinkAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[]? value,
        nuint size
    );

    [DllImport(MacLibrary, EntryPoint = "listxattr", SetLastError = true)]
    static extern nint MacListPathAttributes(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [Out] byte[] names,
        nuint size,
        int options
    );

    [DllImport(MacLibrary, EntryPoint = "getxattr", SetLastError = true)]
    static extern nint MacGetPathAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[]? value,
        nuint size,
        uint position,
        int options
    );

    [DllImport(MacLibrary, EntryPoint = "acl_get_link_np", SetLastError = true)]
    static extern IntPtr GetLinkAcl([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int type);
}
