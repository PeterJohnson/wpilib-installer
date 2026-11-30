using System.Diagnostics;
using Wpilib.Installer;

internal static class InstallationLeaseTests
{
    static ProcessStartInfo Self(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
        {
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Tests.dll"));
        }

        start.ArgumentList.Add("--installation-lease");
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }

    static async Task Until(Func<bool> ready, string message)
    {
        var timeout = Stopwatch.StartNew();
        while (!ready())
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(15))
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

    // Only the test executable exposes these modes. Workers exit through a private
    // release file, so cleanup never has to kill a process found by a saved PID.
    public static async Task<int> Probe(string[] args)
    {
        var root = args[2];
        if (args[1] == "worker")
        {
            File.WriteAllText(root + ".ready", "ready");
            await Until(() => File.Exists(root + ".release"), "Test worker release timed out");
            return 0;
        }
        if (args[1] == "available")
        {
            return Available(root) ? 0 : 2;
        }

        using var lease = new InstallationLease(root);
        var start =
            args[1] == "qt"
                ? new ProcessStartInfo(args[3])
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
                : Self("worker", root);
        if (args[1] == "qt")
        {
            foreach (var arg in args.Skip(4))
            {
                start.ArgumentList.Add(arg);
            }
        }

        if (args[1] == "qt")
        {
            start.Environment["QT_QPA_PLATFORM"] = "offscreen";
            start.Environment["PATH"] = Path.Combine(Path.GetDirectoryName(root)!, "no-runtimes");
            if (OperatingSystem.IsLinux())
            {
                var runtime = Environment.GetEnvironmentVariable("WPILIB_TEST_QT_RUNTIME")!;
                start.Environment["LD_LIBRARY_PATH"] = Path.Combine(runtime, "lib");
                start.Environment["FONTCONFIG_FILE"] = Path.Combine(runtime, "share/fonts.conf");
                start.Environment["FONTCONFIG_PATH"] = Path.Combine(runtime, "share");
            }
        }
        using var worker = lease.StartWorker(start);
        var stdout = worker.StandardOutput.ReadToEndAsync();
        var stderr = worker.StandardError.ReadToEndAsync();
        // Prove the parent input pipe was not changed by the worker handoff.
        if (args[1] != "qt")
        {
            if (await Console.In.ReadLineAsync() != "parent-input")
            {
                throw new IOException("Worker handoff changed parent standard input");
            }

            File.WriteAllText(root + ".parent-ready", "ready");
        }
        await worker.WaitForExitAsync();
        Console.Write(await stdout);
        Console.Error.Write(await stderr);
        return worker.ExitCode;
    }

    public static async Task Run()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "wpilib-lease-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var abrupt in new[] { false, true })
            {
                var root = Path.Combine(directory, abrupt ? "abrupt" : "normal");
                var start = Self("parent", root);
                start.RedirectStandardInput = true;
                using var parent = Process.Start(start)!;
                try
                {
                    await parent.StandardInput.WriteLineAsync("parent-input");
                    await parent.StandardInput.FlushAsync();
                    await Until(
                        () => File.Exists(root + ".ready") && File.Exists(root + ".parent-ready"),
                        "Worker or parent did not start"
                    );
                    if (Available(root))
                    {
                        throw new IOException(
                            "Concurrent operation acquired a live manager's lease"
                        );
                    }

                    if (abrupt)
                    {
                        // This is our direct child; never use an identifier read
                        // from installation bookkeeping to select a kill target.
                        parent.Kill();
                        await parent.WaitForExitAsync();
                        if (Available(root))
                        {
                            throw new IOException(
                                "Manager death released the active worker's lease"
                            );
                        }
                    }
                    File.WriteAllText(root + ".release", "release");
                    await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    if (!abrupt && parent.ExitCode != 0)
                    {
                        throw new IOException(await parent.StandardError.ReadToEndAsync());
                    }

                    await Until(() => Available(root), "Lease was not released after worker exit");
                }
                finally
                {
                    File.WriteAllText(root + ".release", "release");
                    if (!parent.HasExited)
                    {
                        await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    }
                }
            }

            var failedRoot = Path.Combine(directory, "failed-start");
            using (var lease = new InstallationLease(failedRoot))
            {
                var start = new ProcessStartInfo(Path.Combine(directory, "missing-worker"))
                {
                    UseShellExecute = false,
                };
                try
                {
                    using var unexpected = lease.StartWorker(start);
                    throw new IOException("Missing worker started");
                }
                catch (System.ComponentModel.Win32Exception) { }
                if (start.StandardInputHandle is not null || Available(failedRoot))
                {
                    throw new IOException(
                        "Failed startup lost the lease or leaked the input binding"
                    );
                }

                start.RedirectStandardInput = true;
                try
                {
                    using var unexpected = lease.StartWorker(start);
                    throw new IOException("Redirected worker input accepted");
                }
                catch (ArgumentException) { }
            }
            if (!Available(failedRoot))
            {
                throw new IOException("Failed startup left a stale lease");
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
        Console.WriteLine(
            "Passed worker lease ownership, abrupt parent exit and startup failure checks"
        );
    }
}
