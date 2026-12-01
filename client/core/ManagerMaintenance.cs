using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static class ManagerMaintenance
{
    internal const string StateKey = "manager_release";

    internal static string Cache(string root, JsonObject source)
    {
        string identity = Storage.Hash(
            Archive.Canonical(new JsonObject { ["root"] = root, ["source"] = source.DeepClone() })
        );
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string cache = RecoveryFiles.Under(home, ".wpilib-manager/updates/" + identity);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(cache);
        }
        else
        {
            Directory.CreateDirectory(cache, (UnixFileMode)448);
            Archive.Require(
                (File.GetUnixFileMode(cache) & (UnixFileMode)63) == 0,
                "Manager update cache must be private to this user"
            );
        }
        return cache;
    }

    internal static async Task<JsonObject> Execute(
        Request request,
        string root,
        JsonObject source,
        JsonObject state,
        Action<string> log,
        OperationControl control
    )
    {
        Archive.Require(
            request.Bundle is null
                && request.Packages.Count == 0
                && request.Assets.Count == 0
                && request.Profile is null
                && request.CloseApplications.Count == 0,
            "Manager updates do not accept package selections or media"
        );
        bool checking = request.Command == "check-manager-update";
        bool applying = request.Command == "update-manager";
        Archive.Require(
            checking || request.ConfirmManagerUpdate && request.ExpectedPlan is not null,
            "Review the manager update and explicitly approve restarting before continuing"
        );
        Archive.Require(
            !applying || request.Cached && !request.Online,
            "Manager replacement must use the previously authenticated handoff cache"
        );
        string cache = Cache(root, source);
        var catalog = await ManagerUpdates.Discover(
            source,
            Path.Combine(cache, "metadata"),
            request.Cached,
            log,
            control.Token
        );
        var release = catalog.Value.AsObject();
        ManagerUpdates.Validate(source, release, state[StateKey]);
        var plan = Plan(
            root,
            state,
            release,
            RecoveryFiles.Record(Installation.AppPath(root), control.Token)
        );
        if (checking)
        {
            return plan;
        }
        Archive.Require(
            Files.Text(plan["plan_id"]) == request.ExpectedPlan,
            "Manager update or installation changed; review it again"
        );
        Archive.Require(
            plan["changed"]!.GetValue<bool>(),
            "The approved manager release is already installed"
        );
        var record = release["artifacts"]!["application"]!;
        string archive = RecoveryFiles.Under(cache, Files.Text(record["sha256"]) + ".zip");
        string candidate = RecoveryFiles.Under(cache, "candidate-" + Files.Text(record["sha256"]));
        long expanded = checked(
            release["entrypoint"]!["size"]!.GetValue<long>() + 6L * Storage.Limit
        );
        DiskSpace.RequireEnough(
            DiskSpace.Assess([
                new SpaceRequest(
                    "Manager download and staging",
                    cache,
                    checked(record["size"]!.GetValue<long>() + expanded)
                ),
                new SpaceRequest(
                    "Manager replacement and recovery",
                    Path.GetDirectoryName(root)!,
                    checked(3 * expanded)
                ),
                new SpaceRequest("Manager staging verification", Path.GetTempPath(), expanded),
            ])
        );
        log("Verifying authenticated manager download");
        await ManagerUpdates.Download(
            source,
            catalog,
            Path.Combine(cache, "downloads"),
            archive,
            request.Cached,
            log,
            control.Token
        );
        if (!Directory.Exists(candidate))
        {
            string staging = candidate + ".staging-" + Guid.NewGuid().ToString("N");
            try
            {
                _ = ManagerUpdates.Stage(source, release, archive, staging, control.Token);
                DurableFile.Move(staging, candidate);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, true); // Only this invocation's unpublished extraction.
                }
            }
        }
        ManagerUpdates.VerifyStaged(source, release, archive, candidate, control.Token);
        string application = RecoveryFiles.Under(
            candidate,
            ManagerUpdates.Entrypoint(Installation.Target)
        );
        if (OperatingSystem.IsMacOS())
        {
            await VerifyMacSignature(application, source, control.Token);
        }
        if (!applying)
        {
            plan["candidate_application"] = application;
            return plan;
        }
        Archive.Require(
            string.Equals(
                RunningApplications.ComparisonRoot(Installation.PublicApplication),
                RunningApplications.ComparisonRoot(application),
                OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal
            ),
            "Manager replacement must run from the authenticated staged application"
        );
        var after = state.DeepClone().AsObject();
        after[StateKey] = release.DeepClone();
        using var journal = OperationJournal.Prepare(
            root,
            state["binding"]!.AsObject(),
            "update-manager",
            plan,
            state,
            after,
            new HashSet<string>(),
            null,
            control.Token
        );
        control.BeginApply();
        journal.Start();
        journal.Complete();
        journal.Commit();
        log("Manager update committed; installed packages are unchanged");
        return new JsonObject
        {
            ["status"] = "ok",
            ["version"] = release["version"]!.DeepClone(),
            ["installation"] = root,
        };
    }

    static async Task VerifyMacSignature(
        string application,
        JsonObject source,
        CancellationToken token
    )
    {
        string bundle = Path.GetDirectoryName(
            Path.GetDirectoryName(Path.GetDirectoryName(application)!)!
        )!;
        async Task<string> Run(string executable, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)
                ?? throw new IOException("Could not verify the macOS manager signature");
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromMinutes(1));
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                throw;
            }
            string result = await output + await errors;
            Archive.Require(
                process.ExitCode == 0,
                "macOS rejected the manager signature or notarization: " + result
            );
            return result;
        }
        await Run("/usr/bin/codesign", "--verify", "--deep", "--strict", bundle);
        // Disposable loopback fixture builds use ad-hoc signatures. Production
        // publication rejects that bootstrap policy and requires Developer ID.
        if (source["allow_loopback_http"]?.GetValue<bool>() != true)
        {
            await Run(
                "/usr/bin/codesign",
                "--verify",
                "--strict",
                "-R",
                "anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.13] exists",
                bundle
            );
            await Run("/usr/sbin/spctl", "--assess", "--type", "execute", bundle);
        }
    }

    internal static void RequireStateChange(
        JsonObject? before,
        JsonObject after,
        IEnumerable<string> selected,
        string? bundle
    )
    {
        Archive.Require(
            before is not null
                && after[StateKey] is JsonObject
                && !selected.Any()
                && bundle is null,
            "Manager replacement requires an existing installation and no package changes"
        );
        var expected = before!.DeepClone().AsObject();
        expected[StateKey] = after[StateKey]!.DeepClone();
        Archive.Require(
            JsonNode.DeepEquals(expected, after),
            "Manager update changed package state"
        );
    }

    internal static JsonObject Plan(
        string root,
        JsonObject state,
        JsonObject release,
        JsonNode? application
    )
    {
        var binding = new JsonObject
        {
            ["operation"] = "update-manager",
            ["installation"] = root,
            ["state_sha256"] = Storage.Hash(InstallationState.Encode(state)),
            ["application"] = application?.DeepClone(),
            ["release"] = release.DeepClone(),
        };
        return new JsonObject
        {
            ["protocol_version"] = 1,
            ["status"] = "ok",
            ["operation"] = "update-manager",
            ["installation"] = root,
            ["plan_id"] = Storage.Hash(Archive.Canonical(binding)),
            ["installed_version"] = state[StateKey]?["version"]?.DeepClone(),
            [StateKey] = release.DeepClone(),
            ["changed"] =
                !JsonNode.DeepEquals(state[StateKey], release)
                || application?["sha256"]?.GetValue<string>()
                    != Files.Text(release["entrypoint"]!["sha256"]),
        };
    }
}
