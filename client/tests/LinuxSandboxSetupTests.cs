using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class LinuxSandboxSetupTests
{
    internal static async Task Run()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var work = new Workspace();
        string root = Path.Combine(work.Path, "installation");
        string policies = Path.Combine(work.Path, "policies");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(
            policies,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        var packages = new JsonObject();
        foreach (var app in LinuxSandboxPolicy.Applications)
        {
            string path = Path.Combine(root, app.Executable);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "verified executable");
            packages[app.Component] = new JsonObject
            {
                ["file_records"] = new JsonObject
                {
                    [app.Executable] = new JsonObject
                    {
                        ["type"] = "file",
                        ["size"] = new FileInfo(path).Length,
                        ["sha256"] = Files.Hash(path),
                        ["executable"] = false,
                    },
                },
            };
        }
        bool admin = true,
            failCompile = false,
            failLoad = false;
        string loaded = "";
        var calls = new List<bool>();
        var host = new LinuxSandboxSetup.Host(
            policies,
            LinuxSandboxSetup.EffectiveUser(),
            () => admin,
            (path, load) =>
            {
                calls.Add(load);
                if (load ? failLoad : failCompile)
                    throw new IOException("injected parser failure");
                if (load)
                    loaded = string.Join(
                        '\n',
                        File.ReadAllLines(path)
                            .Where(l => l.StartsWith("profile "))
                            .Select(l => l.Split(' ')[1] + " (unconfined)")
                    );
                return Task.CompletedTask;
            },
            () => loaded
        );
        int rejected = 0;
        async Task Reject(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (IOException)
            {
                rejected++;
                return;
            }
            throw new Exception("Unsafe sandbox activation accepted");
        }
        JsonObject Plan() => LinuxSandboxSetup.Plan(root, packages, host);
        Task<JsonObject> Apply(JsonObject plan, bool confirm = true) =>
            LinuxSandboxSetup.Apply(root, packages, Files.Text(plan["plan_id"]), confirm, host);
        var initial = Plan();
        string policy = Files.Text(initial["suggested_path"]);
        await Reject(() => Apply(initial, false));
        admin = false;
        await Reject(() => Apply(initial));
        admin = true;
        if (File.Exists(policy) || calls.Count != 0)
            throw new Exception("Unapproved setup ran parser or wrote policy");
        failCompile = true;
        await Reject(() => Apply(initial));
        failCompile = false;
        if (File.Exists(policy))
            throw new Exception("Invalid policy published");
        failLoad = true;
        await Reject(() => Apply(initial));
        failLoad = false;
        if (!File.Exists(policy) || loaded != "")
            throw new Exception("Failed activation not retryable");
        await Reject(() => Apply(initial)); // On-disk policy changed after failed activation.
        var current = Plan();
        var result = await Apply(current);
        if (result["verified_loaded"]?.GetValue<bool>() != true || !calls.Contains(true))
            throw new Exception("Activation not verified");
        await Apply(Plan()); // Idempotent recheck/reload.
        packages.Remove("org.wpilib.advantagescope");
        var retained = Plan();
        if (retained["applications"]!.AsArray().Count != 2)
            throw new Exception("Prior exact-path permission was discarded");
        await Apply(retained);
        string text = File.ReadAllText(policy);
        File.WriteAllText(policy, "foreign policy");
        await Reject(() => Task.FromResult(Plan()));
        File.WriteAllText(policy, text);
        File.SetUnixFileMode(
            policy,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite
        );
        await Reject(() => Task.FromResult(Plan()));
        File.Delete(policy);
        File.CreateSymbolicLink(policy, "/etc/passwd");
        await Reject(() => Task.FromResult(Plan()));
        File.Delete(policy);
        await Reject(() => Apply(Plan())); // Loaded-name collision without owned config.
        if (rejected != 9)
            throw new Exception("Missing rejection coverage: " + rejected);
        Console.WriteLine(
            "Passed sandbox activation, retry, retained permissions and 9 refusal contracts"
        );
    }
}
