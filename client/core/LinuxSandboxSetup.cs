using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>Reviewed, administrator-authenticated activation of exact application profiles.</summary>
public static class LinuxSandboxSetup
{
    internal sealed record Host(
        string Directory,
        uint Owner,
        Func<bool> Administrator,
        Func<string, bool, Task> Parse,
        Func<string> LoadedProfiles,
        bool CheckAncestors = false
    );

    static Host SystemHost =>
        new(
            "/etc/apparmor.d",
            0,
            () => EffectiveUser() == 0,
            Parse,
            () => File.ReadAllText("/sys/kernel/security/apparmor/profiles"),
            true
        );

    public static bool Recommended
    {
        get
        {
            if (!OperatingSystem.IsLinux())
                return false;
            try
            {
                return File.ReadAllText("/sys/module/apparmor/parameters/enabled").Trim() == "Y"
                    && File.ReadAllText("/proc/sys/kernel/apparmor_restrict_unprivileged_userns")
                        .Trim() == "1";
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    internal static JsonObject Plan(string root, JsonObject packages, Host? host = null)
    {
        host ??= SystemHost;
        var desired = LinuxSandboxPolicy.Describe(root, packages);
        CheckDirectory(host);
        string path = Path.Combine(
            host.Directory,
            Path.GetFileName(Files.Text(desired["suggested_path"]))
        );
        Archive.Require(
            RecoveryFiles.Attributes(
                Path.Combine(host.Directory, "disable", Path.GetFileName(path))
            )
                is null,
            "An administrator disabled this sandbox policy; ask them to review it before setup"
        );
        var selected = desired["applications"]!
            .AsArray()
            .Select(a => Files.Text(a!["component"]))
            .ToHashSet(StringComparer.Ordinal);
        JsonObject? previous = null;
        if (RecoveryFiles.Attributes(path) is not null)
        {
            Archive.Require(
                new FileInfo(path).Length <= 32768,
                "Existing sandbox policy is too large"
            );
            previous = RecoveryCopy.Inspect(path);
            CheckOwner(previous["metadata"]!.AsObject(), host.Owner);
            string text = File.ReadAllText(path);
            bool recognized = false;
            for (int mask = 1; mask < 4; mask++)
            {
                var subset = LinuxSandboxPolicy
                    .Applications.Where((_, index) => (mask & (1 << index)) != 0)
                    .Select(a => a.Component)
                    .ToHashSet(StringComparer.Ordinal);
                if (
                    Files.Text(LinuxSandboxPolicy.Format(Path.GetFullPath(root), subset)["policy"])
                    != text
                )
                    continue;
                selected.UnionWith(subset);
                recognized = true;
                break;
            }
            Archive.Require(
                recognized,
                "An unfamiliar administrator policy occupies the WPILib sandbox path; ask an administrator to review it"
            );
            RecoveryCopy.Verify(path, previous);
        }
        // Keep previously approved exact paths for later reinstalls. No broad
        // wildcard or global AppArmor/sysctl relaxation is generated.
        desired = LinuxSandboxPolicy.Format(Path.GetFullPath(root), selected);
        desired["kind"] = "linux-sandbox-setup";
        desired["suggested_path"] = path;
        desired["previous"] = previous;
        desired["installed_components"] = new JsonArray(
            packages
                .Select(p => (JsonNode?)JsonValue.Create(p.Key))
                .OrderBy(n => Files.Text(n), StringComparer.Ordinal)
                .ToArray()
        );
        desired["plan_id"] = Storage.Hash(Archive.Canonical(desired));
        return desired;
    }

    internal static async Task<JsonObject> Apply(
        string root,
        JsonObject packages,
        string? expected,
        bool confirmed,
        Host? host = null
    )
    {
        host ??= SystemHost;
        if (!OperatingSystem.IsLinux())
            throw new IOException("AppArmor setup applies only to Linux");
        Archive.Require(
            host.Administrator(),
            "Administrator authorization is required for AppArmor setup"
        );
        Archive.Require(
            confirmed && !string.IsNullOrEmpty(expected),
            "Review and approve sandbox setup before applying it"
        );
        CheckDirectory(host);
        // This lock and every writable path live beneath an administrator-owned
        // directory; nothing under the user-controlled installation is written.
        string lockPath = Path.Combine(host.Directory, ".wpilib-manager-lock");
        if (RecoveryFiles.Attributes(lockPath) is not null)
            CheckOwner(RecoveryCopy.Inspect(lockPath)["metadata"]!.AsObject(), host.Owner);
        using var gate = new FileStream(
            lockPath,
            new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                UnixCreateMode =
                    UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead
                    | UnixFileMode.OtherRead,
            }
        );
        var plan = Plan(root, packages, host);
        PlanPreview.RequireApproval(plan, expected);
        string path = Files.Text(plan["suggested_path"]);
        string loaded = host.LoadedProfiles();
        if (plan["previous"] is null)
            foreach (var app in plan["applications"]!.AsArray())
                Archive.Require(
                    !loaded
                        .Split('\n')
                        .Any(line =>
                            line.StartsWith(
                                Files.Text(app!["profile"]) + " (",
                                StringComparison.Ordinal
                            )
                        ),
                    "A loaded profile already uses the WPILib name without its owned policy file"
                );
        string stage = Path.Combine(
            host.Directory,
            ".wpilib-setup-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(
            stage,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        try
        {
            string candidate = Path.Combine(stage, "policy");
            DurableFile.Write(candidate, Encoding.UTF8.GetBytes(Files.Text(plan["policy"])));
            File.SetUnixFileMode(
                candidate,
                UnixFileMode.UserRead
                    | UnixFileMode.UserWrite
                    | UnixFileMode.GroupRead
                    | UnixFileMode.OtherRead
            );
            await host.Parse(candidate, false);
            PlanPreview.RequireApproval(Plan(root, packages, host), expected);
            // Publish a valid policy before loading it. A failed/interrupted load
            // retains this recognizable file so the same guided action can retry.
            DurableFile.Move(candidate, path, true);
            await host.Parse(path, true);
            loaded = host.LoadedProfiles();
            foreach (var app in plan["applications"]!.AsArray())
                Archive.Require(
                    ContainsProfile(loaded, Files.Text(app!["profile"])),
                    "AppArmor did not report the requested profile as loaded; retry sandbox setup"
                );
            plan["applied"] = true;
            plan["verified_loaded"] = true;
            return plan;
        }
        finally
        {
            Directory.Delete(stage, true);
        }
    }

    static bool ContainsProfile(string loaded, string name) =>
        loaded.Split('\n').Any(line => line == name + " (unconfined)");

    static void CheckDirectory(Host host)
    {
        Archive.Require(OperatingSystem.IsLinux(), "AppArmor setup applies only to Linux");
        // System ancestors are checked too. Test hosts live in disposable directories.
        for (var path = new DirectoryInfo(host.Directory); path is not null; path = path.Parent)
        {
            RecoveryFiles.Directory(path.FullName);
            if (host.CheckAncestors || path.FullName == host.Directory)
                CheckOwner(
                    RecoveryCopy.InspectStructure(path.FullName, false)["metadata"]!.AsObject(),
                    host.Owner
                );
        }
    }

    static void CheckOwner(JsonObject metadata, uint owner) =>
        Archive.Require(
            metadata["uid"]!.GetValue<uint>() == owner
                && (metadata["mode"]!.GetValue<uint>() & 0x12) == 0,
            "Sandbox policy storage must be administrator-owned and not writable by other users"
        );

    static async Task Parse(string path, bool load)
    {
        var start = new ProcessStartInfo("/usr/sbin/apparmor_parser")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("LD_LIBRARY_PATH");
        start.Environment.Remove("LD_PRELOAD");
        start.ArgumentList.Add(load ? "--replace" : "--skip-kernel-load");
        start.ArgumentList.Add("--skip-cache");
        start.ArgumentList.Add(path);
        using var process = Process.Start(start)
            ?? throw new IOException("Could not start the system AppArmor parser");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch
        {
            if (!process.HasExited)
                process.Kill();
            throw;
        }
        Archive.Require(
            process.ExitCode == 0,
            "AppArmor setup failed; retry after resolving the system error: "
                + await output
                + await errors
        );
    }

    public static async Task<JsonObject> Authorize(JsonObject plan)
    {
        Archive.Require(OperatingSystem.IsLinux(), "AppArmor setup applies only to Linux");
        var start = new ProcessStartInfo("/usr/bin/pkexec")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (
            string argument in new[]
            {
                Installation.PublicApplication,
                "--command",
                "apply-linux-sandbox-policy",
                "--root",
                Files.Text(plan["installation"]),
                "--expected-plan",
                Files.Text(plan["plan_id"]),
                "--confirm-linux-sandbox-setup",
            }
        )
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new IOException("Could not open administrator authorization");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string text = await output;
        string diagnostics = await errors;
        if (process.ExitCode == 126)
            return new JsonObject { ["status"] = "cancelled", ["applied"] = false };
        Archive.Require(
            process.ExitCode == 0,
            "Administrator sandbox setup did not complete: " + diagnostics + text
        );
        var result = Storage.Object(Encoding.UTF8.GetBytes(text));
        Archive.Require(
            result["applied"]?.GetValue<bool>() == true
                && result["verified_loaded"]?.GetValue<bool>() == true
                && Files.Text(result["plan_id"]) == Files.Text(plan["plan_id"]),
            "Administrator setup returned an unexpected result"
        );
        return result;
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    internal static extern uint EffectiveUser();
}
