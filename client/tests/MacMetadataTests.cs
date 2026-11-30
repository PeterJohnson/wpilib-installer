using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class MacMetadataTests
{
    internal const string Attribute = "com.apple.cs.CodeDirectory";
    internal static readonly byte[] Value = Encoding.UTF8.GetBytes("synthetic signature metadata");

    internal static JsonObject Attributes() =>
        new()
        {
            [Attribute] = new JsonObject
            {
                ["size"] = (long)Value.Length,
                ["sha256"] = Storage.Hash(Value),
            },
        };

    internal static void Set(string path, string name, byte[] value)
    {
        if (SetXattr(path, name, value, (nuint)value.Length, 0, 1) != 0)
        {
            throw new IOException(
                "Could not create test attribute: " + Marshal.GetLastPInvokeError()
            );
        }
    }

    internal static void Remove(string path, string name)
    {
        if (RemoveXattr(path, name, 1) != 0)
        {
            throw new IOException(
                "Could not remove test attribute: " + Marshal.GetLastPInvokeError()
            );
        }
    }

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }
        throw new IOException("Invalid macOS payload metadata was accepted");
    }

    public static void Run()
    {
        MacMetadata.ValidateAttributes(Attributes());
        foreach (
            var name in new[]
            {
                "user.other",
                "com.apple.cs.bad\0name",
                "com.apple.cs.bad\nname",
                "com.apple.cs." + new string('a', 128),
            }
        )
        {
            var attributes = new JsonObject { [name] = Attributes()[Attribute]!.DeepClone() };
            Reject(() => MacMetadata.ValidateAttributes(attributes));
        }
        foreach (
            var replacement in new JsonNode?[] { null, new JsonArray(), JsonValue.Create("text") }
        )
        {
            Reject(() => MacMetadata.ValidateAttributes(replacement));
        }
        foreach (var size in new[] { -1L, 1024 * 1024 + 1L })
        {
            var attributes = Attributes();
            attributes[Attribute]!["size"] = size;
            Reject(() => MacMetadata.ValidateAttributes(attributes));
        }
        foreach (var hash in new[] { new string('A', 64), new string('0', 63), "unknown" })
        {
            var attributes = Attributes();
            attributes[Attribute]!["sha256"] = hash;
            Reject(() => MacMetadata.ValidateAttributes(attributes));
        }
        var record = new JsonObject { ["type"] = "file", ["xattrs"] = Attributes() };
        var package = new JsonObject
        {
            ["id"] = "org.example.metadata",
            ["version"] = "1.0.0",
            ["dependencies"] = new JsonObject(),
            ["owned_files"] = new JsonArray("payload.txt"),
            ["file_records"] = new JsonObject { ["payload.txt"] = record.DeepClone() },
        };
        var plan = new JsonObject { ["org.example.metadata"] = package };
        package["file_records"]!["payload.txt"]!["xattrs"]![Attribute]!["size"] = -1L;
        Reject(() => Bundle.ValidatePlan(plan));
        package["file_records"]!["payload.txt"] = record.DeepClone();
        Reject(() =>
            MacMetadata.ValidateRecord(
                new JsonObject { ["type"] = "symlink", ["xattrs"] = Attributes() }
            )
        );
        Reject(() =>
            MacMetadata.ValidateRecord(new JsonObject { ["type"] = "file", ["xattrs"] = null })
        );
        MacMetadata.ValidateRecord(new JsonObject { ["type"] = "file" });
        MacMetadata.ValidateRecord(
            new JsonObject { ["type"] = "file", ["xattrs"] = new JsonObject() }
        );
        if (!OperatingSystem.IsMacOS())
        {
            Reject(() => MacMetadata.ValidateRecord(record));
            Reject(() => Bundle.ValidatePlan(plan));
            Console.WriteLine(
                "Passed macOS metadata validation and foreign-platform rejection contracts"
            );
            return;
        }
        Bundle.ValidatePlan(plan);
        if (MacMetadata.StorageBytes(record) != Value.Length + 4096)
        {
            throw new IOException("Storage estimate omitted signed macOS metadata");
        }
        using var work = new Workspace();
        var path = Path.Combine(work.Path, "signature-測試.txt");
        File.WriteAllText(path, "payload");
        Reject(() => MacMetadata.Verify(path, record));
        Set(path, Attribute, Value);
        MacMetadata.Verify(path, record);
        Set(path, "org.example.unrelated", Encoding.UTF8.GetBytes("not publisher metadata"));
        MacMetadata.Verify(path, record);
        var changed = (byte[])Value.Clone();
        changed[0] ^= 1;
        Set(path, Attribute, changed);
        Reject(() => MacMetadata.Verify(path, record));
        Set(path, Attribute, [1]);
        Reject(() => MacMetadata.Verify(path, record));
        Set(path, Attribute, Value.Concat(new byte[] { 1 }).ToArray());
        Reject(() => MacMetadata.Verify(path, record));
        Remove(path, Attribute);
        Reject(() => MacMetadata.Verify(path, record));
        Set(path, Attribute, []);
        record["xattrs"]![Attribute]!["size"] = 0L;
        record["xattrs"]![Attribute]!["sha256"] = Storage.Hash([]);
        MacMetadata.Verify(path, record);
        var link = Path.Combine(work.Path, "link");
        File.CreateSymbolicLink(link, path);
        Reject(() => MacMetadata.Verify(link, record));
        Console.WriteLine(
            "Passed native macOS attribute reads, empty values, missing/modified bytes, unrelated attributes and link rejection contracts"
        );
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setxattr", SetLastError = true)]
    static extern int SetXattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        nuint size,
        uint position,
        int options
    );

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "removexattr", SetLastError = true)]
    static extern int RemoveXattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int options
    );
}
