using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Wpilib.Installer;

internal static partial class RecoveryRegistration
{
    // Scope authorization and preservation of the interrupted record belong to
    // the journal. This primitive accepts only one exact GUID/hive/view identity;
    // it cannot write arbitrary key paths, traverse subkeys or follow REG_LINK.
    public static void Restore(
        JsonObject saved,
        JsonObject expected,
        CancellationToken token = default,
        Action<string>? checkpoint = null
    )
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Uninstall registration is Windows-only");
        var identity = QtRegistration.RecordIdentity(saved);
        Archive.Require(
            identity == QtRegistration.RecordIdentity(expected),
            "Recovery registration identity changed"
        );
        bool absent = Files.Text(saved["kind"]) == "absent";
        Archive.Require(
            absent ? saved.Count == 4 : saved.Count == 6 && Files.Text(saved["kind"]) == "key",
            "Invalid recovery registration shape"
        );
        Archive.Require(
            Archive.Canonical(saved).Length <= TotalLimit,
            "Oversized recovery registration"
        );
        var values = absent ? new JsonObject() : saved["values"]!.AsObject();
        Archive.Require(values.Count <= ValueCountLimit, "Too many recovery registration values");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, item) in values)
        {
            StrictUtf16.GetByteCount(name);
            Archive.Require(
                name.Length <= NameLimit
                    && !name.Contains('\0')
                    && names.Add(name)
                    && item is JsonObject value
                    && value.Count == 2
                    && value["type"]!.GetValue<uint>() is 0 or 1 or 2 or 3 or 4 or 5 or 7 or 11
                    && Convert.FromBase64String(Files.Text(value["data"])).Length <= ValueLimit,
                "Invalid recovery registration value"
            );
        }
        byte[]? security = absent ? null : Convert.FromBase64String(Files.Text(saved["security"]));
        if (security is not null)
        {
            Archive.Require(
                security.Length is > 0 and <= SecurityLimit,
                "Invalid recovery registration security"
            );
            _ = new RawSecurityDescriptor(security, 0);
        }
        void VerifyNamed(JsonObject record) =>
            Archive.Require(
                JsonNode.DeepEquals(record, Inspect(identity.ProductId, identity.AllUsers, token)),
                "Registration changed after recovery review"
            );
        VerifyNamed(expected);
        if (JsonNode.DeepEquals(saved, expected))
            return;
        using var hive = new SafeRegistryHandle(
            new IntPtr(identity.AllUsers ? unchecked((int)0x80000002) : unchecked((int)0x80000001)),
            false
        );
        string path = KeyPath(identity.ProductId);
        SafeRegistryHandle key;
        var current = expected.DeepClone().AsObject();
        bool created = Files.Text(current["kind"]) == "absent";
        if (created)
        {
            Archive.Require(!absent, "Unexpected empty registration restoration");
            Check(
                CreateRestoreKey(
                    hive,
                    path,
                    0,
                    null,
                    0,
                    0x02000100,
                    IntPtr.Zero,
                    out key,
                    out uint disposition
                ),
                "recreate uninstall registration"
            );
            if (disposition != 1)
            {
                key.Dispose();
                throw new IOException("Recovery registration appeared before creation");
            }
        }
        else
            Check(OpenKey(hive, path, 8, 0x02000100, out key), "open registration for recovery");
        using (key)
        {
            if (created)
            {
                current = CaptureKey(key, saved, token).Record;
                checkpoint?.Invoke("registration-created");
            }
            void VerifyKey()
            {
                token.ThrowIfCancellationRequested();
                VerifyNamed(current);
                Archive.Require(
                    JsonNode.DeepEquals(current, CaptureKey(key, current, token).Record),
                    "Registration replaced during recovery"
                );
            }
            VerifyKey();
            if (absent)
            {
                CheckNativeStatus(
                    DeleteRestoreKey(key),
                    "remove interrupted uninstall registration"
                );
                Check(
                    OpenKey(hive, UninstallBranch, 8, 0x101, out var parent),
                    "open registration parent for durability"
                );
                using (parent)
                    Check(FlushRestoreKey(parent), "flush removed registration");
                checkpoint?.Invoke("registration-deleted");
            }
            else
            {
                // Delete extras first, including case-only renamed values, so
                // restoration never exceeds capture's maximum number of values.
                foreach (
                    var name in current["values"]!.AsObject().Select(pair => pair.Key).ToArray()
                )
                {
                    if (values.ContainsKey(name))
                        continue;
                    VerifyKey();
                    Check(DeleteRestoreValue(key, name), "remove changed registration value");
                    current["values"]!.AsObject().Remove(name);
                    checkpoint?.Invoke("registration-value-deleted");
                }
                foreach (var (name, value) in values)
                {
                    if (JsonNode.DeepEquals(value, current["values"]![name]))
                        continue;
                    VerifyKey();
                    byte[] bytes = Convert.FromBase64String(Files.Text(value!["data"]));
                    SetExactValue(key, name, value["type"]!.GetValue<uint>(), bytes);
                    current["values"]![name] = value.DeepClone();
                    checkpoint?.Invoke("registration-value-restored");
                }
                VerifyKey();
                var descriptor = new RawSecurityDescriptor(security!, 0);
                if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclAutoInherited) != 0)
                    WindowsSecurity.ApplyAutomatic(
                        key,
                        4,
                        security!,
                        Convert.FromBase64String(Files.Text(current["security"]))
                    );
                else
                {
                    uint protection =
                        (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0
                            ? 0x80000000u
                            : 0x20000000u;
                    Check(
                        SetRestoreSecurity(key, 7 | protection, security!),
                        "restore registration security"
                    );
                }
                Check(FlushRestoreKey(key), "flush restored registration");
                checkpoint?.Invoke("registration-security-restored");
            }
        }
        VerifyNamed(saved);
    }

    static void CheckNativeStatus(int result, string operation)
    {
        if (result < 0)
            Check(unchecked((int)NativeStatusToError(result)), operation);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RestoreString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    static void SetExactValue(SafeRegistryHandle key, string name, uint type, byte[] bytes)
    {
        var native = new RestoreString
        {
            Length = checked((ushort)(2 * name.Length)),
            MaximumLength = checked((ushort)(2 * name.Length + 2)),
            Buffer = Marshal.StringToHGlobalUni(name),
        };
        try
        {
            CheckNativeStatus(
                SetRestoreValue(key, ref native, 0, type, bytes, (uint)bytes.Length),
                "restore exact registration value"
            );
        }
        finally
        {
            Marshal.FreeHGlobal(native.Buffer);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", CharSet = CharSet.Unicode)]
    static extern int CreateRestoreKey(
        SafeRegistryHandle hive,
        string path,
        uint reserved,
        string? className,
        uint options,
        uint access,
        IntPtr security,
        out SafeRegistryHandle key,
        out uint disposition
    );

    [DllImport("advapi32.dll", EntryPoint = "RegDeleteValueW", CharSet = CharSet.Unicode)]
    static extern int DeleteRestoreValue(SafeRegistryHandle key, string name);

    [DllImport("advapi32.dll", EntryPoint = "RegSetKeySecurity")]
    static extern int SetRestoreSecurity(
        SafeRegistryHandle key,
        uint information,
        byte[] descriptor
    );

    [DllImport("advapi32.dll", EntryPoint = "RegFlushKey")]
    static extern int FlushRestoreKey(SafeRegistryHandle key);

    [DllImport("ntdll.dll", EntryPoint = "NtDeleteKey")]
    static extern int DeleteRestoreKey(SafeRegistryHandle key);

    [DllImport("ntdll.dll", EntryPoint = "NtSetValueKey")]
    static extern int SetRestoreValue(
        SafeRegistryHandle key,
        ref RestoreString name,
        uint titleIndex,
        uint type,
        byte[] data,
        uint length
    );

    [DllImport("ntdll.dll", EntryPoint = "RtlNtStatusToDosError")]
    static extern uint NativeStatusToError(int status);
}
