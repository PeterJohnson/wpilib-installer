using System.Buffers.Binary;
using System.Text;
using Wpilib.Installer;

internal static class QtSavedVariablesTests
{
    public static string Encode(params (string Key, string? Value)[] variables)
    {
        // Test writer for the documented Qt 4.0 stream, independent of the reader.
        using var data = new MemoryStream();
        void Number(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            data.Write(bytes);
        }
        void Text(string? value)
        {
            if (value is null)
            {
                Number(uint.MaxValue);
                return;
            }
            byte[] bytes = Encoding.BigEndianUnicode.GetBytes(value);
            Number((uint)bytes.Length);
            data.Write(bytes);
        }
        Number(28);
        Number((uint)variables.Length);
        foreach (var (key, value) in variables)
        {
            Text(key);
            Number(10);
            Text(value);
        }
        return "[General]\nDefaultRepositories=@Invalid()\nVariables=@Variant("
            + string.Concat(data.ToArray().Select(b => "\\x" + b.ToString("x2")))
            + ")\n";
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
        catch (ArgumentException)
        {
            return;
        }
        throw new IOException("Ambiguous Qt settings were accepted");
    }

    public static void Run(string? actual = null)
    {
        string encoded = Encode(
            ("ProductUUID", "{12345678-1234-1234-1234-123456789abc}"),
            ("AllUsers", "false"),
            ("Unicode", "測試;=,\\\"\n"),
            ("Null", null),
            ("Empty", "")
        );
        var value = QtSavedVariables.Parse(Encoding.UTF8.GetBytes(encoded));
        if (
            value.Count != 5
            || value["AllUsers"] != "false"
            || value["Unicode"] != "測試;=,\\\"\n"
            || value["Null"] is not null
            || value["Empty"] != ""
        )
            throw new IOException("Qt variables did not round trip");
        var quoted = encoded
            .Replace("Variables=@Variant(", "Variables=\"@Variant(")
            .Replace(")\n", ")\"\n");
        // Only Variables is interpreted, so keep the other setting in writer form.
        quoted = quoted.Replace(
            "DefaultRepositories=@Invalid()\"",
            "DefaultRepositories=@Invalid()"
        );
        if (QtSavedVariables.Parse(Encoding.UTF8.GetBytes(quoted))["Unicode"] != value["Unicode"])
            throw new IOException("Quoted Qt variant was not decoded");
        foreach (
            string invalid in new[]
            {
                encoded + "Variables=@Variant()\n",
                encoded.Replace("Variables=", "%56ariables="),
                encoded.Replace("[General]", "[Other]"),
                encoded + "[Other]\nVariables=@Variant()\n",
                encoded.Replace("\\x1c", "\\x08"), // QVariantMap is not IFW's QVariantHash.
                encoded.Replace("\\x0a", "\\x09"), // Unknown nested value type.
                encoded.Replace("\\x1c", "\\x100"),
                encoded.Replace(")\n", "\\x00)\n"),
                encoded[..^3],
                Encode(("same", "one"), ("same", "two")),
            }
        )
            Reject(() => QtSavedVariables.Parse(Encoding.UTF8.GetBytes(invalid)));
        Reject(() => QtSavedVariables.Parse(new byte[1024 * 1024 + 1]));
        if (actual is not null)
        {
            var saved = QtSavedVariables.Read(actual);
            if (saved["ProductName"] != "WPILib Package Engine")
                throw new IOException("Actual Qt maintenance settings were not decoded");
            Console.WriteLine("Passed actual Qt-generated maintenance variables");
        }
        using var work = new Workspace();
        string settings = Path.Combine(work.Path, ".wpilib-engine.ini");
        var id = Guid.NewGuid();
        foreach (string? scope in new string?[] { null, "", "false", "true" })
        {
            File.WriteAllText(
                settings,
                Encode(("ProductUUID", id.ToString("B")), ("AllUsers", scope))
            );
            if (
                QtRegistration.SavedIdentity(work.Path)
                != new QtRegistration.Identity(id, scope == "true")
            )
                throw new IOException("Qt registration scope was not preserved");
        }
        foreach (
            string identity in new[]
            {
                id.ToString("D"),
                " " + id.ToString("B"),
                id.ToString("B") + " ",
                Guid.Empty.ToString("B"),
                "not-a-guid",
            }
        )
        {
            File.WriteAllText(settings, Encode(("ProductUUID", identity)));
            Reject(() => QtRegistration.SavedIdentity(work.Path));
        }
        File.WriteAllText(
            settings,
            Encode(("ProductUUID", id.ToString("B")), ("AllUsers", "TRUE"))
        );
        Reject(() => QtRegistration.SavedIdentity(work.Path));
        Console.WriteLine("Passed bounded Qt variable decoding and ambiguous-input rejection");
    }
}
