using System.Diagnostics;
using System.Text.Json.Nodes;
using Wpilib.Installer;

static class RunningApplicationsTests
{
    public static void Run()
    {
        if (
            !GradleDaemons.Approved(
                " PID STATUS INFO\n 42 IDLE daemon\n 43 STOPPED gone",
                new HashSet<int> { 42 }
            )
            || GradleDaemons.Approved(" 42 IDLE daemon\n 44 BUSY foreign", new HashSet<int> { 42 })
            || GradleDaemons.Approved("No Gradle daemons are running.", new HashSet<int> { 42 })
        )
            throw new Exception("Gradle daemon consent scope changed");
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
            var handoff = new ManagerRestartRequest(
                root,
                new string('a', 64),
                process.Id,
                RunningApplications.StartIdentity(process)
            );
            using var handoffCancellation = new CancellationTokenSource();
            var cancelledWait = ManagerHandoff.WaitForPrevious(handoff, handoffCancellation.Token);
            if (cancelledWait.IsCompleted)
            {
                throw new Exception("Manager handoff did not wait for the original live process");
            }
            handoffCancellation.Cancel();
            try
            {
                cancelledWait.GetAwaiter().GetResult();
                throw new Exception("Manager handoff ignored cancellation");
            }
            catch (OperationCanceledException) { }
            if (process.HasExited)
            {
                throw new Exception("Cancelling manager handoff terminated the previous process");
            }
            ManagerHandoff
                .WaitForPrevious(
                    handoff with
                    {
                        ProcessIdentity = "different-process-start",
                    },
                    CancellationToken.None
                )
                .GetAwaiter()
                .GetResult();
            var completedWait = ManagerHandoff.WaitForPrevious(handoff, CancellationToken.None);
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
            var running = RunningApplications.Describe(root, packages, removed, ["tool"]);
            if (running.Count != 1 || running[0]!["pid"]!.GetValue<int>() != process.Id)
            {
                throw new Exception(
                    "Running application review did not identify the owned process"
                );
            }
            if (!OperatingSystem.IsWindows())
            {
                string alias = root + "-alias";
                Directory.CreateSymbolicLink(alias, root);
                try
                {
                    var aliased = RunningApplications.Describe(alias, packages, removed, ["tool"]);
                    if (aliased.Count != 1 || aliased[0]!["pid"]!.GetValue<int>() != process.Id)
                    {
                        throw new Exception("A parent directory alias hid the running application");
                    }
                }
                finally
                {
                    Directory.Delete(alias);
                }
            }
            string inventory = Path.Combine(root, "inventory.json");
            File.WriteAllBytes(inventory, Archive.Canonical(packages));
            var inspect = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
            };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            {
                inspect.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tests.dll"));
            }
            foreach (
                string argument in new[] { "--running-application-description", root, inventory }
            )
            {
                inspect.ArgumentList.Add(argument);
            }
            using (var child = Process.Start(inspect)!)
            {
                string output = child.StandardOutput.ReadToEnd();
                if (!child.WaitForExit(5000) || child.ExitCode != 0)
                {
                    throw new Exception("Cross-process identity probe failed");
                }
                var observed = JsonNode.Parse(output)!.AsArray();
                if (
                    observed.Count != 1
                    || Files.Text(observed[0]!["token"]) != Files.Text(running[0]!["token"])
                )
                {
                    throw new Exception(
                        "Application shutdown identity changed across the coordinator handoff"
                    );
                }
            }
            try
            {
                RunningApplications
                    .CloseApproved(
                        root,
                        packages,
                        removed,
                        ["tool"],
                        [new string('0', 64)],
                        _ => { },
                        CancellationToken.None
                    )
                    .GetAwaiter()
                    .GetResult();
                throw new Exception("Stale shutdown approval accepted");
            }
            catch (IOException) { }
            if (process.HasExited)
            {
                throw new Exception("Unapproved process was closed");
            }
            if (!OperatingSystem.IsWindows())
            {
                RunningApplications
                    .CloseApproved(
                        root,
                        packages,
                        removed,
                        ["tool"],
                        [Files.Text(running[0]!["token"])],
                        _ => { },
                        CancellationToken.None
                    )
                    .GetAwaiter()
                    .GetResult();
                if (!process.HasExited)
                {
                    throw new Exception("Approved application did not close");
                }
            }
            else
            {
                // This fixture has no GUI window. Windows native acceptance uses
                // the actual Glass window to exercise WM_CLOSE and continued removal.
                process.Kill(entireProcessTree: true);
            }
            if (!process.WaitForExit(5000))
            {
                throw new Exception("Test process did not exit");
            }
            completedWait.GetAwaiter().GetResult();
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
