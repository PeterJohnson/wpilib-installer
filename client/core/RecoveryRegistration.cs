using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Wpilib.Installer;

// Read-only preimage primitive for Qt's exact uninstall registration. The caller
// must establish the installation's identity and scope; a record does not grant
// authority to restore or delete a key. Never discover ownership by DisplayName.
internal static partial class RecoveryRegistration
{
    internal const string UninstallBranch = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    const int ValueLimit = 16 * 1024 * 1024;
    const int TotalLimit = 64 * 1024 * 1024;
    const int SecurityLimit = 1024 * 1024;
    internal const int ValueCountLimit = 1024;
    const int NameLimit = 16383;
    static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);

    internal static string KeyPath(Guid productId)
    {
        Archive.Require(
            productId != Guid.Empty,
            "An installation registration identity is required"
        );
        return UninstallBranch + "\\" + productId.ToString("B");
    }

    public static JsonObject Inspect(
        Guid productId,
        bool allUsers,
        CancellationToken token = default
    )
    {
        token.ThrowIfCancellationRequested();
        string path = KeyPath(productId);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Uninstall registration is Windows-only");

        // Reopening also detects replacement/removal of the named key. Windows
        // provides no read lock across these calls: both captures and their native
        // last-write timestamps must agree. A concurrent change fails preparation.
        var first = Capture(path, productId, allUsers, token);
        var second = Capture(path, productId, allUsers, token);
        Archive.Require(
            first.LastWrite == second.LastWrite && JsonNode.DeepEquals(first.Record, second.Record),
            "Uninstall registration changed during recovery capture"
        );
        Archive.Require(
            Archive.Canonical(first.Record).Length <= TotalLimit,
            "Encoded registration exceeded the recovery metadata limit"
        );
        token.ThrowIfCancellationRequested();
        return first.Record;
    }

    [SupportedOSPlatform("windows")]
    static (JsonObject Record, long LastWrite) Capture(
        string path,
        Guid productId,
        bool allUsers,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var record = new JsonObject
        {
            ["kind"] = "absent",
            ["hive"] = allUsers ? "HKLM" : "HKCU",
            ["view"] = 64,
            ["product_uuid"] = productId.ToString("B"),
        };
        // Predefined HKEY values are borrowed, not opened with broad base-hive
        // rights. RegistryKey.OpenBaseKey(...).Handle would request write access
        // to the hive even though the final key only needs read access.
        using var hive = new SafeRegistryHandle(
            new IntPtr(allUsers ? unchecked((int)0x80000002) : unchecked((int)0x80000001)),
            ownsHandle: false
        );
        // OPEN_LINK inspects the final key itself. QUERY_VALUE | READ_CONTROL |
        // WOW64_64KEY gives no write/create/delete rights. The pinned worker is x64.
        int result = OpenKey(hive, path, 8, 0x20101, out var key);
        using (key)
        {
            if (result == 2) // Only ERROR_FILE_NOT_FOUND means an absent key.
                return (record, 0);
            Check(result, "open uninstall registration");
            return CaptureKey(key, record, token);
        }
    }

    internal static (JsonObject Record, long LastWrite) CaptureKey(
        SafeRegistryHandle key,
        JsonObject identity,
        CancellationToken token = default
    )
    {
        var record = identity.DeepClone().AsObject();
        var before = Information(key);
        var values = new JsonObject();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var name = new char[checked((int)before.MaxName + 1)];
        var data = new byte[Math.Max(1, (int)before.MaxData)];
        long total = 0;
        for (uint index = 0; index <= before.Values; index++)
        {
            token.ThrowIfCancellationRequested();
            uint nameLength = (uint)name.Length;
            uint dataLength = (uint)data.Length;
            int result = EnumValue(
                key,
                index,
                name,
                ref nameLength,
                IntPtr.Zero,
                out uint type,
                data,
                ref dataLength
            );
            if (index == before.Values)
            {
                Archive.Require(result == 259, "Uninstall registration value count changed");
                break;
            }
            Check(result, "read uninstall registration value");
            Archive.Require(
                nameLength < name.Length && dataLength <= data.Length,
                "Invalid registration value length"
            );
            // REG_LINK is deliberately unsupported: do not turn a registry
            // symbolic link into permission to inspect or later replace its target.
            Archive.Require(
                type is 0 or 1 or 2 or 3 or 4 or 5 or 7 or 11,
                "Unsupported uninstall registration value type"
            );
            string valueName = new(name, 0, (int)nameLength);
            StrictUtf16.GetByteCount(valueName); // Reject unpaired UTF-16 surrogates.
            Archive.Require(names.Add(valueName), "Duplicate registration value name");
            total = checked(total + dataLength + 2L * nameLength);
            Archive.Require(total <= TotalLimit, "Registration values exceeded recovery limits");
            values[valueName] = new JsonObject
            {
                ["type"] = type,
                // Preserve bytes and native types, including empty/default
                // values and malformed string termination. Never expand %VAR%.
                ["data"] = Convert.ToBase64String(data, 0, (int)dataLength),
            };
        }
        token.ThrowIfCancellationRequested();
        var security = new byte[before.Security];
        uint securityLength = (uint)security.Length;
        Check(GetSecurity(key, 7, security, ref securityLength), "read registration security");
        Archive.Require(
            securityLength > 0 && securityLength <= security.Length,
            "Invalid registration security length"
        );
        Archive.Require(
            before == Information(key),
            "Uninstall registration changed during recovery capture"
        );
        record["kind"] = "key";
        record["values"] = values;
        // Owner, group and DACL only. SACLs require separate privileges and are
        // outside this contract. Last-write is a race check, not restorable data.
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Uninstall registration is Windows-only");
        record["security"] = Convert.ToBase64String(
            WindowsSecurity.Canonical(security.AsSpan(0, (int)securityLength).ToArray())
        );
        return (record, before.LastWrite);
    }

    readonly record struct KeyInfo(
        uint Values,
        uint MaxName,
        uint MaxData,
        uint Security,
        long LastWrite
    );

    static KeyInfo Information(SafeRegistryHandle key)
    {
        // Qt's registration is a flat, classless key. Refuse foreign structures
        // instead of silently losing their subkeys or classes in a future restore.
        var className = new char[2];
        uint classLength = (uint)className.Length;
        Check(
            QueryInformation(
                key,
                className,
                ref classLength,
                IntPtr.Zero,
                out uint children,
                out _,
                out _,
                out uint values,
                out uint maxName,
                out uint maxData,
                out uint security,
                out long lastWrite
            ),
            "inspect uninstall registration"
        );
        Archive.Require(
            children == 0 && classLength == 0,
            "Unsupported uninstall registration structure"
        );
        Archive.Require(
            values <= ValueCountLimit
                && maxName <= NameLimit
                && maxData <= ValueLimit
                && security > 0
                && security <= SecurityLimit,
            "Uninstall registration exceeded recovery limits"
        );
        return new(values, maxName, maxData, security, lastWrite);
    }

    static void Check(int error, string operation)
    {
        if (error != 0)
            throw new IOException("Could not " + operation, new Win32Exception(error));
    }

    // Registry APIs return LSTATUS directly; GetLastError is not their result.
    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode)]
    static extern int OpenKey(
        SafeRegistryHandle hive,
        string path,
        uint options,
        uint access,
        out SafeRegistryHandle key
    );

    [DllImport("advapi32.dll", EntryPoint = "RegEnumValueW", CharSet = CharSet.Unicode)]
    static extern int EnumValue(
        SafeRegistryHandle key,
        uint index,
        [Out] char[] name,
        ref uint nameLength,
        IntPtr reserved,
        out uint type,
        [Out] byte[] data,
        ref uint dataLength
    );

    [DllImport("advapi32.dll", EntryPoint = "RegGetKeySecurity")]
    static extern int GetSecurity(
        SafeRegistryHandle key,
        uint information,
        [Out] byte[] descriptor,
        ref uint length
    );

    [DllImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW", CharSet = CharSet.Unicode)]
    static extern int QueryInformation(
        SafeRegistryHandle key,
        [Out] char[] className,
        ref uint classLength,
        IntPtr reserved,
        out uint subkeys,
        out uint maxSubkeyLength,
        out uint maxClassLength,
        out uint values,
        out uint maxValueNameLength,
        out uint maxValueLength,
        out uint securityLength,
        out long lastWrite
    );
}
