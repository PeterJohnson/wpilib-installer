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
}
