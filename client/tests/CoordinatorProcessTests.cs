using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class CoordinatorProcessTests
{
    const string CredentialVariable = "WPILIB_COORDINATOR_FIXTURE_PASSWORD";

    static ProcessStartInfo Self(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
        {
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tests.dll"));
        }
        start.ArgumentList.Add("--coordinator-process");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    static async Task Until(Func<bool> ready, string message, int seconds = 20)
    {
        var timeout = Stopwatch.StartNew();
        while (!ready())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                throw new IOException(message);
            }
            await Task.Delay(25);
        }
    }

    static bool Available(string root)
    {
        try
        {
            using var lease = new InstallationLease(root);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static async Task<int> Probe(string[] args)
    {
        var role = args[1];
        var phase = args[2];
        var root = args[3];
        File.WriteAllText(root + "." + role + "-entered", "entered");
        Installation.Resource = _ => new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        if (role == "worker")
        {
            try
            {
                return await Coordinator.RunWorker(
                    async (request, log, control) =>
                    {
                        if (
                            Environment.GetEnvironmentVariable(CredentialVariable) is not null
                            || NetworkTransport.ExportForCoordinator().Password
                                != "fixture-session-secret"
                        )
                        {
                            throw new IOException(
                                "Coordinator credentials were not transferred privately"
                            );
                        }
                        using var lease = new InstallationLease(request.Root);
                        File.WriteAllText(root + ".prepared", "prepared");
                        try
                        {
                            if (phase == "prepare")
                            {
                                await Task.Delay(TimeSpan.FromSeconds(20), control.Token);
                                throw new IOException(
                                    "Preparation was not cancelled after frontend death"
                                );
                            }
                            control.BeginApply();
                            File.WriteAllText(root + ".applying", "applying");
                            await Until(
                                () => File.Exists(root + ".release"),
                                "Fixture operation was not released"
                            );
                            if (control.Token.IsCancellationRequested)
                            {
                                throw new IOException(
                                    "Frontend death cancelled an authorized operation"
                                );
                            }
                            File.WriteAllText(root + ".complete", "committed");
                            return new JsonObject { ["status"] = "ok" };
                        }
                        catch (OperationCanceledException)
                        {
                            File.WriteAllText(root + ".cancelled", "cancelled");
                            throw;
                        }
                    }
                );
            }
            finally
            {
                File.WriteAllText(root + ".worker-finished", "finished");
            }
        }
        Coordinator.LaunchApplication = () => Self("worker", phase, root);
        Environment.SetEnvironmentVariable(CredentialVariable, "fixture-session-secret");
        NetworkTransport.Initialize(
            Path.Combine(Path.GetDirectoryName(root)!, "missing-network.json"),
            "fixture-user",
            CredentialVariable
        );
        File.WriteAllText(root + ".parent-network-ready", "ready");
        await Coordinator.Execute(
            new Request
            {
                Command = "install",
                Root = root,
                AcceptLicenses = true,
                ExpectedPlan = "reviewed-plan",
            },
            _ => { }
        );
        return 0;
    }

    public static async Task Run()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "wpilib-coordinator-process-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var phase in new[] { "prepare", "apply" })
            {
                var root = Path.Combine(directory, phase);
                var start = Self("parent", phase, root);
                if (!OperatingSystem.IsWindows())
                {
                    // Exercise the real startup path with a TMPDIR too long for
                    // a Unix domain socket, as with macOS's per-user temp roots.
                    var temporary = Path.Combine(directory, new string('t', 120));
                    Directory.CreateDirectory(temporary);
                    start.Environment["TMPDIR"] = temporary;
                }
                start.RedirectStandardOutput = true;
                start.RedirectStandardError = true;
                using var parent = Process.Start(start)!;
                var stdout = parent.StandardOutput.ReadToEndAsync();
                var stderr = parent.StandardError.ReadToEndAsync();
                try
                {
                    await Until(
                        () =>
                        {
                            if (parent.HasExited)
                            {
                                var detail = stderr.IsCompletedSuccessfully
                                    ? stderr.Result
                                    : "Diagnostics still draining";
                                detail = detail.Replace(
                                    "fixture-session-secret",
                                    "[redacted]",
                                    StringComparison.Ordinal
                                );
                                throw new IOException(
                                    $"Coordinator frontend exited {parent.ExitCode} during {phase}: {detail[..Math.Min(detail.Length, 4000)]}"
                                );
                            }
                            return File.Exists(
                                root + (phase == "apply" ? ".applying" : ".prepared")
                            );
                        },
                        "Coordinator did not reach the requested phase: " + phase,
                        // The real startup contract allows 60 seconds. Let it
                        // report its own timeout before terminating this fixture.
                        seconds: 75
                    );
                    if (Available(root))
                    {
                        throw new IOException("Coordinator did not hold the installation lease");
                    }
                    // Kill only the directly started frontend. The coordinator
                    // must finish independently; cleanup never trusts a saved PID.
                    parent.Kill();
                    await parent.WaitForExitAsync();
                    if (phase == "apply" && Available(root))
                    {
                        throw new IOException("Frontend death released the coordinator lease");
                    }
                    File.WriteAllText(root + ".release", "release");
                    await Until(
                        () => File.Exists(root + ".worker-finished") && Available(root),
                        "Coordinator did not finish and release its lease"
                    );
                    if (
                        File.Exists(root + ".complete") != (phase == "apply")
                        || File.Exists(root + ".cancelled") != (phase == "prepare")
                    )
                    {
                        throw new IOException(
                            "Frontend termination crossed the wrong mutation boundary"
                        );
                    }
                    if (
                        (await stdout).Contains("fixture-session-secret", StringComparison.Ordinal)
                        || (await stderr).Contains(
                            "fixture-session-secret",
                            StringComparison.Ordinal
                        )
                    )
                    {
                        throw new IOException("Session credentials escaped into process output");
                    }
                }
                catch (Exception error)
                {
                    // Preserve startup stages before removing the fixture. The
                    // markers distinguish runtime startup from coordinator work.
                    if (!parent.HasExited)
                    {
                        parent.Kill();
                        await parent.WaitForExitAsync();
                    }
                    string detail;
                    try
                    {
                        detail = await stderr.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (TimeoutException)
                    {
                        detail = "Frontend diagnostics did not close";
                    }
                    detail = detail.Replace(
                        "fixture-session-secret",
                        "[redacted]",
                        StringComparison.Ordinal
                    );
                    var stages = new[]
                    {
                        "parent-entered",
                        "parent-network-ready",
                        "worker-entered",
                        "prepared",
                        "applying",
                        "worker-finished",
                    };
                    var observed = string.Join(
                        ", ",
                        stages.Select(stage => stage + "=" + File.Exists(root + "." + stage))
                    );
                    throw new IOException(
                        $"Coordinator fixture {phase}: {observed}; stderr: {detail[..Math.Min(detail.Length, 4000)]}",
                        error
                    );
                }
                finally
                {
                    File.WriteAllText(root + ".release", "release");
                    if (!parent.HasExited)
                    {
                        parent.Kill();
                        await parent.WaitForExitAsync();
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
        Console.WriteLine(
            "Passed private coordinator lifetime after actual frontend termination before and after apply"
        );
    }
}
