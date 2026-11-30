using System.Net;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Memory-only handoff. Do not make this a record (whose generated ToString would
// print credentials), write it to disk, or include its JSON in diagnostics.
internal sealed class NetworkSnapshot
{
    public required string SettingsPath { get; init; }
    public bool SettingsOptional { get; init; }
    public NetworkOptions? Options { get; init; }
    public string? PublicRoots { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public bool PasswordRequired { get; init; }

    public NetworkCredential? Credentials()
    {
        Archive.Require(
            !PasswordRequired || Password is not null,
            "The proxy password environment variable is not set"
        );
        Archive.Require(
            Password is null || !string.IsNullOrEmpty(Username),
            "A proxy password requires a proxy username"
        );
        return string.IsNullOrEmpty(Username)
            ? null
            : new NetworkCredential(Username, Password ?? "");
    }

    public JsonObject Encode() =>
        new()
        {
            ["path"] = SettingsPath,
            ["optional"] = SettingsOptional,
            ["options"] = Options is null
                ? null
                : new JsonObject
                {
                    ["proxy_mode"] = Options.ProxyMode,
                    ["proxy_url"] = Options.ProxyUrl,
                    ["extra_ca_file"] = Options.ExtraCaFile,
                },
            ["roots"] = PublicRoots,
            ["username"] = Username,
            ["password"] = Password,
            ["password_required"] = PasswordRequired,
        };

    public static NetworkSnapshot Decode(JsonObject value)
    {
        Archive.Require(
            value.Count == 7
                && value.All(p =>
                    p.Key
                        is "path"
                            or "optional"
                            or "options"
                            or "roots"
                            or "username"
                            or "password"
                            or "password_required"
                ),
            "Unsupported private network snapshot"
        );
        NetworkOptions? options = null;
        if (value["options"] is JsonObject settings)
        {
            Archive.Require(
                settings.Count == 3
                    && settings.All(p => p.Key is "proxy_mode" or "proxy_url" or "extra_ca_file"),
                "Unsupported private network settings"
            );
            options = new NetworkOptions
            {
                ProxyMode = settings["proxy_mode"]!.GetValue<string>(),
                ProxyUrl = settings["proxy_url"]?.GetValue<string>(),
                ExtraCaFile = settings["extra_ca_file"]?.GetValue<string>(),
            };
        }
        else
        {
            Archive.Require(value["options"] is null, "Invalid private network settings");
        }
        var path = value["path"]!.GetValue<string>();
        Archive.Require(
            Path.IsPathFullyQualified(path),
            "Private network settings path must be absolute"
        );
        var roots = value["roots"]?.GetValue<string>();
        Archive.Require(
            roots is null || options is not null && roots.Length <= 1024 * 1024,
            "Invalid private public-root snapshot"
        );
        return new NetworkSnapshot
        {
            SettingsPath = path,
            SettingsOptional = value["optional"]!.GetValue<bool>(),
            Options = options,
            PublicRoots = roots,
            Username = value["username"]?.GetValue<string>(),
            Password = value["password"]?.GetValue<string>(),
            PasswordRequired = value["password_required"]!.GetValue<bool>(),
        };
    }
}
