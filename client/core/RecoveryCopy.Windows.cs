using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static partial class RecoveryCopy
{
    [SupportedOSPlatform("windows")]
    static void CopyWindows(
        string source,
        string destination,
        CancellationToken token,
        Action<long>? progress
    )
    {
        ExceptionDispatchInfo? callbackError = null;
        WindowsCopyCallback callback = (
            total,
            copied,
            streamSize,
            streamCopied,
            number,
            reason,
            sourceHandle,
            destinationHandle,
            context
        ) =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                progress?.Invoke(copied);
                token.ThrowIfCancellationRequested();
                return 0;
            }
            catch (Exception error)
            {
                callbackError = ExceptionDispatchInfo.Capture(error);
                return 2; // PROGRESS_STOP leaves our owned partial file for cleanup.
            }
        };
        try
        {
            bool success = CopyFileWindows(
                ExtendedPath(source),
                ExtendedPath(destination),
                callback,
                IntPtr.Zero,
                IntPtr.Zero,
                0
            );
            var failure = success ? null : NativeFailure("copy file and Windows streams");
            callbackError?.Throw();
            token.ThrowIfCancellationRequested();
            if (failure != null)
                throw failure;
        }
        finally
        {
            GC.KeepAlive(callback);
        }

        // CopyFileEx documents resource security attributes, not complete ACL
        // equivalence. Explicitly retain owner, group and DACL, including protection.
        var bytes = ReadSecurity(source);
        var descriptor = new RawSecurityDescriptor(bytes, 0);
        var targetDescriptor = new RawSecurityDescriptor(ReadSecurity(destination), 0);
        // A standard user may be unable to assign even an unchanged primary
        // group SID. Request ownership writes only when they are actually needed.
        var sections = AccessControlSections.Access;
        uint information = 4;
        if (descriptor.Owner != targetDescriptor.Owner)
        {
            sections |= AccessControlSections.Owner;
            information |= 1;
        }
        if (descriptor.Group != targetDescriptor.Group)
        {
            sections |= AccessControlSections.Group;
            information |= 2;
        }
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0)
        {
            var security = new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(bytes, sections);
            new FileInfo(destination).SetAccessControl(security);
        }
        else
        {
            // SetSecurityInfo converts legacy ACLs to automatic inheritance even
            // when their ACEs are unchanged. Preserve the source's existing model
            // with SetFileSecurity; the final record checks all inheritance flags.
            uint protection =
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0
                    ? 0x80000000u
                    : 0x20000000u;
            if (!SetSecurity(ExtendedPath(destination), information | protection, bytes))
                throw NativeFailure("preserve legacy file security");
        }
    }

    [SupportedOSPlatform("windows")]
    static JsonObject WindowsMetadata(string path, CancellationToken token)
    {
        var security = new RawSecurityDescriptor(ReadSecurity(path), 0);
        byte[]? dacl = null;
        if (security.DiscretionaryAcl is { } acl)
        {
            dacl = new byte[acl.BinaryLength];
            acl.GetBinaryForm(dacl, 0);
        }
        // Compare every ordered ACE and the inheritance control flags. Null and
        // empty ACLs must remain distinct (allow all versus deny all).
        var descriptor = new JsonObject
        {
            ["owner"] = security.Owner?.Value,
            ["group"] = security.Group?.Value,
            ["dacl_present"] = (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) != 0,
            ["dacl_protected"] =
                (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0,
            ["dacl_auto_inherited"] =
                (security.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0,
            ["dacl_auto_inherit_required"] =
                (security.ControlFlags & ControlFlags.DiscretionaryAclAutoInheritRequired) != 0,
            ["dacl"] = dacl == null ? null : Convert.ToBase64String(dacl),
        };
        var streams = new JsonObject();
        var enumeration = FindFirstStream(ExtendedPath(path), 0, out var data, 0);
        if (enumeration == new IntPtr(-1))
            throw NativeFailure("enumerate file streams");
        try
        {
            do
            {
                token.ThrowIfCancellationRequested();
                if (data.Name == "::$DATA")
                    continue;
                Archive.Require(
                    streams.Count < 1024
                        && data.Name.StartsWith(':')
                        && data.Name.EndsWith(":$DATA", StringComparison.Ordinal),
                    "Unsupported file stream"
                );
                string name = data.Name[1..^6];
                Archive.Require(
                    name.Length > 0
                        && name.IndexOfAny([':', '\\', '/', '\0']) < 0
                        && !streams.ContainsKey(name),
                    "Invalid file stream name"
                );
                using var stream = new FileStream(
                    ExtendedPath(path) + data.Name,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read
                );
                Archive.Require(stream.Length == data.Size, "File stream changed while reading");
                streams[name] = new JsonObject
                {
                    ["size"] = stream.Length,
                    ["sha256"] = Hash(stream, token),
                };
            } while (FindNextStream(enumeration, out data));
            if (Marshal.GetLastPInvokeError() != 38) // ERROR_HANDLE_EOF
                throw NativeFailure("enumerate file streams");
        }
        finally
        {
            FindClose(enumeration);
        }
        return new JsonObject
        {
            ["attributes"] = (int)File.GetAttributes(path),
            ["creation_time"] = File.GetCreationTimeUtc(path).Ticks,
            ["modification_time"] = File.GetLastWriteTimeUtc(path).Ticks,
            ["security"] = descriptor,
            ["streams"] = streams,
        };
    }

    static byte[] ReadSecurity(string path)
    {
        // A fixed cap prevents malformed/shared filesystems from driving unbounded allocation.
        var buffer = new byte[1024 * 1024];
        if (!GetSecurity(ExtendedPath(path), 7, buffer, (uint)buffer.Length, out uint length))
            throw NativeFailure("read file security");
        Archive.Require(length > 0 && length <= buffer.Length, "Invalid file security length");
        return buffer.AsSpan(0, (int)length).ToArray();
    }

    static string ExtendedPath(string path)
    {
        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate uint WindowsCopyCallback(
        long total,
        long copied,
        long streamSize,
        long streamCopied,
        uint streamNumber,
        uint reason,
        IntPtr source,
        IntPtr destination,
        IntPtr context
    );

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StreamData
    {
        public long Size;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        public string Name;
    }

    [DllImport(
        "kernel32.dll",
        EntryPoint = "CopyFileExW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CopyFileWindows(
        string source,
        string destination,
        WindowsCopyCallback progress,
        IntPtr context,
        IntPtr cancel,
        uint flags
    );

    [DllImport(
        "advapi32.dll",
        EntryPoint = "GetFileSecurityW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSecurity(
        string path,
        uint information,
        [Out] byte[] descriptor,
        uint length,
        out uint needed
    );

    [DllImport(
        "advapi32.dll",
        EntryPoint = "SetFileSecurityW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetSecurity(string path, uint information, byte[] descriptor);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "FindFirstStreamW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    static extern IntPtr FindFirstStream(string path, int level, out StreamData data, uint flags);

    [DllImport(
        "kernel32.dll",
        EntryPoint = "FindNextStreamW",
        CharSet = CharSet.Unicode,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindNextStream(IntPtr enumeration, out StreamData data);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FindClose(IntPtr enumeration);
}
