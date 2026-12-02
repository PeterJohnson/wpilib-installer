using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Wpilib.Installer;

internal static class RecoveryRegistrationTests
{
    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException("Recovery registration contract failed: " + message);
    }

    static void Reject<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new IOException("Unsupported recovery registration was accepted");
    }

    public static JsonArray Run()
    {
        var checks = new JsonArray();
        void Passed(string name)
        {
            checks.Add((JsonNode)name);
            Console.WriteLine("Passed: " + name);
        }
        var id = Guid.NewGuid();
        Require(
            RecoveryRegistration.KeyPath(id)
                == RecoveryRegistration.UninstallBranch + "\\" + id.ToString("B"),
            "key must be derived from the GUID, not an arbitrary path"
        );
        Reject<IOException>(() => RecoveryRegistration.KeyPath(Guid.Empty));
        Passed("registration identity is an exact nonempty GUID");
        Reject<OperationCanceledException>(() =>
            RecoveryRegistration.Inspect(id, false, new CancellationToken(true))
        );
        Passed("registration capture honors cancellation before opening the key");
        if (OperatingSystem.IsWindows())
            Windows(id, Passed);
        else
        {
            Reject<PlatformNotSupportedException>(() => RecoveryRegistration.Inspect(id, false));
            Reject<PlatformNotSupportedException>(() =>
                RecoveryRegistration.Restore(new JsonObject(), new JsonObject())
            );
            Passed("registration capture and restoration cannot access another platform");
        }
        return checks;
    }

    [SupportedOSPlatform("windows")]
    static void Windows(Guid id, Action<string> passed)
    {
        string path = RecoveryRegistration.KeyPath(id);
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        var absent = RecoveryRegistration.Inspect(id, false);
        Require(Files.Text(absent["kind"]) == "absent", "fresh fixture identity must be absent");
        using (var missing = hive.OpenSubKey(path))
            Require(missing == null, "inspection created the key");
        Require(
            Files.Text(absent["hive"]) == "HKCU" && absent["view"]!.GetValue<int>() == 64,
            "registration scope and view"
        );
        Require(
            Files.Text(RecoveryRegistration.Inspect(id, true)["hive"]) == "HKLM",
            "machine scope read is explicit and does not create a key"
        );
        passed("absent registrations remain absent in both scopes");

        // Every mutation is confined to this new, randomly named fixture key.
        // Create with explicit ACL-edit rights: ordinary CreateSubKey(writable:
        // true) grants read/write values, not WRITE_DAC or WRITE_OWNER.
        int creation = CreateKey(
            hive.Handle,
            path,
            0,
            null,
            0,
            0xf013f,
            IntPtr.Zero,
            out var ownedHandle,
            out uint disposition
        );
        using var owned = ownedHandle;
        Require(creation == 0 && disposition == 1, "create owned fixture key");
        using var key = RegistryKey.FromHandle(ownedHandle, RegistryView.Registry64);
        try
        {
            var empty = RecoveryRegistration.Inspect(id, false);
            Require(
                Files.Text(empty["kind"]) == "key" && empty["values"]!.AsObject().Count == 0,
                "empty key differs from absent key"
            );
            passed("empty registration key is distinct from absence");
            var expected = new Dictionary<string, (uint Type, byte[] Data)>
            {
                [""] = (1, Encoding.Unicode.GetBytes("default\0")),
                ["DisplayName"] = (1, Encoding.Unicode.GetBytes("Test 測試\0")),
                ["expand"] = (2, Encoding.Unicode.GetBytes("%USERPROFILE%\\literal\0")),
                ["multi"] = (7, Encoding.Unicode.GetBytes("a\0b\0\0")),
                ["dword"] = (4, [0x78, 0x56, 0x34, 0x12]),
                ["big-endian"] = (5, [0x12, 0x34, 0x56, 0x78]),
                ["qword"] = (11, [1, 2, 3, 4, 5, 6, 7, 8]),
                ["binary"] = (3, [0, 255, 1, 0]),
                ["empty"] = (3, []),
                ["none"] = (0, []),
                ["unterminated"] = (1, Encoding.Unicode.GetBytes("no null")),
            };
            foreach (var item in expected)
            {
                if (item.Key == "unterminated")
                    SetUnterminated(key, item.Key, item.Value.Data);
                else
                    Set(key, item.Key, item.Value.Type, item.Value.Data);
            }
            SetAcl(key);
            var captured = RecoveryRegistration.Inspect(id, false);
            Require(
                JsonNode.DeepEquals(captured, RecoveryRegistration.Inspect(id, false)),
                "stable capture"
            );
            Require(captured["values"]!.AsObject().Count == expected.Count, "all values captured");
            foreach (var item in expected)
            {
                var value = captured["values"]![item.Key]!;
                Require(
                    value["type"]!.GetValue<uint>() == item.Value.Type,
                    "native type " + item.Key
                );
                Require(
                    Convert
                        .FromBase64String(Files.Text(value["data"]))
                        .SequenceEqual(item.Value.Data),
                    "raw bytes " + item.Key
                );
            }
            passed("typed raw values retain default empty Unicode and unexpanded data");
            var security = key.GetAccessControl(
                    AccessControlSections.Owner
                        | AccessControlSections.Group
                        | AccessControlSections.Access
                )
                .GetSecurityDescriptorBinaryForm();
            // Native self-relative descriptors may lay out SID/ACL sections in
            // a different order than .NET's serializer. Compare their canonical
            // binary forms, retaining control flags, ACE order and null/empty ACLs.
            var descriptor = new RawSecurityDescriptor(
                Convert.FromBase64String(Files.Text(captured["security"])),
                0
            );
            var normalized = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(normalized, 0);
            Require(
                normalized.SequenceEqual(security),
                "owner group and protected DACL retained exactly"
            );
            Require(
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0,
                "fixture DACL must be protected"
            );
            passed("registration owner group and protected DACL captured");

            Set(key, "binary", 3, [9, 8, 7]);
            Require(
                !JsonNode.DeepEquals(captured, RecoveryRegistration.Inspect(id, false)),
                "changed value detected"
            );
            Require(
                Convert
                    .FromBase64String(Files.Text(captured["values"]!["binary"]!["data"]))
                    .SequenceEqual(expected["binary"].Data),
                "saved bytes are independent"
            );
            passed("registration value change leaves saved preimage intact");
            var beforeAcl = RecoveryRegistration.Inspect(id, false);
            var acl = key.GetAccessControl();
            acl.AddAccessRule(
                new RegistryAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                    RegistryRights.ReadKey,
                    AccessControlType.Allow
                )
            );
            key.SetAccessControl(acl);
            Require(
                !JsonNode.DeepEquals(beforeAcl, RecoveryRegistration.Inspect(id, false)),
                "DACL change detected"
            );
            passed("registration DACL changes are observable");
            Set(key, "post-interruption-user-value", 3, [5, 6]);
            var changed = RecoveryRegistration.Inspect(id, false);
            Reject<IOException>(() => RecoveryRegistration.Restore(captured, captured));
            RecoveryRegistration.Restore(captured, changed);
            Require(
                JsonNode.DeepEquals(captured, RecoveryRegistration.Inspect(id, false)),
                "all exact typed values and original security restored"
            );
            passed("registration restoration preserves raw unterminated values and exact security");
            Set(key, "binary", 3, [8]);
            changed = RecoveryRegistration.Inspect(id, false);
            Reject<InvalidOperationException>(() =>
                RecoveryRegistration.Restore(captured, changed, checkpoint: point =>
                {
                    if (point == "registration-value-restored")
                        throw new InvalidOperationException("simulated stop");
                })
            );
            RecoveryRegistration.Restore(captured, RecoveryRegistration.Inspect(id, false));
            Require(
                JsonNode.DeepEquals(captured, RecoveryRegistration.Inspect(id, false)),
                "interrupted restore can resume from verified current state"
            );
            passed("registration restore resumes after an interrupted value write");
            var replacementId = Guid.NewGuid();
            var missing = RecoveryRegistration.Inspect(replacementId, false);
            var recreated = captured.DeepClone().AsObject();
            recreated["product_uuid"] = replacementId.ToString("B");
            try
            {
                RecoveryRegistration.Restore(recreated, missing);
                Require(
                    JsonNode.DeepEquals(
                        recreated,
                        RecoveryRegistration.Inspect(replacementId, false)
                    ),
                    "missing registration recreated"
                );
                RecoveryRegistration.Restore(missing, recreated);
                Require(
                    JsonNode.DeepEquals(
                        missing,
                        RecoveryRegistration.Inspect(replacementId, false)
                    ),
                    "fresh interrupted registration removed"
                );
            }
            finally
            {
                hive.DeleteSubKeyTree(
                    RecoveryRegistration.KeyPath(replacementId),
                    throwOnMissingSubKey: false
                );
            }
            passed("exact reserved registration can be recreated or removed without other keys");

            using (key.CreateSubKey("foreign-child")) { }
            Reject<IOException>(() => RecoveryRegistration.Inspect(id, false));
            Reject<IOException>(() => RecoveryRegistration.Restore(captured, captured));
            key.DeleteSubKey("foreign-child");
            passed("foreign registration subkeys are rejected");
            Set(key, "foreign-type", 8, [1, 2, 3, 4]);
            Reject<IOException>(() => RecoveryRegistration.Inspect(id, false));
            key.DeleteValue("foreign-type");
            passed("unsupported registration types are rejected");
            VerifyLink(hive, id, key);
            passed("registry symbolic links are rejected without touching their target");
            Set(key, "too-large", 3, new byte[16 * 1024 * 1024 + 1]);
            Reject<IOException>(() => RecoveryRegistration.Inspect(id, false));
            key.DeleteValue("too-large");
            for (int i = 0; i < 1025; i++)
                Set(key, "bounded-" + i, 0, []);
            Reject<IOException>(() => RecoveryRegistration.Inspect(id, false));
            passed("registration size and value count are bounded");
        }
        finally
        {
            // Only the fixture's known key is removed, even if a check fails.
            hive.DeleteSubKeyTree(path, throwOnMissingSubKey: true);
        }
        Require(
            Files.Text(RecoveryRegistration.Inspect(id, false)["kind"]) == "absent",
            "deleted registration is absent"
        );
        passed("registration removal is observable after fixture cleanup");
    }

    [SupportedOSPlatform("windows")]
    static void VerifyLink(RegistryKey hive, Guid targetId, RegistryKey target)
    {
        var linkId = Guid.NewGuid();
        string linkPath = RecoveryRegistration.KeyPath(linkId);
        // A native link is necessary here: an ordinary key with a REG_LINK value
        // does not test whether RegOpenKeyEx actually follows the destination.
        int result = CreateKey(
            hive.Handle,
            linkPath,
            0,
            null,
            2,
            0xf013f,
            IntPtr.Zero,
            out var link,
            out uint disposition
        );
        using (link)
        {
            Require(result == 0 && disposition == 1, "create owned registry link");
            try
            {
                string destination =
                    @"\Registry\User\"
                    + WindowsIdentity.GetCurrent().User!.Value
                    + "\\"
                    + RecoveryRegistration.KeyPath(targetId);
                byte[] data = Encoding.Unicode.GetBytes(destination);
                Require(
                    SetValue(link, "SymbolicLinkValue", 0, 6, data, (uint)data.Length) == 0,
                    "set owned registry link target"
                );
                using (var followed = hive.OpenSubKey(linkPath))
                    Require(
                        followed?.GetValue("DisplayName")?.ToString()
                            == target.GetValue("DisplayName")?.ToString(),
                        "fixture link must resolve to its target"
                    );
                var before = RecoveryRegistration.Inspect(targetId, false);
                Reject<IOException>(() => RecoveryRegistration.Inspect(linkId, false));
                Require(
                    JsonNode.DeepEquals(before, RecoveryRegistration.Inspect(targetId, false)),
                    "rejected link must leave target intact"
                );
            }
            finally
            {
                // Delete the actual link handle, never a path-based operation that
                // could resolve to the target. This is test-only cleanup.
                Require(DeleteKey(link) == 0, "delete owned registry link");
            }
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", CharSet = CharSet.Unicode)]
    static extern int CreateKey(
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

    [DllImport("ntdll.dll", EntryPoint = "NtDeleteKey")]
    static extern int DeleteKey(SafeRegistryHandle key);

    [StructLayout(LayoutKind.Sequential)]
    struct NativeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [SupportedOSPlatform("windows")]
    static void SetUnterminated(RegistryKey key, string name, byte[] bytes)
    {
        // Bypass RegSetValueEx string normalization to create an actual malformed
        // stored value. Production capture must preserve it rather than repairing it.
        var nativeName = new NativeString
        {
            Length = checked((ushort)(2 * name.Length)),
            MaximumLength = checked((ushort)(2 * name.Length + 2)),
            Buffer = Marshal.StringToHGlobalUni(name),
        };
        try
        {
            Require(
                SetNativeValue(key.Handle, ref nativeName, 0, 1, bytes, (uint)bytes.Length) == 0,
                "write exact unterminated fixture bytes"
            );
        }
        finally
        {
            Marshal.FreeHGlobal(nativeName.Buffer);
        }
    }

    [DllImport("ntdll.dll", EntryPoint = "NtSetValueKey")]
    static extern int SetNativeValue(
        SafeRegistryHandle key,
        ref NativeString name,
        uint titleIndex,
        uint type,
        byte[] data,
        uint length
    );

    [SupportedOSPlatform("windows")]
    static void SetAcl(RegistryKey key)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        var acl = key.GetAccessControl(
            AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access
        );
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(user);
        acl.SetAccessRule(
            new RegistryAccessRule(user, RegistryRights.FullControl, AccessControlType.Allow)
        );
        key.SetAccessControl(acl);
    }

    [SupportedOSPlatform("windows")]
    static void Set(RegistryKey key, string name, uint type, byte[] bytes) =>
        Require(
            SetValue(key.Handle, name, 0, type, bytes, (uint)bytes.Length) == 0,
            "write owned fixture value"
        );

    [DllImport("advapi32.dll", EntryPoint = "RegSetValueExW", CharSet = CharSet.Unicode)]
    static extern int SetValue(
        SafeRegistryHandle key,
        string name,
        uint reserved,
        uint type,
        byte[] data,
        uint length
    );
}
