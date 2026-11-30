using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Binds Qt's external Windows registration to the same installation as the file
// journal. No registry write/delete operation is exposed by this class.
internal static class QtRegistration
{
    static readonly UnicodeEncoding StrictUtf16 = new(false, false, true);

    internal readonly record struct Identity(Guid ProductId, bool AllUsers);

    internal static Identity SavedIdentity(string root)
    {
        var values = QtSavedVariables.Read(RecoveryFiles.Under(root, ".wpilib-engine.ini"));
        values.TryGetValue("ProductUUID", out string? value);
        Guid productId = ProductId(value);
        values.TryGetValue("AllUsers", out string? scope);
        Archive.Require(
            scope is null or "" or "false" or "true",
            "Unsupported Qt registration scope"
        );
        return new(productId, scope == "true");
    }

    internal static Identity RecordIdentity(JsonObject record)
    {
        Archive.Require(
            record["view"]?.GetValue<int>() == 64 && Files.Text(record["hive"]) is "HKCU" or "HKLM",
            "Invalid saved registration identity"
        );
        return new(
            ProductId(Files.Text(record["product_uuid"])),
            Files.Text(record["hive"]) == "HKLM"
        );
    }

    static Guid ProductId(string? value)
    {
        // Guid parsing trims whitespace, but Qt uses the spelling literally as
        // a registry key. Reject aliases that could name a different native key.
        Archive.Require(
            value is not null
                && Guid.TryParseExact(value, "B", out var id)
                && id != Guid.Empty
                && string.Equals(value, id.ToString("B"), StringComparison.OrdinalIgnoreCase),
            "Qt maintenance registration identity is missing or invalid"
        );
        return Guid.ParseExact(value!, "B");
    }

    internal static void Validate(string root, JsonNode? record, bool fresh)
    {
        if (!OperatingSystem.IsWindows())
        {
            Archive.Require(record is null, "Unexpected registration record on this platform");
            return;
        }
        Archive.Require(record is JsonObject, "Missing Windows registration preimage");
        var value = record!.AsObject();
        _ = RecordIdentity(value);
        string kind = Files.Text(value["kind"]);
        Archive.Require(
            kind == "absent"
                ? value.Count == 4
                : kind == "key"
                    && value.Count == 6
                    && value["values"] is JsonObject
                    && value["security"] is JsonValue,
            "Invalid Windows registration preimage"
        );
        Archive.Require(
            !fresh || kind == "absent",
            "Fresh installation registration already exists"
        );
        if (kind == "key")
        {
            VerifyOwner(root, value);
            MaintenanceRegistration.RequireCapacity(root, value);
        }
    }

    public static JsonObject? Prepare(string root, bool fresh, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        // The identity exists in durable intent before Qt can generate or publish
        // an uninstall key. A collision fails rather than adopting another key.
        var identity = fresh ? new Identity(Guid.NewGuid(), false) : SavedIdentity(root);
        var record = RecoveryRegistration.Inspect(identity.ProductId, identity.AllUsers, token);
        Validate(root, record, fresh);
        return record;
    }

    public static IEnumerable<string> Arguments(JsonNode? record)
    {
        if (record is null)
            return [];
        var identity = RecordIdentity(record.AsObject());
        return
        [
            "ProductUUID=" + identity.ProductId.ToString("B"),
            "AllUsers=" + (identity.AllUsers ? "true" : "false"),
        ];
    }

    public static void VerifyPrepared(string root, bool fresh, JsonNode? before)
    {
        Validate(root, before, fresh);
        if (!OperatingSystem.IsWindows())
            return;
        var identity = RecordIdentity(before!.AsObject());
        if (!fresh)
            Archive.Require(
                identity == SavedIdentity(root),
                "Qt registration identity changed after preparation"
            );
        Archive.Require(
            JsonNode.DeepEquals(
                before,
                RecoveryRegistration.Inspect(identity.ProductId, identity.AllUsers)
            ),
            "Windows registration changed after operation preparation"
        );
    }

    public static JsonObject? Completed(string root, bool fresh, JsonNode? before)
    {
        Validate(root, before, fresh);
        if (!OperatingSystem.IsWindows())
            return null;
        var identity = RecordIdentity(before!.AsObject());
        Archive.Require(
            identity == SavedIdentity(root),
            "Qt saved a different registration identity or scope"
        );
        var record = RecoveryRegistration.Inspect(identity.ProductId, identity.AllUsers);
        // Package removal deliberately retains the manager and Qt maintenance
        // tool. A pre-existing missing registration may stay missing on upgrade,
        // but a fresh successful install must have published its reserved key.
        Archive.Require(
            !(fresh || Files.Text(before["kind"]) == "key") || Files.Text(record["kind"]) == "key",
            "Qt did not retain its required registration"
        );
        Validate(root, record, fresh: false);
        return record;
    }

    internal static void VerifyOwner(string root, JsonObject record)
    {
        string Text(string name)
        {
            var values = record["values"]!.AsObject();
            var matches = values
                .Where(v => string.Equals(v.Key, name, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Archive.Require(
                matches.Length == 1 && matches[0].Value is JsonObject,
                "Missing registration ownership value: " + name
            );
            var value = matches[0].Value!;
            Archive.Require(
                value["type"]?.GetValue<uint>() == 1,
                "Unexpected registration ownership value type"
            );
            string encoded = Files.Text(value["data"]);
            Archive.Require(encoded.Length <= 128 * 1024, "Oversized registration ownership value");
            byte[] bytes = Convert.FromBase64String(encoded);
            Archive.Require(
                bytes.Length >= 2 && bytes.Length % 2 == 0 && bytes[^1] == 0 && bytes[^2] == 0,
                "Invalid registration ownership string"
            );
            string text = StrictUtf16.GetString(bytes, 0, bytes.Length - 2);
            Archive.Require(!text.Contains('\0'), "Ambiguous registration ownership string");
            return text;
        }
        Archive.Require(
            string.Equals(Text("InstallLocation"), root, StringComparison.OrdinalIgnoreCase)
                && (
                    string.Equals(
                        Text("UninstallString"),
                        "\"" + Installation.EnginePath(root) + "\" --start-uninstaller",
                        StringComparison.OrdinalIgnoreCase
                    )
                    || string.Equals(
                        Text("UninstallString"),
                        MaintenanceRegistration.Command(root, "uninstall"),
                        StringComparison.OrdinalIgnoreCase
                    )
                ),
            "Windows registration belongs to a different installation"
        );
    }
}
