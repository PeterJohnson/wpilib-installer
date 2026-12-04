namespace Wpilib.Installer;

public sealed class Request
{
    public string? Command { get; set; }
    public string? Operation { get; set; }
    public string? ExpectedPlan { get; set; }
    public string Root { get; set; } = Installation.DefaultRoot();
    public string? Bundle { get; set; }
    public List<string> Packages { get; set; } = [];
    public List<string> Assets { get; set; } = [];

    // CLI requires opt-in; an unset value lets the GUI offer its visible default.
    public bool? DownloadAssets { get; set; }
    public string? Profile { get; set; }
    public bool Online { get; set; }
    public bool Cached { get; set; }

    // GUI review optimization only; payload acquisition keeps its original policy.
    public bool ReuseCatalogForPreview { get; set; }
    public bool AcceptLicenses { get; set; }
    public bool ConfirmCacheCleanup { get; set; }
    public bool ConfirmRecovery { get; set; }
    public bool ReplaceMavenMetadata { get; set; }
    public bool ConfirmLinuxSandboxSetup { get; set; }
    public bool ConfirmManagerUpdate { get; set; }
    public List<string> CloseApplications { get; set; } = [];
    public string? NetworkSettingsPath { get; set; }
    public string? ProxyUsername { get; set; }
    public string? ProxyPasswordEnvironment { get; set; }
    public string? UiLanguage { get; set; }
    public string? UiTestContrast { get; set; }
    public string? UiReport { get; set; }
    public string? UiCommand { get; set; }

    // OS maintenance entries open a GUI review; they never imply CLI consent.
    public string? MaintenanceAction { get; set; }
    public string? UiCancelOn { get; set; }

    public static Request Parse(string[] args)
    {
        var request = new Request();
        bool explicitRoot = false;
        for (int i = 0; i < args.Length; i++)
        {
            string Value() =>
                ++i < args.Length ? args[i] : throw new IOException("Missing argument value");
            switch (args[i])
            {
                case "--ui-test-contrast":
                    request.UiTestContrast = Value();
                    break;
                case "--ui-language":
                    request.UiLanguage = Value();
                    break;
                case "--network-config":
                    request.NetworkSettingsPath = Value();
                    break;
                case "--proxy-user":
                    request.ProxyUsername = Value();
                    break;
                case "--proxy-password-env":
                    request.ProxyPasswordEnvironment = Value();
                    break;
                case "--maintenance-action":
                    Archive.Require(
                        request.MaintenanceAction is null,
                        "Duplicate maintenance action"
                    );
                    request.MaintenanceAction = Value();
                    break;
                case "--close-application":
                    request.CloseApplications.Add(Value());
                    break;
                case "--replace-maven-metadata":
                    request.ReplaceMavenMetadata = true;
                    break;
                case "--command":
                    request.Command = Value();
                    break;
                case "--operation":
                    request.Operation = Value();
                    break;
                case "--expected-plan":
                    request.ExpectedPlan = Value();
                    break;
                case "--root":
                    request.Root = Value();
                    explicitRoot = true;
                    break;
                case "--bundle":
                    request.Bundle = Value();
                    break;
                case "--asset":
                    request.Assets.Add(Value());
                    break;
                case "--download-assets":
                    request.DownloadAssets = true;
                    break;
                case "--no-download-assets":
                    request.DownloadAssets = false;
                    break;
                case "--package":
                    request.Packages.Add(Value());
                    break;
                case "--profile":
                    request.Profile = Value();
                    break;
                case "--online":
                    request.Online = true;
                    break;
                case "--cached":
                    request.Cached = true;
                    break;
                case "--confirm-linux-sandbox-setup":
                    request.ConfirmLinuxSandboxSetup = true;
                    break;
                case "--confirm-recovery":
                    request.ConfirmRecovery = true;
                    break;
                case "--confirm-manager-update":
                    request.ConfirmManagerUpdate = true;
                    break;
                case "--confirm-cache-cleanup":
                    request.ConfirmCacheCleanup = true;
                    break;
                case "--accept-licenses":
                    request.AcceptLicenses = true;
                    break;
                case "--ui-test-report":
                    request.UiReport = Value();
                    break;
                case "--ui-test-cancel-on":
                    request.UiCancelOn = Value();
                    break;
                case "--ui-test-command":
                    request.UiCommand = Value();
                    break;
                default:
                    throw new IOException("Unknown argument: " + args[i]);
            }
        }
        Archive.Require(
            !request.ReplaceMavenMetadata || request.Command == "refresh-maven-metadata",
            "--replace-maven-metadata requires --command refresh-maven-metadata"
        );
        Archive.Require(
            request.UiCancelOn is null || request.UiReport is not null,
            "UI cancellation test requires a report"
        );
        Archive.Require(
            request.UiTestContrast is null
                || (request.UiReport is not null && request.UiTestContrast is "light" or "dark"),
            "UI contrast test requires a report and light or dark palette"
        );
        if (request.MaintenanceAction is not null)
        {
            Archive.Require(
                request.MaintenanceAction is "modify" or "uninstall"
                    && explicitRoot
                    && Path.IsPathFullyQualified(request.Root)
                    && request.Command is null
                    && request.Operation is null
                    && request.ExpectedPlan is null
                    && request.UiCommand is null
                    && request.Bundle is null
                    && request.Profile is null
                    && request.Packages.Count == 0
                    && request.Assets.Count == 0
                    && request.DownloadAssets != true
                    && !request.Online
                    && !request.Cached
                    && !request.AcceptLicenses
                    && request.CloseApplications.Count == 0
                    && !request.ConfirmLinuxSandboxSetup
                    && !request.ConfirmRecovery
                    && !request.ConfirmManagerUpdate
                    && !request.ConfirmCacheCleanup,
                "Maintenance entry requires an absolute installation root and no operation or consent options"
            );
        }
        return request;
    }
}
