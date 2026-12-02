using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class LinuxSandboxPolicyTests
{
    internal static void Run(string? output = null)
    {
        void Require(bool condition, string message)
        {
            if (!condition)
                throw new Exception(message);
        }
        void Reject(Action action)
        {
            try
            {
                action();
            }
            catch (IOException)
            {
                return;
            }
            throw new Exception("Unsafe sandbox policy accepted");
        }
        Require(
            LinuxSandboxPolicy.LiteralPath("/home/frc/code") == "\"/home/frc/code\"",
            "Ordinary path changed"
        );
        Require(
            LinuxSandboxPolicy.LiteralPath("/a *?[]{}^,\\\"@é")
                == "\"/a\\040\\052\\077\\133\\135\\173\\175\\136\\054\\134\\042\\100\\303\\251\"",
            "Path syntax or UTF-8 bytes were not escaped"
        );
        Reject(() => LinuxSandboxPolicy.LiteralPath("relative/code"));
        Reject(() => LinuxSandboxPolicy.LiteralPath("/home/frc\nprofile injected"));
        Reject(() => LinuxSandboxPolicy.LiteralPath("/" + new string('a', 4096)));
        if (!OperatingSystem.IsLinux())
        {
            Reject(() => LinuxSandboxPolicy.Describe("/unused", new JsonObject()));
            return;
        }
        using var work = new Workspace();
        string root = Path.Combine(work.Path, "SDK *?[]{}^,\\\" @é");
        Directory.CreateDirectory(root);
        var packages = new JsonObject();
        Reject(() => LinuxSandboxPolicy.Describe(root, packages));
        foreach (var app in LinuxSandboxPolicy.Applications)
        {
            string path = Path.Combine(root, app.Executable);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "verified fixture executable");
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
        var result = LinuxSandboxPolicy.Describe(root, packages);
        string policy = Files.Text(result["policy"]);
        Require(result["applications"]!.AsArray().Count == 2, "Missing installed application");
        Require(
            result["applied"]!.GetValue<bool>() == false,
            "Preparation claimed to apply policy"
        );
        Require(
            Files.Text(result["sha256"]) == Storage.Hash(Encoding.UTF8.GetBytes(policy)),
            "Policy hash mismatch"
        );
        Require(
            !policy.Contains("**") && !policy.Contains("@{"),
            "Policy contains a wildcard or variable"
        );
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "profile"), policy);
            File.WriteAllText(Path.Combine(output, "report.json"), result.ToJsonString());
        }
        packages.Remove("org.wpilib.advantagescope");
        Require(
            LinuxSandboxPolicy.Describe(root, packages)["applications"]!.AsArray().Count == 1,
            "Uninstalled tool included"
        );
        string code = Path.Combine(root, LinuxSandboxPolicy.Applications[0].Executable);
        File.WriteAllText(code, "changed executable");
        Reject(() => LinuxSandboxPolicy.Describe(root, packages));
        File.Delete(code);
        File.CreateSymbolicLink(code, "/bin/true");
        Reject(() => LinuxSandboxPolicy.Describe(root, packages));
        Console.WriteLine("Passed Linux sandbox policy preparation and exact-path contracts");
    }
}
