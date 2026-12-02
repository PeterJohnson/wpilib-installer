using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class ToolIntegrationTests
{
    internal static void Run()
    {
        using var work = new Workspace();
        string root = Path.Combine(work.Path, "tools with spaces % and é");
        var packages = new JsonObject();
        foreach (string name in ToolIntegration.Names)
        {
            string relative = ToolIntegration.Executable(name);
            string file = Path.GetFullPath(Path.Combine(root, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "owned executable " + name);
            packages["org.wpilib." + name] = new JsonObject
            {
                ["file_records"] = new JsonObject
                {
                    [relative] = new JsonObject
                    {
                        ["type"] = "file",
                        ["size"] = new FileInfo(file).Length,
                        ["sha256"] = Files.Hash(file),
                        ["executable"] = false,
                    },
                },
            };
            string profile = Path.Combine(work.Path, "profile " + name);
            var start = ToolIntegration.Prepare(root, packages, name, profile);
            Require(
                start.FileName == file
                    && start.WorkingDirectory == profile
                    && start.StartDetached
                    && (!OperatingSystem.IsWindows() || start.InheritedHandles is { Count: 0 })
                    && !start.UseShellExecute,
                "Tool launch contract changed"
            );
            var expected =
                name is "elastic" or "advantagescope" ? Array.Empty<string>()
                : name == "datalogtool" ? new[] { "--save-dir", profile }
                : new[] { profile };
            Require(start.ArgumentList.SequenceEqual(expected), "Tool settings arguments changed");
            Require(
                !start.Environment.ContainsKey("LD_LIBRARY_PATH")
                    && !start.Environment.ContainsKey("WPILIB_MANAGER_APPLICATION")
                    && !start.Environment.ContainsKey("QT_QPA_PLATFORM"),
                "Private manager environment escaped"
            );
            string userFile = Path.Combine(profile, "user.json");
            File.WriteAllText(userFile, "user settings");
            ToolIntegration.Prepare(root, packages, name, profile);
            Require(File.ReadAllText(userFile) == "user settings", "User settings changed");
            File.WriteAllText(file, "modified executable");
            Reject(() => ToolIntegration.Prepare(root, packages, name, profile));
        }
        Reject(() => ToolIntegration.Prepare(root, packages, "../glass", work.Path));
        Reject(() => ToolIntegration.Prepare(root, new JsonObject(), "glass", work.Path));
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(
                Path.Combine(root, ToolIntegration.Executable("glass")),
                "owned executable glass"
            );
            string link = Path.Combine(work.Path, "profile-link");
            Directory.CreateSymbolicLink(link, work.Path);
            Reject(() => ToolIntegration.Prepare(root, packages, "glass", link));
        }
    }

    static void Require(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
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
        throw new Exception("Unsafe tool launch accepted");
    }
}
