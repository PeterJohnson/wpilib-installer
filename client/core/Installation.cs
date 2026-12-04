using System.Diagnostics;
using System.Text.Json.Nodes;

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
        var r = new Request();
        bool explicitRoot = false;
        for (int i = 0; i < args.Length; i++)
        {
            string Value() =>
                ++i < args.Length ? args[i] : throw new IOException("Missing argument value");
            switch (args[i])
            {
                case "--ui-test-contrast":
                    r.UiTestContrast = Value();
                    break;
                case "--ui-language":
                    r.UiLanguage = Value();
                    break;
                case "--network-config":
                    r.NetworkSettingsPath = Value();
                    break;
                case "--proxy-user":
                    r.ProxyUsername = Value();
                    break;
                case "--proxy-password-env":
                    r.ProxyPasswordEnvironment = Value();
                    break;
                case "--maintenance-action":
                    Archive.Require(r.MaintenanceAction is null, "Duplicate maintenance action");
                    r.MaintenanceAction = Value();
                    break;
                case "--close-application":
                    r.CloseApplications.Add(Value());
                    break;
                case "--replace-maven-metadata":
                    r.ReplaceMavenMetadata = true;
                    break;
                case "--command":
                    r.Command = Value();
                    break;
                case "--operation":
                    r.Operation = Value();
                    break;
                case "--expected-plan":
                    r.ExpectedPlan = Value();
                    break;
                case "--root":
                    r.Root = Value();
                    explicitRoot = true;
                    break;
                case "--bundle":
                    r.Bundle = Value();
                    break;
                case "--asset":
                    r.Assets.Add(Value());
                    break;
                case "--download-assets":
                    r.DownloadAssets = true;
                    break;
                case "--no-download-assets":
                    r.DownloadAssets = false;
                    break;
                case "--package":
                    r.Packages.Add(Value());
                    break;
                case "--profile":
                    r.Profile = Value();
                    break;
                case "--online":
                    r.Online = true;
                    break;
                case "--cached":
                    r.Cached = true;
                    break;
                case "--confirm-linux-sandbox-setup":
                    r.ConfirmLinuxSandboxSetup = true;
                    break;
                case "--confirm-recovery":
                    r.ConfirmRecovery = true;
                    break;
                case "--confirm-manager-update":
                    r.ConfirmManagerUpdate = true;
                    break;
                case "--confirm-cache-cleanup":
                    r.ConfirmCacheCleanup = true;
                    break;
                case "--accept-licenses":
                    r.AcceptLicenses = true;
                    break;
                case "--ui-test-report":
                    r.UiReport = Value();
                    break;
                case "--ui-test-cancel-on":
                    r.UiCancelOn = Value();
                    break;
                case "--ui-test-command":
                    r.UiCommand = Value();
                    break;
                default:
                    throw new IOException("Unknown argument: " + args[i]);
            }
        }
        Archive.Require(
            !r.ReplaceMavenMetadata || r.Command == "refresh-maven-metadata",
            "--replace-maven-metadata requires --command refresh-maven-metadata"
        );
        Archive.Require(
            r.UiCancelOn is null || r.UiReport is not null,
            "UI cancellation test requires a report"
        );
        Archive.Require(
            r.UiTestContrast is null
                || (r.UiReport is not null && r.UiTestContrast is "light" or "dark"),
            "UI contrast test requires a report and light or dark palette"
        );
        if (r.MaintenanceAction is not null)
        {
            Archive.Require(
                r.MaintenanceAction is "modify" or "uninstall"
                    && explicitRoot
                    && Path.IsPathFullyQualified(r.Root)
                    && r.Command is null
                    && r.Operation is null
                    && r.ExpectedPlan is null
                    && r.UiCommand is null
                    && r.Bundle is null
                    && r.Profile is null
                    && r.Packages.Count == 0
                    && r.Assets.Count == 0
                    && r.DownloadAssets != true
                    && !r.Online
                    && !r.Cached
                    && !r.AcceptLicenses
                    && r.CloseApplications.Count == 0
                    && !r.ConfirmLinuxSandboxSetup
                    && !r.ConfirmRecovery
                    && !r.ConfirmManagerUpdate
                    && !r.ConfirmCacheCleanup,
                "Maintenance entry requires an absolute installation root and no operation or consent options"
            );
        }
        return r;
    }
}

public static class Installation
{
    public static Func<string, Stream?> Resource { get; set; } = _ => null;

    public static JsonObject Source()
    {
        using var stream = Resource("bootstrap.json")
            ?? throw new IOException("Missing compiled bootstrap");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Storage.Object(buffer.ToArray());
    }

    public static string Target =>
        (
            OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux"
        )
        + "-"
        + (
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            == System.Runtime.InteropServices.Architecture.Arm64
                ? "arm64"
                : "x64"
        );
    public static string PublicApplication =>
        Environment.GetEnvironmentVariable("WPILIB_MANAGER_APPLICATION")
        ?? throw new IOException("Launch the public manager application");

    public static string AppPath(string root) =>
        Path.Combine(
            root,
            OperatingSystem.IsWindows() ? "WPILibManager.exe"
                : OperatingSystem.IsMacOS() ? "WPILib Manager.app/Contents/MacOS/wpilib-manager"
                : "wpilib-manager"
        );

    public static string EnginePath(string root) =>
        Path.Combine(
            root,
            OperatingSystem.IsWindows() ? ".wpilib-engine.exe"
                : OperatingSystem.IsMacOS() ? ".wpilib-engine.app"
                : ".wpilib-engine"
        );

    public static string DefaultRoot()
    {
        var application = Environment.GetEnvironmentVariable("WPILIB_MANAGER_APPLICATION");
        if (application is not null)
        {
            var parent = Path.GetDirectoryName(application)!;
            if (OperatingSystem.IsMacOS())
            {
                for (int i = 0; i < 3; i++)
                {
                    parent = Path.GetDirectoryName(parent)!;
                }
            }
            if (File.Exists(Path.Combine(parent, ".wpilib-manager.json")))
            {
                return parent;
            }
        }
        if (ReleaseYearFolder() is { } yearFolder)
        {
            return InstallationDestination.ForRelease(
                yearFolder,
                Target.Split('-')[0],
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("PUBLIC"),
                Environment.GetEnvironmentVariable("XDG_DATA_HOME")
            );
        }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "wpilib-packages"
        );
    }

    public static string? ReleaseYearFolder()
    {
        using var bootstrap = Resource("bootstrap.json");
        return bootstrap is null
            ? null
            : JsonNode.Parse(bootstrap)!["wpilib_year_folder"]?.GetValue<string>();
    }

    static JsonObject Binding(JsonObject source)
    {
        var value = new JsonObject();
        foreach (var f in new[] { "registry_id", "season", "channel", "target" })
        {
            value[f] = source[f]!.DeepClone();
        }
        value["archive_key"] = source["public_key"]!.DeepClone();
        return value;
    }

    public static async Task<JsonObject> Execute(
        Request request,
        Action<string> log,
        OperationControl? control = null
    )
    {
        using var ownedControl = control is null ? new OperationControl() : null;
        control ??= ownedControl!;
        control.Stage(OperationStage.CheckingInstallation);
        var cancellationToken = control.Token;
        cancellationToken.ThrowIfCancellationRequested();
        using var operationTimer = new OperationTiming(log, "operation." + request.Command);
        bool preview = request.Command == "plan";
        Archive.Require(
            !request.ReuseCatalogForPreview || preview && request.Online,
            "Catalog reuse requires an online operation preview"
        );
        Archive.Require(
            preview || request.Operation is null,
            "--operation requires --command plan"
        );
        var command = preview
            ? request.Operation ?? "install"
            : request.Command ?? throw new IOException("Choose an operation");
        Archive.Require(
            !preview
                || command is "install" or "update" or "remove" or "uninstall" or "clean-cache",
            "Choose an operation to preview"
        );
        Archive.Require(
            request.ExpectedPlan is null
                || !preview
                    && command
                        is "install"
                            or "update"
                            or "remove"
                            or "uninstall"
                            or "clean-cache"
                            or "recover"
                            or "prepare-manager-update"
                            or "update-manager"
                            or "apply-linux-sandbox-policy",
            "--expected-plan requires a modifying operation"
        );
        Archive.Require(
            request.CloseApplications.Count == 0
                || !preview
                    && command is "install" or "update" or "remove" or "uninstall" or "recover",
            "Application shutdown approval requires a package change or rollback"
        );
        Archive.Require(
            !request.ReplaceMavenMetadata || command == "refresh-maven-metadata",
            "--replace-maven-metadata requires --command refresh-maven-metadata"
        );
        var source = Source();
        Archive.Require(
            !request.ConfirmManagerUpdate
                || command is "prepare-manager-update" or "update-manager",
            "Manager update approval requires a manager update operation"
        );
        using var mirrors = PackageMirrors.Begin(source, log);
        Archive.Require(
            Files.Text(source["target"]) == Target,
            "Bootstrap target differs from host"
        );
        var root = Path.GetFullPath(request.Root);
        var parent = Path.GetDirectoryName(root)
            ?? throw new IOException("Invalid installation root");
        Archive.Require(
            !request.ConfirmLinuxSandboxSetup || command == "apply-linux-sandbox-policy",
            "Sandbox setup approval requires the sandbox setup operation"
        );
        // The privileged entry is deliberately read-only toward the installation:
        // no lease/cache/directory/Qt operations may run as administrator here.
        if (command is "linux-sandbox-setup" or "apply-linux-sandbox-policy")
        {
            Archive.Require(
                request.Packages.Count == 0
                    && request.Assets.Count == 0
                    && request.Profile is null
                    && request.Bundle is null
                    && !request.Online
                    && !request.Cached
                    && !request.AcceptLicenses
                    && !request.ConfirmRecovery
                    && !request.ConfirmCacheCleanup
                    && !request.ConfirmManagerUpdate,
                "Sandbox setup uses only committed local inventory"
            );
            OperationJournal.Guard(root);
            var localState = InstallationState.Read(
                RecoveryFiles.Under(root, ".wpilib-manager.json")
            );
            Archive.Require(
                JsonNode.DeepEquals(localState["binding"], Binding(source)),
                "Installation belongs to a different bootstrap trust/scope"
            );
            var localPackages = InstalledRecords(localState, Files.Inventory(root));
            return command == "linux-sandbox-setup"
                ? LinuxSandboxSetup.Plan(root, localPackages)
                : await LinuxSandboxSetup.Apply(
                    root,
                    localPackages,
                    request.ExpectedPlan,
                    request.ConfirmLinuxSandboxSetup
                );
        }
        Directory.CreateDirectory(parent);
        Archive.Require(Path.GetFileName(root).Length > 0, "Invalid installation root");
        using var gate = new InstallationLease(root);
        if (command == "recovery-status")
            return OperationJournal.Inspect(root, Binding(source));
        if (command == "recover")
        {
            var recovered = await OperationJournal.RecoverAsync(
                root,
                Binding(source),
                request.ExpectedPlan,
                request.ConfirmRecovery,
                control,
                request.CloseApplications,
                log
            );
            string recoveredState = Path.Combine(root, ".wpilib-manager.json");
            if (File.Exists(recoveredState))
            {
                recovered["shortcuts"] = ShortcutIntegration.TryRefresh(
                    root,
                    InstallationState.Read(recoveredState)["packages"]!.AsObject(),
                    log
                );
            }
            recovered["maven_metadata"] = MavenMetadata.TryRefresh(
                root,
                File.Exists(recoveredState)
                    ? InstallationState.Read(recoveredState)["packages"]!.AsObject()
                    : new JsonObject(),
                log
            );
            return recovered;
        }
        OperationJournal.Guard(root);
        var statePath = Path.Combine(root, ".wpilib-manager.json");
        var state = File.Exists(statePath) ? InstallationState.Read(statePath) : null;
        if (state is not null)
        {
            Archive.Require(
                JsonNode.DeepEquals(state["binding"], Binding(source)),
                "Installation belongs to a different bootstrap trust/scope"
            );
        }
        else if (command != "refresh-maven-metadata")
        {
            InstallationDestination.RequireFresh(root);
        }
        // Qt owns the installed inventory. The manager state records trust and package
        // provenance, but cannot substitute for what the worker actually installed.
        var installed = Files.Inventory(root);
        Archive.Require(
            installed.Count == 0 || state is not null,
            "Remove the unmanaged Qt installation from this folder before installing"
        );
        if (command == "refresh-maven-metadata")
        {
            Archive.Require(Directory.Exists(root), "Installation root does not exist");
            Archive.Require(
                request.Bundle is null
                    && request.Packages.Count == 0
                    && request.Assets.Count == 0
                    && request.Profile is null
                    && !request.Online
                    && !request.Cached
                    && request.DownloadAssets is null,
                "Maven metadata refresh uses only the local maven directory"
            );
            return MavenMetadata.Refresh(
                root,
                state is null ? new JsonObject() : InstalledRecords(state, installed),
                request.ReplaceMavenMetadata,
                cancellationToken
            );
        }
        if (command is "check-manager-update" or "prepare-manager-update" or "update-manager")
        {
            Archive.Require(
                state is not null,
                "Install workloads before updating the retained manager"
            );
            _ = InstalledRecords(state, installed);
            return await ManagerMaintenance.Execute(request, root, source, state!, log, control);
        }
        if (command == "linux-sandbox-policy")
        {
            Archive.Require(state is not null, "No managed installation");
            Archive.Require(
                request.Packages.Count == 0
                    && request.Assets.Count == 0
                    && request.Profile is null
                    && request.Bundle is null
                    && !request.Online
                    && !request.Cached,
                "Sandbox policy preparation uses only committed local inventory"
            );
            return LinuxSandboxPolicy.Describe(root, InstalledRecords(state, installed));
        }
        if (command == "refresh-shortcuts")
        {
            Archive.Require(state is not null, "No managed installation");
            Archive.Require(
                request.Packages.Count == 0
                    && request.Profile is null
                    && request.Bundle is null
                    && !request.Online
                    && !request.Cached,
                "Shortcut refresh uses only committed local inventory"
            );
            return new JsonObject
            {
                ["status"] = "ok",
                ["shortcuts"] = ShortcutIntegration.TryRefresh(
                    root,
                    InstalledRecords(state, installed),
                    log
                ),
            };
        }
        if (command is "authorize-shared-shortcuts" or "refresh-shared-shortcuts")
        {
            Archive.Require(
                OperatingSystem.IsWindows() && state is not null && ReleaseYearFolder() is not null,
                "Shared shortcuts require an installed Windows release"
            );
            Archive.Require(
                request.Bundle is null
                    && request.Packages.Count == 0
                    && request.Assets.Count == 0
                    && request.Profile is null
                    && !request.Online
                    && !request.Cached,
                "Shared shortcuts use only installed inventory"
            );
            if (command == "authorize-shared-shortcuts")
            {
                // The elevated child takes its own lease and revalidates committed inventory.
                // Retaining this lease while waiting would prevent that child from starting.
                gate.Dispose();
                var elevation = new ProcessStartInfo(AppPath(root))
                {
                    UseShellExecute = true,
                    Verb = "runas",
                };
                foreach (
                    string arg in new[] { "--command", "refresh-shared-shortcuts", "--root", root }
                )
                    elevation.ArgumentList.Add(arg);
                using var helper = Process.Start(elevation)
                    ?? throw new IOException("Administrator authorization canceled");
                await helper.WaitForExitAsync(cancellationToken);
                Archive.Require(helper.ExitCode == 0, "Shared shortcut setup failed");
                return new JsonObject { ["status"] = "ok" };
            }
            var shared = ShortcutIntegration.Refresh(
                root,
                InstalledRecords(state, installed),
                ReleaseYearFolder()!,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                programs: Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                desktop: Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            );
            Archive.Require(
                Files.Text(shared["status"]) == "ok",
                "Changed shared shortcuts were preserved"
            );
            return shared;
        }
        if (command is "launch-documentation" or "reveal-editor")
        {
            Archive.Require(
                request.Bundle is null
                    && request.Packages.Count == 0
                    && request.Assets.Count == 0
                    && request.Profile is null
                    && !request.Online
                    && !request.Cached,
                "Documentation launch uses only installed inventory"
            );
            var records = InstalledRecords(state, installed);
            string page;
            if (command == "reveal-editor")
            {
                Archive.Require(OperatingSystem.IsMacOS(), "Finder is available only on macOS");
                var editor = records["org.wpilib.vscode"]?.AsObject()
                    ?? throw new IOException("Install Visual Studio Code first");
                _ = EditorIntegration.Owned(
                    root,
                    editor,
                    "vscode/Visual Studio Code.app/Contents/MacOS/Code"
                );
                page = RecoveryFiles.Under(root, "vscode/Visual Studio Code.app");
            }
            else
            {
                var documentation = records["org.wpilib.docs.guide"]?.AsObject()
                    ?? throw new IOException("Install the WPILib user guide first");
                page = EditorIntegration.Owned(
                    root,
                    documentation,
                    "documentation/guide/index.html"
                );
            }
            var browser = new ProcessStartInfo { UseShellExecute = OperatingSystem.IsWindows() };
            if (OperatingSystem.IsWindows())
                browser.FileName = page;
            else
            {
                browser.StartDetached = true;
                browser.FileName = OperatingSystem.IsMacOS()
                    ? "/usr/bin/open"
                    : "/usr/bin/xdg-open";
                if (command == "reveal-editor")
                    browser.ArgumentList.Add("-R");
                browser.ArgumentList.Add(page);
                browser.Environment.Remove("LD_LIBRARY_PATH");
                NetworkTransport.RemoveCredentialEnvironment(browser);
                Processes.ProcessHandles.OnlyStandard(browser);
            }
            using var opened = Process.Start(browser)
                ?? throw new IOException(
                    "Could not open the installed documentation or editor folder"
                );
            return new JsonObject { ["status"] = "ok" };
        }
        if (command == "list")
        {
            return new JsonObject
            {
                ["status"] = "ok",
                ["inventory"] = Files.Json(installed),
                ["installation"] = root,
                ["catalog_kind"] = "installed",
                ["packages"] = InstalledRecords(state, installed),
                ["profiles"] = MaintenanceProfiles.Load(root, state, source, log),
                ["updates"] = new JsonArray(),
            };
        }
        if (
            command == "launch-editor"
            || ToolIntegration.Names.Any(name => command == "launch-" + name)
        )
        {
            Archive.Require(
                request.Bundle is null
                    && request.Assets.Count == 0
                    && request.Packages.Count == 0
                    && request.Profile is null
                    && !request.Online
                    && !request.Cached,
                "Launch uses the installed application and does not accept package or source options"
            );
            var records = InstalledRecords(state, installed);
            if (command == "launch-editor" && records["org.wpilib.vscode.wpilib"] is not null)
                Archive.Require(
                    ReleaseYearFolder() is { } year
                        && root
                            == Path.GetFullPath(
                                InstallationDestination.ForRelease(
                                    year,
                                    Target.Split('-')[0],
                                    Environment.GetFolderPath(
                                        Environment.SpecialFolder.UserProfile
                                    ),
                                    Environment.GetEnvironmentVariable("PUBLIC"),
                                    Environment.GetEnvironmentVariable("XDG_DATA_HOME")
                                )
                            ),
                    "The WPILib editor requires the release's fixed installation root"
                );
            string identity = Storage.Hash(System.Text.Encoding.UTF8.GetBytes(root))[..24];
            string profile = RecoveryFiles.Under(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                command == "launch-editor"
                    ? ".wpilib-manager/editor/" + identity
                    : ".wpilib-manager/tools/" + identity + "/" + command[7..]
            );
            var start =
                command == "launch-editor"
                    ? EditorIntegration.Prepare(root, records, profile)
                    : ToolIntegration.Prepare(root, records, command[7..], profile);
            cancellationToken.ThrowIfCancellationRequested();
            using var process = Process.Start(start)
                ?? throw new IOException("Could not start the installed application");
            return new JsonObject
            {
                ["status"] = "ok",
                ["application"] = command == "launch-editor" ? "Visual Studio Code" : command[7..],
                ["process_id"] = process.Id,
            };
        }
        Archive.Require(
            command
                is "verify"
                    or "check-updates"
                    or "install"
                    or "update"
                    or "remove"
                    or "uninstall"
                    or "clean-cache",
            "Unsupported command"
        );
        Archive.Require(
            !(request.Online || request.Cached) || request.Bundle is null,
            "Choose online or offline media"
        );
        Archive.Require(
            !request.Cached || request.DownloadAssets != true,
            "Verified online cache cannot be combined with upstream downloads"
        );
        if (command == "clean-cache")
        {
            control.Stage(OperationStage.InspectingCache);
            InstalledRecords(state, installed);
            var inventory = Files.Json(installed);
            return preview
                ? CacheCleanup.Plan(root, inventory, cancellationToken)
                : CacheCleanup.Apply(
                    root,
                    inventory,
                    request.ExpectedPlan,
                    request.ConfirmCacheCleanup,
                    control,
                    log
                );
        }
        if (command is "remove" or "uninstall")
        {
            Archive.Require(state is not null, "No managed installation");
            Archive.Require(request.Profile is null, "Profiles are only valid for install");
            var before = InstalledRecords(state, installed);
            var selected = new HashSet<string>(
                command == "uninstall" ? installed.Keys : request.Packages,
                StringComparer.Ordinal
            );
            var remaining = PackageRemoval.Remaining(before, selected, command == "uninstall");
            var removalPlan = PlanPreview.Create(
                root,
                command,
                before,
                remaining,
                selected,
                state!["registry"]
            );
            InstallationPaths.Check(root, before, remaining, selected);
            if (selected.Count == 0)
            {
                // An already empty installation needs neither removal consent nor
                // a journal/worker. Still bind the no-op to the reviewed inventory:
                // another manager may have installed packages since the preview.
                removalPlan["storage"] = DiskSpace.Assess([]);
                if (preview)
                    return removalPlan;
                PlanPreview.RequireApproval(removalPlan, request.ExpectedPlan);
                return new JsonObject
                {
                    ["status"] = "ok",
                    ["inventory"] = Files.Json(installed),
                    ["changed"] = false,
                    ["manager"] = AppPath(root),
                    ["message"] = "No packages are installed; no changes were needed.",
                    ["maven_metadata"] = MavenMetadata.TryRefresh(root, before, log),
                };
            }
            removalPlan["storage"] = SpaceForOperation(
                root,
                command,
                null,
                before,
                selected,
                null,
                null,
                false,
                token: cancellationToken
            );
            var next = state.DeepClone().AsObject();
            next["packages"] = remaining;
            next["inventory"] = Files.Json(
                remaining.Select(p => new KeyValuePair<string, string>(
                    p.Key,
                    Files.Text(p.Value!["version"])
                ))
            );
            // Validate the prospective state before invoking the mutating worker.
            _ = InstallationState.Encode(next);
            if (preview)
            {
                return removalPlan;
            }
            PlanPreview.RequireApproval(removalPlan, request.ExpectedPlan);
            Archive.Require(request.AcceptLicenses, "Confirm removal with --accept-licenses");
            DiskSpace.RequireEnough(removalPlan["storage"]!.AsObject());
            await RunningApplications.CloseApproved(
                root,
                before,
                remaining,
                selected,
                request.CloseApplications,
                log,
                cancellationToken
            );
            using var journal = OperationJournal.Prepare(
                root,
                Binding(source),
                command,
                removalPlan,
                state,
                next,
                selected,
                null,
                cancellationToken
            );
            var removed = await RemoveInstalled(
                gate,
                root,
                command,
                selected,
                next["inventory"]!.AsObject(),
                journal,
                log,
                control
            );
            removed["maven_metadata"] = MavenMetadata.TryRefresh(root, remaining, log);
            removed["shortcuts"] = ShortcutIntegration.TryRefresh(root, remaining, log);
            return removed;
        }
        bool online =
            request.Online
            || request.Cached
            || request.Bundle is null && state?["last_source"]?.GetValue<string>() == "online";
        var onlineCache = Path.Combine(parent, "." + Path.GetFileName(root) + ".online");
        // Previews read only small metadata and can still report an installation
        // filesystem that is too full to hold a staging workspace.
        using var work = new Workspace(preview || command == "check-updates" ? null : parent);
        string? hash = null,
            snapshot = null;
        Bundle bundle;
        bool retainBundle = false;
        control.Stage(OperationStage.CheckingSource);
        using (new OperationTiming(log, "source"))
        {
            if (online)
            {
                bundle = await OnlinePackages.Load(
                    source,
                    onlineCache,
                    request.Cached || request.ReuseCatalogForPreview,
                    log,
                    cancellationToken,
                    workspaceParent: work.Path
                );
            }
            else
            {
                var path = request.Bundle;
                if (path is null)
                {
                    Archive.Require(state is not null, "Choose an offline bundle ZIP");
                    var oldHash = Files.Text(state!["bundle_sha256"]);
                    Archive.Require(
                        oldHash.Length == 64 && oldHash.All(char.IsAsciiHexDigit),
                        "Invalid cached bundle identity"
                    );
                    path = Path.Combine(root, ".wpilib-manager", oldHash + ".zip");
                }
                if (preview || command == "check-updates")
                {
                    // A preview authenticates metadata, not every unselected payload.
                    // Apply reopens the source and binds its freshly checked plan to approval.
                    using (var input = File.OpenRead(path))
                    {
                        DiskSpace.RequireEnough(
                            DiskSpace.Assess([
                                new SpaceRequest(
                                    "Offline bundle metadata",
                                    work.Path,
                                    DiskSpace.ExpandedZipBytes(input, metadataOnly: true)
                                ),
                            ])
                        );
                    }
                    snapshot = path;
                    retainBundle = request.Bundle is not null;
                    bundle = Bundle.Open(
                        path,
                        source,
                        log,
                        metadataOnly: true,
                        cancellationToken: cancellationToken,
                        workspaceParent: work.Path
                    );
                }
                else
                {
                    snapshot = Path.Combine(work.Path, "bundle.zip");
                    using (var input = File.OpenRead(path))
                    {
                        DiskSpace.RequireEnough(
                            DiskSpace.Assess([
                                new SpaceRequest(
                                    "Offline bundle verification",
                                    work.Path,
                                    checked(
                                        input.Length
                                        + DiskSpace.ExpandedZipBytes(
                                            input,
                                            metadataOnly: command != "verify"
                                        )
                                    )
                                ),
                            ])
                        );
                        input.Position = 0;
                        using var copyTimer = new OperationTiming(log, "bundle.copy-and-hash");
                        control.Stage(OperationStage.CopyingBundle, input.Length);
                        log("Copying offline bundle…");
                        hash = Files.CopyHashed(
                            input,
                            snapshot,
                            input.Length,
                            cancellationToken: cancellationToken,
                            copied: control.Advance
                        );
                        control.Stage(OperationStage.CheckingSource);
                    }
                    if (request.Bundle is null)
                    {
                        Archive.Require(
                            hash == Files.Text(state!["bundle_sha256"]),
                            "Cached bundle digest mismatch"
                        );
                    }
                    var retainedPath = Path.Combine(root, ".wpilib-manager", hash + ".zip");
                    retainBundle =
                        Path.GetFullPath(path) != Path.GetFullPath(retainedPath)
                        && (!File.Exists(retainedPath) || Files.Hash(retainedPath) != hash);
                    bundle = Bundle.Open(
                        snapshot,
                        source,
                        log,
                        metadataOnly: command != "verify",
                        cancellationToken: cancellationToken,
                        workspaceParent: work.Path
                    );
                }
            }
        }
        using (bundle)
        {
            control.Stage(OperationStage.Planning);
            var catalog = CatalogResult(root, bundle, installed, hash);
            cancellationToken.ThrowIfCancellationRequested();
            var updates = catalog["updates"]!.AsArray();
            if (command is "verify" or "check-updates")
            {
                return catalog;
            }

            Archive.Require(
                state is not null || command == "install",
                "Install packages before maintenance"
            );
            // Unrelated user files can survive a legacy removal or rollback.
            // RequireFresh rejects installer state; Check below rejects every
            // payload collision before Qt runs, including after staging.
            using var planningTimer = new OperationTiming(log, "planning");
            var before = InstalledRecords(state, installed);
            var selected = new HashSet<string>(request.Packages, StringComparer.Ordinal);
            if (request.Profile is not null)
            {
                Archive.Require(command == "install", "Profiles are only valid for install");
                var profile = bundle.Registry["profiles"]![request.Profile]?.AsArray()
                    ?? throw new IOException("Unknown profile");
                selected.UnionWith(profile.Select(Files.Text));
            }
            if (command == "update")
            {
                if (selected.Count == 0)
                {
                    selected.UnionWith(installed.Keys);
                }
                Archive.Require(
                    selected.All(installed.ContainsKey),
                    "Update requires installed components"
                );
                selected.IntersectWith(updates.Select(u => Files.Text(u!["id"])));
                if (selected.Count == 0)
                {
                    var unchanged = before;
                    var noChangePlan = PlanPreview.Create(
                        root,
                        command,
                        unchanged,
                        unchanged,
                        [],
                        bundle.Identity
                    );
                    noChangePlan["storage"] = DiskSpace.Assess([]);
                    if (preview)
                    {
                        return noChangePlan;
                    }
                    PlanPreview.RequireApproval(noChangePlan, request.ExpectedPlan);
                    catalog["message"] = "No newer packages; installed versions preserved";
                    catalog["changed"] = false;
                    catalog["maven_metadata"] = MavenMetadata.TryRefresh(root, before, log);
                    return catalog;
                }
            }
            Archive.Require(selected.Count > 0, "Select at least one package or profile");
            selected = bundle.Closure(selected);
            foreach (var id in selected)
            {
                if (installed.TryGetValue(id, out var version))
                {
                    Archive.Require(
                        Files.Version(Files.Text(bundle.Packages[id]!["version"]))
                            >= Files.Version(version),
                        "Older media cannot downgrade an installed package"
                    );
                }
            }
            foreach (var (id, version) in installed)
            {
                var offered = bundle.Packages[id]
                    ?? throw new IOException("Bundle omits installed component");
                Archive.Require(
                    Files.Version(Files.Text(offered["version"])) >= Files.Version(version),
                    "Bundle is older than the installation"
                );
            }
            var planned = before.DeepClone().AsObject();
            foreach (var id in selected)
            {
                var offered = bundle.Packages[id]!;
                if (
                    planned[id] is JsonNode old
                    && JsonNode.DeepEquals(old["version"], offered["version"])
                )
                {
                    Archive.Require(
                        JsonNode.DeepEquals(old, offered),
                        "Publisher changed a package without increasing its version"
                    );
                }
                planned[id] = offered.DeepClone();
            }
            // Validate the complete resulting package set, including unselected packages.
            // Download and verify every needed archive before invoking the mutating worker.
            Bundle.ValidatePlan(planned);
            InstallationPaths.Check(root, before, planned, selected, requireFresh: state is null);
            var next = new JsonObject
            {
                ["schema"] = 1,
                ["binding"] = Binding(source),
                ["bundle_sha256"] = hash is null
                    ? state?["bundle_sha256"]?.DeepClone()
                    : JsonValue.Create(hash),
                ["offline_registry"] = online
                    ? (state?["offline_registry"] ?? state?["registry"])?.DeepClone()
                    : bundle.Identity.DeepClone(),
                ["last_source"] = online ? "online" : "offline",
                ["registry"] = bundle.Identity.DeepClone(),
                ["inventory"] = Files.Json(
                    planned.Select(p => new KeyValuePair<string, string>(
                        p.Key,
                        Files.Text(p.Value!["version"])
                    ))
                ),
                ["packages"] = planned,
                ["profiles"] = bundle.Registry["profiles"]!.DeepClone(),
            };
            // Workload maintenance must not forget a separately authenticated
            // manager update or let older installation media replace that manager.
            if (state?[ManagerMaintenance.StateKey] is { } managerRelease)
            {
                next[ManagerMaintenance.StateKey] = managerRelease.DeepClone();
            }
            if (
                InstallationCompatibilityLink.Plan(
                    root,
                    state,
                    source["wpilib_year_folder"]?.GetValue<string>()
                ) is
                { } compatibilityLink
            )
                next[InstallationCompatibilityLink.StateKey] = compatibilityLink;
            // Check that the resulting state can be reopened before either the
            // preview or the mutating worker. A successful install must never
            // leave its next maintenance invocation unable to read the state.
            _ = InstallationState.Encode(next);
            var plan = PlanPreview.Create(
                root,
                command,
                before,
                planned,
                selected,
                bundle.Identity
            );
            plan["archive_prerequisites"] = ExternalAssets.Prerequisites(
                bundle.RequiredFiles(selected),
                onlineCache,
                request.Assets,
                !request.Cached && (online || request.DownloadAssets == true)
            );
            plan["storage"] = SpaceForOperation(
                root,
                command,
                bundle,
                before,
                selected,
                snapshot,
                hash,
                state is null,
                onlineCache,
                assets: request.Assets,
                retainBundle: retainBundle,
                includeSnapshot: preview,
                token: cancellationToken
            );
            if (preview)
            {
                return plan;
            }
            planningTimer.Dispose();
            PlanPreview.RequireApproval(plan, request.ExpectedPlan);
            Archive.Require(
                request.AcceptLicenses,
                "Review and explicitly accept package licenses before applying changes"
            );
            DiskSpace.RequireEnough(plan["storage"]!.AsObject());
            control.Stage(OperationStage.PreparingPackages);
            var packageProgress = new PackageProgress(
                bundle
                    .RequiredFiles(selected)
                    .Where(file => online || file.External is not null)
                    .Select(file => file.Record),
                control
            );
            using (new OperationTiming(log, "payloads"))
            {
                if (online)
                {
                    await OnlinePackages.Materialize(
                        bundle,
                        selected,
                        onlineCache,
                        source,
                        request.Cached,
                        log,
                        request.Assets,
                        cancellationToken,
                        position: (file, bytes) => packageProgress.Report(file.Record, bytes)
                    );
                }
                else
                {
                    bundle.Materialize(selected, log, cancellationToken);
                    foreach (
                        var file in bundle
                            .RequiredFiles(selected)
                            .Where(f => f.External is not null)
                    )
                        await ExternalAssets.Materialize(
                            file,
                            onlineCache,
                            Storage.Under(bundle.Repositories[file.Publisher], file.Name),
                            request.Assets,
                            request.DownloadAssets == true,
                            source["allow_loopback_http"]?.GetValue<bool>() == true,
                            bundle.Registry["repositories"]![file.Publisher]!,
                            log,
                            cancellationToken,
                            position: bytes => packageProgress.Report(file.Record, bytes)
                        );
                }
            }
            // Recheck after downloads: a file may have appeared since the review.
            InstallationPaths.Check(root, before, planned, selected, requireFresh: state is null);
            DiskSpace.RequireEnough(
                SpaceForOperation(
                    root,
                    command,
                    bundle,
                    before,
                    selected,
                    snapshot,
                    hash,
                    state is null,
                    onlineCache,
                    includeTransfers: false,
                    retainBundle: retainBundle,
                    token: cancellationToken
                )
            );
            await RunningApplications.CloseApproved(
                root,
                before,
                planned,
                selected,
                request.CloseApplications,
                log,
                cancellationToken
            );
            log("Staging interrupted-operation recovery data…");
            using var stagingTimer = new OperationTiming(log, "recovery.stage");
            // All selected archives have been verified and staged. Close the ZIP
            // handle so Windows can transfer the owned snapshot into the journal.
            bundle.ReleaseArchive();
            using var journal = OperationJournal.Prepare(
                root,
                Binding(source),
                command,
                plan,
                state,
                next,
                selected,
                retainBundle ? snapshot : null,
                cancellationToken,
                takeBundleOwnership: true
            );
            stagingTimer.Dispose();
            InstallationPaths.Check(root, before, planned, selected, requireFresh: state is null);
            control.BeginApply();
            journal.Start();
            control.Stage(OperationStage.ApplyingPackages);
            using (new OperationTiming(log, "qt"))
            {
                await Qt(
                    gate,
                    root,
                    state is null,
                    command,
                    selected,
                    bundle.Repositories.Values,
                    journal.QtArguments,
                    log
                );
            }
            control.Stage(OperationStage.SavingInstallation);
            var after = Files.Inventory(root);
            foreach (var id in selected)
            {
                Archive.Require(
                    after.TryGetValue(id, out var v)
                        && v == Files.Text(bundle.Packages[id]!["version"]),
                    "Qt returned an unexpected component version"
                );
            }
            foreach (var (id, v) in installed)
            {
                if (!selected.Contains(id))
                {
                    Archive.Require(
                        after.TryGetValue(id, out var current) && current == v,
                        "Qt changed an unselected component"
                    );
                }
            }
            Archive.Require(
                JsonNode.DeepEquals(Files.Json(after), next["inventory"]),
                "Qt inventory differs from the approved package set"
            );
            // Save maintenance assets and new state only after the worker's inventory
            // matches the plan. Preserve the offline registry identity across online updates.
            using (new OperationTiming(log, "recovery.verify-and-commit"))
            {
                journal.Complete();
                journal.Commit();
            }
            log(
                "Completed. The installed manager and verified caches are retained for maintenance."
            );
            // Return the exact authenticated catalog used by this operation with
            // the resulting inventory. The GUI can refresh without another fetch
            // that might fail after a successful install or introduce a newer view.
            var completed = CatalogResult(root, bundle, after, hash);
            completed["changed"] = true;
            completed["manager"] = AppPath(root);
            completed["maven_metadata"] = MavenMetadata.TryRefresh(
                root,
                next["packages"]!.AsObject(),
                log
            );
            completed["shortcuts"] = ShortcutIntegration.TryRefresh(
                root,
                next["packages"]!.AsObject(),
                log
            );
            return completed;
        }
    }

    static JsonObject SpaceForOperation(
        string root,
        string command,
        Bundle? bundle,
        JsonObject before,
        IReadOnlySet<string> selected,
        string? snapshot,
        string? hash,
        bool fresh,
        string? onlineCache = null,
        bool includeTransfers = true,
        IReadOnlyList<string>? assets = null,
        bool retainBundle = true,
        bool includeSnapshot = false,
        CancellationToken token = default
    )
    {
        var parent = Path.GetDirectoryName(root)!;
        var temporary = parent;
        long newFiles = 0,
            backupFiles = 0,
            archives = 0,
            staging = 0,
            cache = 0;
        bool adding = command is "install" or "update";
        long Payload(JsonNode? package)
        {
            if (package is null)
                return 0;
            var records = package["file_records"]?.AsObject()
                ?? throw new IOException(
                    "The catalog lacks file sizes needed for storage planning"
                );
            long total = 0;
            foreach (var (_, record) in records)
            {
                var bytes =
                    Files.Text(record!["type"]) == "file" ? record["size"]!.GetValue<long>() : 0;
                Archive.Require(bytes >= 0, "Invalid storage file length");
                total = checked(total + bytes + 4096 + MacMetadata.StorageBytes(record!));
            }
            return total;
        }
        if (adding)
        {
            foreach (var id in selected)
            {
                newFiles = checked(newFiles + Payload(bundle!.Packages[id]));
                backupFiles = checked(backupFiles + Payload(before[id]));
            }
        }
        if (bundle is not null)
        {
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in bundle.RequiredFiles(adding ? selected : new HashSet<string>()))
            {
                var size = file.Record["size"]!.GetValue<long>();
                archives = checked(archives + size + 4096);
                var digest = Files.Text(file.Record["sha256"]);
                if (
                    includeTransfers
                    && (
                        bundle.Remote is not null
                        || bundle.HasUnstagedPayloads
                        || file.External is not null
                    )
                )
                    staging = checked(staging + size + 4096);
                if (
                    (bundle.Remote is not null || file.External is not null)
                    && includeTransfers
                    && hashes.Add(digest)
                    && (
                        !File.Exists(Path.Combine(onlineCache!, "objects", digest))
                        || file.External is not null && assets is { Count: > 0 }
                    )
                )
                {
                    // Incomplete resumable files are deliberately not credited.
                    cache = checked(cache + size + 4096);
                }
            }
        }
        long Expanded(string resource)
        {
            using var input = Resource(resource)
                ?? throw new IOException("Missing private worker resource");
            return DiskSpace.ExpandedZipBytes(input);
        }
        var engine = fresh ? Expanded("engine.zip") : 0;
        var runtime = OperatingSystem.IsLinux() ? Expanded("runtime.zip") : 0;
        var manager = command is "remove" or "uninstall"
            ? 0
            : new FileInfo(PublicApplication).Length;
        long retained = snapshot is not null && retainBundle ? new FileInfo(snapshot).Length : 0;
        var data = Path.Combine(root, ".wpilib-engine.dat");
        var maintenance = File.Exists(data) ? new FileInfo(data).Length : 0;
        var recoveryAssets = new List<string>();
        if (adding)
        {
            recoveryAssets.Add(Path.GetRelativePath(root, AppPath(root)).Replace('\\', '/'));
            if (OperatingSystem.IsMacOS())
                foreach (var (name, source) in MacManagerAssets.Collect(PublicApplication, root))
                {
                    recoveryAssets.Add(MacManagerAssets.Relative(name));
                    manager = checked(manager + new FileInfo(source).Length);
                }
            if (snapshot is not null && retainBundle)
                recoveryAssets.Add(".wpilib-manager/" + hash + ".zip");
        }
        var recoveryPaths = RecoverySnapshot.Paths(
            root,
            before,
            adding ? bundle!.Packages : new JsonObject(),
            selected,
            recoveryAssets,
            token
        );
        var recoveryBytes = RecoverySnapshot.StorageBytes(root, recoveryPaths, token);
        var mavenRestore = MavenArtifacts
            .Records(before)
            .Where(p => recoveryPaths.Contains(p.Key))
            .Select(p => checked(p.Value["size"]!.GetValue<long>() + 4096))
            .DefaultIfEmpty()
            .Max();
        // Keep old files until replacements succeed, allow a staging copy of new
        // payloads, and account for retained media plus atomic manager/data copies.
        // Files already staged during verification are reflected in available space.
        return DiskSpace.Assess([
            new SpaceRequest("Interrupted-operation recovery backup", parent, recoveryBytes),
            new SpaceRequest("Shared Maven artifact restoration", parent, mavenRestore),
            new SpaceRequest(
                "Installation and retained maintenance",
                root,
                checked(
                    newFiles
                    + backupFiles
                    + retained
                    + manager
                    + engine
                    + 2 * maintenance
                    + InstallationState.Limit
                )
            ),
            new SpaceRequest(
                "Private installation worker and archive cache",
                parent,
                checked(
                    engine
                    + runtime
                    + archives
                    + 2L * InstallationState.Limit
                    + manager
                    + 8L * 1024 * 1024
                )
            ),
            new SpaceRequest(
                "Temporary extraction and archive staging",
                temporary,
                checked(
                    newFiles
                    + staging
                    + (includeSnapshot && snapshot is not null ? new FileInfo(snapshot).Length : 0)
                )
            ),
            new SpaceRequest("Verified package archive cache", onlineCache ?? parent, cache),
        ]);
    }

    static JsonObject CatalogResult(
        string root,
        Bundle bundle,
        SortedDictionary<string, string> inventory,
        string? hash
    )
    {
        var updates = new JsonArray();
        foreach (var (id, version) in inventory)
        {
            if (
                bundle.Packages[id] is JsonNode package
                && Files.Version(Files.Text(package["version"])) > Files.Version(version)
            )
            {
                updates.Add(
                    (JsonNode)
                        new JsonObject
                        {
                            ["id"] = id,
                            ["installed"] = version,
                            ["available"] = package["version"]!.DeepClone(),
                        }
                );
            }
        }
        return new JsonObject
        {
            ["protocol_version"] = 1,
            ["status"] = "ok",
            ["installation"] = root,
            ["inventory"] = Files.Json(inventory),
            ["updates"] = updates,
            ["packages"] = bundle.Packages.DeepClone(),
            ["profiles"] = bundle.Registry["profiles"]!.DeepClone(),
            ["external_downloads"] = ExternalAssets.Downloads(bundle.RepositoryFiles),
            ["registry"] = bundle.Identity.DeepClone(),
            ["bundle_sha256"] = hash,
        };
    }

    static JsonObject InstalledRecords(
        JsonObject? state,
        SortedDictionary<string, string> inventory
    )
    {
        if (state is null)
        {
            return new JsonObject();
        }
        var saved = state["packages"]!.AsObject();
        Archive.Require(
            saved.Count == inventory.Count
                && inventory.All(p =>
                    saved[p.Key] is JsonNode record
                    && Files.Text(record["id"]) == p.Key
                    && Files.Text(record["version"]) == p.Value
                ),
            "Installed inventory differs from manager state; repair required"
        );
        return saved.DeepClone().AsObject();
    }

    static async Task<JsonObject> RemoveInstalled(
        InstallationLease gate,
        string root,
        string command,
        IReadOnlySet<string> selected,
        JsonObject expectedInventory,
        OperationJournal journal,
        Action<string> log,
        OperationControl control
    )
    {
        using var workspace = new Workspace(Path.GetDirectoryName(root)!);
        // Qt's installed operations own removal. An empty local repository keeps
        // maintenance independent of deleted caches and unavailable publishers.
        var repo = Path.Combine(workspace.Path, "empty-repository");
        Directory.CreateDirectory(repo);
        File.WriteAllText(
            Path.Combine(repo, "Updates.xml"),
            "<?xml version=\"1.0\"?><Updates></Updates>"
        );
        control.BeginApply();
        journal.Start();
        control.Stage(OperationStage.ApplyingPackages);
        if (selected.Count > 0)
        {
            await Qt(gate, root, false, "remove", selected, [repo], journal.QtArguments, log);
        }
        control.Stage(OperationStage.SavingInstallation);
        var inventory = Files.Json(Files.Inventory(root));
        Archive.Require(
            JsonNode.DeepEquals(inventory, expectedInventory),
            "Qt inventory differs from the approved removal plan"
        );
        journal.Complete();
        journal.Commit();
        return new JsonObject
        {
            ["status"] = "ok",
            ["inventory"] = inventory,
            ["changed"] = selected.Count > 0,
            ["manager"] = AppPath(root),
            ["message"] =
                command == "uninstall"
                    ? "All packages uninstalled. User files, the maintenance application and verified caches are retained."
                    : "Selected packages removed. Other packages, user files and the maintenance application are retained.",
        };
    }

    static string QtExecutable(string path) =>
        path.EndsWith(".app", StringComparison.Ordinal)
            ? Directory.GetFiles(Path.Combine(path, "Contents/MacOS")).Single()
            : path;

    static async Task Qt(
        InstallationLease gate,
        string root,
        bool fresh,
        string command,
        IEnumerable<string> selected,
        IEnumerable<string> repositories,
        IEnumerable<string> registrationArguments,
        Action<string> log
    )
    {
        var worker = Path.Combine(
            Path.GetDirectoryName(root)!,
            "." + Path.GetFileName(root) + ".operation",
            "qt-worker"
        );
        // Keep abandoned worker files with their journal. Recovery retires the
        // whole journal, preserving evidence without blocking the next operation.
        RecoveryFiles.Directory(Path.GetDirectoryName(worker)!);
        Archive.Require(
            RecoveryFiles.Attributes(worker) is null
                && !Directory.Exists(worker)
                && !File.Exists(worker),
            "Private Qt workspace already exists; an interrupted operation may need cleanup"
        );
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(worker);
        }
        else
        {
            Directory.CreateDirectory(worker, (UnixFileMode)448);
        }
        try
        {
            // Only private, authenticated working indexes are changed. Retained
            // inventory is normalized after the journal has captured its preimage,
            // so old installations also get exact selections with verified rollback.
            foreach (var repository in repositories)
                QtComponentTree.Flatten(Path.Combine(repository, "Updates.xml"), "PackageUpdate");
            if (!fresh)
                QtComponentTree.Flatten(Path.Combine(root, "components.xml"), "Package");
            var engine = EnginePath(root);
            if (fresh)
            {
                using var archive = Resource("engine.zip")!;
                Files.Extract(archive, worker, true);
                engine = Path.Combine(
                    worker,
                    OperatingSystem.IsWindows() ? "engine.exe"
                        : OperatingSystem.IsMacOS() ? "engine.app"
                        : "engine"
                );
            }
            var start = new ProcessStartInfo(QtExecutable(engine))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var urls = string.Join(
                ',',
                repositories.Select(p =>
                    new Uri(Path.GetFullPath(p) + Path.DirectorySeparatorChar).AbsoluteUri
                )
            );
            foreach (
                var arg in new[]
                {
                    "--set-temp-repository",
                    urls,
                    "--cache-path",
                    Path.Combine(worker, "qt-cache"),
                    "--type",
                    "package",
                    "--accept-licenses",
                    "--accept-messages",
                    "--confirm-command",
                    "--root",
                    root,
                    command,
                }
            )
            {
                start.ArgumentList.Add(arg);
            }
            foreach (var id in selected.Order(StringComparer.Ordinal))
            {
                start.ArgumentList.Add(id);
            }
            // Supported Qt internal key/value arguments override saved variables
            // and keep registration scoped to the identity reserved in the journal.
            foreach (var argument in registrationArguments)
                start.ArgumentList.Add(argument);
            start.Environment["QT_QPA_PLATFORM"] = "offscreen";
            // Match Qt's temporary allocations to the filesystem in the estimate.
            using var temporary = new Workspace(worker);
            start.Environment["TMPDIR"] = temporary.Path;
            start.Environment["TMP"] = temporary.Path;
            start.Environment["TEMP"] = temporary.Path;
            if (OperatingSystem.IsLinux())
            {
                // Keep Qt's private libraries separate from Avalonia and host graphics.
                // This environment belongs only to the worker process.
                var runtime = Path.Combine(worker, "runtime");
                using var archive = Resource("runtime.zip")!;
                Files.Extract(archive, runtime, true);
                start.Environment["LD_LIBRARY_PATH"] = Path.Combine(runtime, "lib");
                start.Environment["FONTCONFIG_FILE"] = Path.Combine(runtime, "share/fonts.conf");
                start.Environment["FONTCONFIG_PATH"] = Path.Combine(runtime, "share");
            }
            log("Applying " + command + ": " + string.Join(", ", selected));
            using var process = gate.StartWorker(start);
            async Task Drain(StreamReader reader)
            {
                while (await reader.ReadLineAsync() is string line)
                {
                    log(line);
                }
            }
            var output = Drain(process.StandardOutput);
            var errors = Drain(process.StandardError);
            OperationJournal.WorkerStarted?.Invoke(process);
            await Task.WhenAll(output, errors, process.WaitForExitAsync());
            Archive.Require(
                process.ExitCode == 0,
                "Qt operation failed; previous bundle cache retained. Inspect the installation before retrying."
            );
            var shortData = Path.Combine(root, ".dat");
            if (File.Exists(shortData))
            {
                Files.CopyAtomic(shortData, Path.Combine(root, ".wpilib-engine.dat"));
                File.Delete(shortData);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(worker, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
