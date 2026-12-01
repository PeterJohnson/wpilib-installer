using System.Diagnostics;
using System.Text.Json.Nodes;
using Wpilib.Installer;

static class RunningApplicationsTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("wpilib-running-app-").FullName;
        Process? process = null;
        try
        {
            string name = OperatingSystem.IsWindows() ? "cmd.exe" : "sleep";
            string source = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.SystemDirectory, "cmd.exe")
                : "/bin/sleep";
            string executable = Path.Combine(root, name);
            File.Copy(source, executable);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    executable,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            }
            var packages = new JsonObject
            {
                ["tool"] = new JsonObject
                {
                    ["version"] = "1.0.0",
                    ["file_records"] = new JsonObject
                    {
                        [name] = new JsonObject { ["type"] = "file", ["executable"] = true },
                    },
                },
                ["org.wpilib.vscode"] = new JsonObject
                {
                    ["file_records"] = new JsonObject
                    {
                        ["editor"] = new JsonObject { ["type"] = "file", ["executable"] = true },
                    },
                },
            };
            if (
                !RunningApplications
                    .Executables(packages, ["org.wpilib.vscode.cpp"])
                    .Contains("editor")
            )
            {
                throw new Exception("Extension changes must also check the editor process");
            }
            RunningApplications.RequireClosed(root, packages, ["tool"]);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                CreateNoWindow = true,
            };
            foreach (
                string argument in OperatingSystem.IsWindows()
                    ? new[] { "/d", "/q", "/k" }
                    : new[] { "30" }
            )
            {
                start.ArgumentList.Add(argument);
            }
            process = Process.Start(start) ?? throw new Exception("Could not start test process");
            Thread.Sleep(100);
            if (process.HasExited)
            {
                throw new Exception("Test process exited prematurely");
            }
            RunningApplications.RequireClosed(root, packages, ["unrelated"]);
            RunningApplications.RequireClosed(
                root,
                packages,
                packages.DeepClone().AsObject(),
                ["tool"]
            );
            var removed = packages.DeepClone().AsObject();
            removed.Remove("tool");
            var upgraded = packages.DeepClone().AsObject();
            upgraded["tool"]!["version"] = "2.0.0";
            foreach (var after in new[] { removed, upgraded })
            {
                try
                {
                    RunningApplications.RequireClosed(root, packages, after, ["tool"]);
                    throw new Exception("Changing a running package was permitted");
                }
                catch (IOException error)
                    when (error.Message.Contains("Close running installed applications")) { }
            }
            if (process.HasExited)
            {
                throw new Exception("The preflight terminated a user application");
            }
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(5000))
            {
                throw new Exception("Test process did not exit");
            }
            RunningApplications.RequireClosed(root, packages, ["tool"]);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                process.Dispose();
            }
            Directory.Delete(root, true);
        }
        Console.WriteLine("Passed running-application package preflight contracts");
    }
}
