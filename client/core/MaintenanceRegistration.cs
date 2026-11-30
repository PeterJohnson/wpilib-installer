using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Wpilib.Installer;

// Publishes a fixed set of manager entry points, not arbitrary journal-supplied
// registry writes. Recovery permits only exact prefixes of this sequence while
// retaining every other value and the key's owner/group/DACL byte-for-byte.
internal static class MaintenanceRegistration
{
    static readonly string[] Names = ["UninstallString", "ModifyPath", "DisplayIcon", "NoModify"];

    // Windows argv quoting, including trailing backslashes in a root argument.
    static string Quote(string value)
    {
        Archive.Require(!value.Contains('\0') && !value.Contains('"'), "Invalid maintenance path");
        int trailing = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value + new string('\\', trailing) + "\"";
    }

    internal static string Command(string root, string action)
    {
        Archive.Require(action is "modify" or "uninstall", "Invalid maintenance action");
        return Quote(Installation.AppPath(root))
            + " --maintenance-action "
            + action
            + " --root "
            + Quote(root);
    }

    static JsonObject Value(string root, string name) =>
        new()
        {
            ["type"] = name == "NoModify" ? 4U : 1U,
            ["data"] = Convert.ToBase64String(
                name == "NoModify"
                    ? new byte[4]
                    : Encoding.Unicode.GetBytes(
                        (
                            name switch
                            {
                                "UninstallString" => Command(root, "uninstall"),
                                "ModifyPath" => Command(root, "modify"),
                                "DisplayIcon" => Quote(Installation.AppPath(root)),
                                _ => throw new IOException(
                                    "Unsupported maintenance registration value"
                                ),
                            }
                        ) + "\0"
                    )
            ),
        };

    static string ValueName(JsonObject record, string name) =>
        record["values"]!
            .AsObject()
            .Select(v => v.Key)
            .SingleOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
        ?? name;

    internal static void RequireCapacity(string root, JsonObject record)
    {
        if (Files.Text(record["kind"]) == "absent")
            return;
        // Reserve every missing publication value before Qt or the registry
        // writer starts. Otherwise a valid 1024-value preimage could become
        // unreadable by recovery halfway through adding these fixed entries.
        var projected = record.DeepClone().AsObject();
        foreach (string name in Names)
            projected["values"]![ValueName(projected, name)] = Value(root, name);
        Archive.Require(
            projected["values"]!.AsObject().Count <= RecoveryRegistration.ValueCountLimit,
            "Windows registration has no room for the public maintenance entries"
        );
        // The public command repeats the root in its executable and argument.
        // Verify its bounded string representation before replacing Qt's shorter
        // command, using exactly the ownership checks recovery will later apply.
        QtRegistration.VerifyOwner(root, projected);
    }

    internal static int VerifyProgress(string root, JsonNode? completed, JsonNode? current)
    {
        if (completed is null)
        {
            Archive.Require(current is null, "Unexpected maintenance registration");
            return 0;
        }
        QtRegistration.Validate(root, completed, fresh: false);
        var expected = completed.DeepClone().AsObject();
        if (Files.Text(expected["kind"]) == "absent")
        {
            Archive.Require(JsonNode.DeepEquals(expected, current), "Missing registration changed");
            return 0; // Do not recreate a missing legacy registration.
        }
        int progress = JsonNode.DeepEquals(expected, current) ? 0 : -1;
        for (int i = 0; i < Names.Length; i++)
        {
            expected["values"]![ValueName(expected, Names[i])] = Value(root, Names[i]);
            if (JsonNode.DeepEquals(expected, current))
                progress = i + 1;
        }
        Archive.Require(progress >= 0, "Windows registration changed after Qt completed");
        return progress;
    }

    internal static void Publish(string root, JsonNode? completed, Action<string> checkpoint)
    {
        if (completed is null)
        {
            Archive.Require(!OperatingSystem.IsWindows(), "Missing Windows registration receipt");
            return;
        }
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Maintenance registration is Windows-only");
        var identity = QtRegistration.RecordIdentity(completed.AsObject());
        Archive.Require(
            identity == QtRegistration.SavedIdentity(root),
            "Registration identity changed"
        );
        var current = RecoveryRegistration.Inspect(identity.ProductId, identity.AllUsers);
        int progress = VerifyProgress(root, completed, current);
        if (Files.Text(current["kind"]) == "absent")
            return;
        using var hive = new SafeRegistryHandle(
            new IntPtr(identity.AllUsers ? unchecked((int)0x80000002) : unchecked((int)0x80000001)),
            false
        );
        // OPEN_LINK, QUERY_VALUE | SET_VALUE | READ_CONTROL | WOW64_64KEY.
        Check(
            OpenKey(hive, RecoveryRegistration.KeyPath(identity.ProductId), 8, 0x20103, out var key)
        );
        using (key)
        {
            Archive.Require(
                JsonNode.DeepEquals(current, RecoveryRegistration.CaptureKey(key, current).Record),
                "Registration changed before publication"
            );
            for (int i = progress; i < Names.Length; i++)
            {
                Archive.Require(
                    JsonNode.DeepEquals(
                        current,
                        RecoveryRegistration.CaptureKey(key, current).Record
                    ),
                    "Registration changed before value publication"
                );
                string name = ValueName(current, Names[i]);
                var value = Value(root, Names[i]);
                var data = Convert.FromBase64String(Files.Text(value["data"]));
                Check(
                    SetValue(key, name, 0, value["type"]!.GetValue<uint>(), data, (uint)data.Length)
                );
                current["values"]![name] = value;
                Archive.Require(
                    JsonNode.DeepEquals(
                        current,
                        RecoveryRegistration.CaptureKey(key, current).Record
                    ),
                    "Registration changed during publication"
                );
                checkpoint("registration-" + Names[i]);
            }
            // A completed state file must not precede durable OS entry points.
            // Flush also covers recovery after the last value but before the barrier.
            Check(FlushKey(key));
        }
        Archive.Require(
            JsonNode.DeepEquals(
                current,
                RecoveryRegistration.Inspect(identity.ProductId, identity.AllUsers)
            ),
            "Registration replaced during publication"
        );
        checkpoint("registration-saved");
    }

    static void Check(int result)
    {
        if (result != 0)
            throw new IOException(
                "Could not publish Windows maintenance entry",
                new Win32Exception(result)
            );
    }

    [DllImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", CharSet = CharSet.Unicode)]
    static extern int OpenKey(
        SafeRegistryHandle hive,
        string path,
        uint options,
        uint access,
        out SafeRegistryHandle key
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

    [DllImport("advapi32.dll", EntryPoint = "RegFlushKey")]
    static extern int FlushKey(SafeRegistryHandle key);
}
