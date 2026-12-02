using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public sealed record ManagerRestartRequest(
    string Root,
    string Plan,
    int ProcessId,
    string ProcessIdentity,
    string? Report = null
);

public static class ManagerHandoff
{
    public static ManagerRestartRequest Parse(string[] args)
    {
        Archive.Require(
            (args.Length == 5 || args.Length == 7 && args[5] == "--ui-test-report")
                && args[0] == "--manager-update-handoff"
                && Path.IsPathFullyQualified(args[1])
                && args[2].Length == 64
                && args[2].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
                && int.TryParse(args[3], out int _)
                && int.Parse(args[3]) > 0
                && args[4].Length is > 0 and < 128,
            "Invalid manager restart request"
        );
        return new(
            args[1],
            args[2],
            int.Parse(args[3]),
            args[4],
            args.Length == 7 ? args[6] : null
        );
    }

    public static async Task PrepareAndLaunch(
        string root,
        string expectedPlan,
        Action<string> log,
        OperationControl control
    )
    {
        var prepared = await Installation.Execute(
            new Request
            {
                Command = "prepare-manager-update",
                Root = root,
                ExpectedPlan = expectedPlan,
                ConfirmManagerUpdate = true,
                Online = true,
            },
            log,
            control
        );
        Archive.Require(
            int.TryParse(
                Environment.GetEnvironmentVariable("WPILIB_MANAGER_LAUNCHER_PID"),
                out int launcher
            )
                && launcher > 0,
            "Restart requires the packaged manager; managed development can review the update only"
        );
        using var old = Process.GetProcessById(launcher);
        string identity = RunningApplications.StartIdentity(old);
        var start = Start(Files.Text(prepared["candidate_application"]));
        foreach (
            string argument in new[]
            {
                "--manager-update-handoff",
                Path.GetFullPath(root),
                expectedPlan,
                launcher.ToString(System.Globalization.CultureInfo.InvariantCulture),
                identity,
            }
        )
        {
            start.ArgumentList.Add(argument);
        }
        control.BeginApply();
        using var launched = Process.Start(start)
            ?? throw new IOException("Could not launch the verified manager update");
    }

    public static async Task WaitForPrevious(ManagerRestartRequest request, CancellationToken token)
    {
        Archive.Require(
            request.ProcessId != Environment.ProcessId,
            "The previous manager is this process"
        );
        Process previous;
        try
        {
            previous = Process.GetProcessById(request.ProcessId);
        }
        catch (ArgumentException)
        {
            return;
        }
        using (previous)
        {
            try
            {
                if (
                    previous.HasExited
                    || RunningApplications.StartIdentity(previous) != request.ProcessIdentity
                )
                {
                    return;
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(90));
                await previous.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException(
                    "The previous manager is still open. Close it before retrying this update."
                );
            }
            catch (FileNotFoundException) when (previous.HasExited) { }
            catch (DirectoryNotFoundException) when (previous.HasExited) { }
            catch (Win32Exception) when (previous.HasExited) { }
            catch (InvalidOperationException) when (previous.HasExited) { }
        }
    }

    public static void RestartInstalled(string root, string? report = null)
    {
        var source = Installation.Source();
        using var gate = new InstallationLease(Path.GetFullPath(root));
        OperationJournal.Guard(root);
        var state = InstallationState.Read(RecoveryFiles.Under(root, ".wpilib-manager.json"));
        var release = state[ManagerMaintenance.StateKey]?.AsObject()
            ?? throw new IOException("No committed manager update");
        ManagerUpdates.Validate(source, release);
        string application = Installation.AppPath(root);
        Files.Verify(application, release["entrypoint"]!);
        var start = Start(application);
        start.ArgumentList.Add("--root");
        start.ArgumentList.Add(root);
        if (report is not null)
        {
            start.ArgumentList.Add("--ui-test-report");
            start.ArgumentList.Add(report);
            start.ArgumentList.Add("--ui-test-command");
            start.ArgumentList.Add("list");
        }
        using var process = Process.Start(start)
            ?? throw new IOException("Could not restart the installed manager");
    }

    static ProcessStartInfo Start(string application)
    {
        var start = new ProcessStartInfo(application)
        {
            UseShellExecute = false,
            StartDetached = true,
        };
        foreach (string name in start.Environment.Keys.ToArray())
        {
            if (
                name.StartsWith("LD_", StringComparison.Ordinal)
                || name.StartsWith("DYLD_", StringComparison.Ordinal)
                || name.StartsWith("QT_", StringComparison.Ordinal)
                || name.StartsWith("WPILIB_MANAGER_", StringComparison.Ordinal)
            )
            {
                start.Environment.Remove(name);
            }
        }
        NetworkTransport.RemoveCredentialEnvironment(start);
        Processes.ProcessHandles.OnlyStandard(start);
        return start;
    }
}
