using Wpilib.Installer;

internal static class MaintenanceEntryTests
{
    public static void Run()
    {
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
