using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>User transport settings. Credentials are deliberately never serialized.</summary>
public sealed record NetworkOptions
{
    public string ProxyMode { get; init; } = "system";
    public string? ProxyUrl { get; init; }
    public string? ExtraCaFile { get; init; }

    public Uri? Validate()
    {
        Archive.Require(
            ProxyMode is "system" or "direct" or "manual",
            "Choose system, direct or manual proxy settings"
        );
        if (ProxyMode != "manual")
        {
            Archive.Require(
                string.IsNullOrEmpty(ProxyUrl),
                "A proxy URL requires manual proxy mode"
            );
            return null;
        }
        Archive.Require(
            Uri.TryCreate(ProxyUrl, UriKind.Absolute, out var address)
                && address.Scheme is "http" or "https"
                && address.Host.Length > 0
                && address.Port > 0
                && address.UserInfo.Length == 0
                && address.Query.Length == 0
                && address.Fragment.Length == 0
                && address.AbsolutePath == "/",
            "Use an HTTP or HTTPS proxy URL with a host and port, without credentials, path, query or fragment"
        );
        return address;
    }

    public static NetworkOptions Load(string path, bool optional = false)
    {
        if (!File.Exists(path) && optional)
        {
            return new NetworkOptions();
        }
        var value = Storage.Object(Storage.ReadBounded(path, 64 * 1024, "network settings"));
        Archive.Require(
            value.Count <= 4
                && value.All(p =>
                    p.Key is "schema" or "proxy_mode" or "proxy_url" or "extra_ca_file"
                )
                && value["schema"]?.GetValue<int>() == 1,
            "Unsupported network settings schema or fields"
        );
        var options = new NetworkOptions
        {
            ProxyMode = Files.Text(value["proxy_mode"]),
            ProxyUrl = value["proxy_url"]?.GetValue<string>(),
            ExtraCaFile = value["extra_ca_file"]?.GetValue<string>(),
        };
        options.Validate();
        if (!string.IsNullOrEmpty(options.ExtraCaFile))
        {
            options = options with
            {
                ExtraCaFile = Path.GetFullPath(
                    options.ExtraCaFile,
                    Path.GetDirectoryName(Path.GetFullPath(path))!
                ),
            };
        }
        return options;
    }

    public void Save(string path)
    {
        Validate();
        Storage.Write(
            path,
            Archive.Canonical(
                new JsonObject
                {
                    ["schema"] = 1,
                    ["proxy_mode"] = ProxyMode,
                    ["proxy_url"] = ProxyUrl,
                    ["extra_ca_file"] = string.IsNullOrEmpty(ExtraCaFile)
                        ? null
                        : Path.GetFullPath(ExtraCaFile),
                }
            )
        );
    }
}
