using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;

namespace Wpilib.Installer;

internal static class WindowsSecurity
{
    [SupportedOSPlatform("windows")]
    public static byte[] Canonical(byte[] bytes)
    {
        // Windows can reorder the SID/ACL sections of a self-relative descriptor
        // after setting it. Normalize that layout, retaining every control flag,
        // ordered ACE, owner/group SID and the distinction between null/empty ACLs.
        var descriptor = new RawSecurityDescriptor(bytes, 0);
        var canonical = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(canonical, 0);
        return canonical;
    }

    // The caller must open with MAXIMUM_ALLOWED. SetSecurityInfo then retains
    // automatic inheritance without propagating ACEs into unrelated children.
    // https://learn.microsoft.com/windows/win32/api/aclapi/nf-aclapi-setsecurityinfo
    [SupportedOSPlatform("windows")]
    public static void ApplyAutomatic(
        SafeHandle handle,
        int objectType,
        byte[] saved,
        byte[] current
    )
    {
        var desired = new RawSecurityDescriptor(saved, 0);
        var actual = new RawSecurityDescriptor(current, 0);
        uint information =
            4
            | (
                (desired.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0
                    ? 0x80000000u
                    : 0x20000000u
            );
        if (desired.Owner != actual.Owner)
            information |= 1;
        if (desired.Group != actual.Group)
            information |= 2;
        byte[] canonical = Canonical(saved);
        var pinned = GCHandle.Alloc(canonical, GCHandleType.Pinned);
        try
        {
            IntPtr Section(int offset)
            {
                int start = checked(
                    (int)BinaryPrimitives.ReadUInt32LittleEndian(canonical.AsSpan(offset))
                );
                return start == 0 ? IntPtr.Zero : IntPtr.Add(pinned.AddrOfPinnedObject(), start);
            }
            uint error = SetSecurityInfo(
                handle,
                objectType,
                information,
                Section(4),
                Section(8),
                Section(16),
                IntPtr.Zero
            );
            if (error != 0)
                throw new IOException(
                    "Could not restore automatic security inheritance",
                    new Win32Exception(unchecked((int)error))
                );
        }
        finally
        {
            pinned.Free();
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "SetSecurityInfo")]
    static extern uint SetSecurityInfo(
        SafeHandle handle,
        int objectType,
        uint information,
        IntPtr owner,
        IntPtr group,
        IntPtr dacl,
        IntPtr sacl
    );
}
