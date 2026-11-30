using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class MaintenanceEntryTests
{
    static void Capacity()
    {
        static JsonObject Text(string text) =>
            new()
            {
                ["type"] = 1U,
                ["data"] = Convert.ToBase64String(Encoding.Unicode.GetBytes(text + "\0")),
            };
        string root = Path.Combine(Path.GetTempPath(), "publication-capacity");
        var values = new JsonObject
        {
            ["InstallLocation"] = Text(root),
            ["UninstallString"] = Text(
                "\"" + Installation.EnginePath(root) + "\" --start-uninstaller"
            ),
        };
        for (int i = 2; i < RecoveryRegistration.ValueCountLimit - 3; i++)
            values["Other" + i] = "preserve";
        var record = new JsonObject { ["kind"] = "key", ["values"] = values };
        var original = record.DeepClone();
        MaintenanceRegistration.RequireCapacity(root, record); // Three new names exactly fit.
        if (!JsonNode.DeepEquals(record, original))
            throw new IOException("Capacity preflight modified registration values");
        values["OneTooMany"] = "preserve";
        bool rejected = false;
        try
        {
            MaintenanceRegistration.RequireCapacity(root, record);
        }
        catch (IOException)
        {
            rejected = true;
        }
        if (!rejected)
            throw new IOException("Publication could exceed the registry capture limit");
        values.Remove("OneTooMany");
        foreach (var name in new[] { "modifypath", "DISPLAYICON", "noModify" })
            values[name] = "existing";
        MaintenanceRegistration.RequireCapacity(root, record); // Existing case aliases consume no new slot.
        MaintenanceRegistration.RequireCapacity(root, new JsonObject { ["kind"] = "absent" });
        string longRoot = root + new string('r', 26000);
        values["InstallLocation"] = Text(longRoot);
        values["UninstallString"] = Text(
            "\"" + Installation.EnginePath(longRoot) + "\" --start-uninstaller"
        );
        QtRegistration.VerifyOwner(longRoot, record); // Qt's shorter command still fits.
        rejected = false;
        try
        {
            MaintenanceRegistration.RequireCapacity(longRoot, record);
        }
        catch (IOException)
        {
            rejected = true;
        }
        if (!rejected)
            throw new IOException("Public command exceeded recovery's ownership string limit");
    }

    public static void Run()
    {
        Capacity();
        string root = Path.Combine(Path.GetTempPath(), "WPILib maintenance spaces");
        foreach (var action in new[] { "modify", "uninstall" })
        {
            var request = Request.Parse(["--maintenance-action", action, "--root", root]);
            if (
                request.Command is not null
                || request.MaintenanceAction != action
                || request.AcceptLicenses
            )
                throw new IOException("Maintenance entry implied CLI execution or consent");
        }
        List<string[]> invalid =
        [
            ["--maintenance-action", "uninstall"],
            ["--maintenance-action", "uninstall", "--root", "relative"],
            ["--maintenance-action", "unknown", "--root", root],
        ];
        foreach (
            var extra in new string[][]
            {
                ["--command", "uninstall"],
                ["--operation", "uninstall"],
                ["--accept-licenses"],
                ["--confirm-recovery"],
                ["--confirm-cache-cleanup"],
                ["--expected-plan", "hash"],
                ["--online"],
                ["--cached"],
                ["--bundle", "file.zip"],
                ["--asset", "file.zip"],
                ["--package", "id"],
                ["--profile", "cpp"],
                ["--ui-test-command", "uninstall"],
                ["--maintenance-action", "modify"],
            }
        )
            invalid.Add(["--maintenance-action", "uninstall", "--root", root, .. extra]);
        foreach (var args in invalid)
        {
            try
            {
                Request.Parse(args);
            }
            catch (IOException)
            {
                continue;
            }
            throw new IOException("Maintenance entry accepted conflicting operation arguments");
        }
        if (!MaintenanceRegistration.Command(root + "\\", "uninstall").EndsWith("\\\\\""))
            throw new IOException("Windows root trailing backslash was not quoted");
        Console.WriteLine(
            "Passed public maintenance entry routing and consent isolation contracts"
        );
    }
}
