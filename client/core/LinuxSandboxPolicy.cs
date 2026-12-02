using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Generates a reviewable administrator input. This never writes or loads policy.
internal static class LinuxSandboxPolicy
{
    internal static readonly (string Component, string Name, string Executable)[] Applications =
    [
        ("org.wpilib.vscode", "Visual Studio Code", "vscode/VSCode-linux-x64/code"),
        (
            "org.wpilib.advantagescope",
            "AdvantageScope",
            "tools/advantagescope/advantagescope-wpilib"
        ),
    ];

    internal static string LiteralPath(string path)
    {
        Archive.Require(
            path.StartsWith('/') && !path.Any(char.IsControl),
            "Sandbox policy requires an absolute path without control characters"
        );
        var bytes = new UTF8Encoding(false, true).GetBytes(path);
        Archive.Require(bytes.Length <= 4096, "Sandbox policy path is too long");
        var result = new StringBuilder("\"");
        foreach (byte value in bytes)
        {
            if (
                value
                is >= (byte)'a'
                    and <= (byte)'z'
                    or >= (byte)'A'
                    and <= (byte)'Z'
                    or >= (byte)'0'
                    and <= (byte)'9'
                    or (byte)'/'
                    or (byte)'.'
                    or (byte)'_'
                    or (byte)'-'
            )
                result.Append((char)value);
            else
                // AppArmor processunquoted preserves escaped AARE metacharacters
                // as literals. Quoting alone would still permit glob expansion.
                result.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
        }
        return result.Append('"').ToString();
    }

    internal static JsonObject Describe(string root, JsonObject packages)
    {
        Archive.Require(OperatingSystem.IsLinux(), "AppArmor setup applies only to Linux");
        root = Path.GetFullPath(root);
        RecoveryFiles.Directory(root);
        foreach (var app in Applications)
            if (packages[app.Component] is JsonObject package)
                _ = EditorIntegration.Owned(root, package, app.Executable);
        return Format(root, packages.Select(p => p.Key).ToHashSet(StringComparer.Ordinal));
    }

    internal static JsonObject Format(string root, ISet<string> components)
    {
        string name = "wpilib-" + Storage.Hash(Encoding.UTF8.GetBytes(root))[..24];
        var policy = new StringBuilder(
            "# WPILib installed application sandbox permissions\nabi <abi/4.0>,\n\n"
        );
        var applications = new JsonArray();
        foreach (var app in Applications)
        {
            if (!components.Contains(app.Component))
                continue;
            string executable = Path.Combine(root, app.Executable);
            string profile =
                name + (app.Component == "org.wpilib.vscode" ? "-code" : "-advantagescope");
            policy
                .Append("profile ")
                .Append(profile)
                .Append(' ')
                .Append(LiteralPath(executable))
                .Append(" flags=(unconfined) {\n  userns,\n}\n\n");
            applications.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["component"] = app.Component,
                        ["name"] = app.Name,
                        ["executable"] = executable,
                        ["profile"] = profile,
                    }
            );
        }
        Archive.Require(
            applications.Count > 0,
            "Install Visual Studio Code or AdvantageScope before preparing sandbox setup"
        );
        string text = policy.ToString();
        return new JsonObject
        {
            ["status"] = "ok",
            ["kind"] = "linux-sandbox-policy",
            ["installation"] = root,
            ["suggested_path"] = "/etc/apparmor.d/" + name,
            ["applications"] = applications,
            ["policy"] = text,
            ["sha256"] = Storage.Hash(Encoding.UTF8.GetBytes(text)),
            ["administrator_required_to_apply"] = true,
            ["applied"] = false,
        };
    }
}
