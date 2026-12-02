using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal sealed partial class OperationJournal
{
    void VerifyRollbackAuthority()
    {
        var beginning = Load(FilePath("started.json"));
        Archive.Require(
            beginning.Count == 1
                && Files.Text(beginning["intent"]) == identity
                && RecoveryFiles.Attributes(FilePath("completed.json")) is null
                && Files.Text(intent["command"])
                    is "install"
                        or "update"
                        or "remove"
                        or "uninstall",
            "This interrupted operation does not authorize package rollback"
        );
        if (RecoveryFiles.Attributes(FilePath("restoring.json")) is not null)
        {
            var marker = Load(FilePath("restoring.json"));
            string attempt = Files.Text(marker["attempt"]);
            Archive.Require(
                marker.Count == 4
                    && Files.Text(marker["intent"]) == identity
                    && attempt.StartsWith("rollback-", StringComparison.Ordinal)
                    && Guid.TryParseExact(attempt[9..], "N", out _),
                "Invalid rollback preservation record"
            );
            var preservation = FilePath(attempt);
            RecoveryFiles.Directory(preservation);
            RecoverySnapshot.VerifySaved(preservation, Files.Text(marker["snapshot_sha256"]));
            string registration = RecoveryFiles.Under(preservation, "registration.json");
            Files.RejectLink(registration);
            Archive.Require(
                Storage.Hash(
                    Storage.ReadBounded(registration, 64 * 1024 * 1024, "preserved registration")
                ) == Files.Text(marker["registration_sha256"]),
                "Preserved registration changed"
            );
        }
    }

    JsonObject RollbackPackages()
    {
        var packages = BeforePackages.DeepClone().AsObject();
        foreach (var (id, value) in AfterPackages)
        {
            if (packages[id] is not JsonObject current)
                packages[id] = value!.DeepClone();
            else
                foreach (var (name, record) in value!["file_records"]!.AsObject())
                    if (current["file_records"]![name] is null)
                        current["file_records"]![name] = record!.DeepClone();
        }
        return packages;
    }

    JsonObject? RollbackRegistration()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var saved = intent["before_registration"]!.AsObject();
        var registrationIdentity = QtRegistration.RecordIdentity(saved);
        var current = RecoveryRegistration.Inspect(
            registrationIdentity.ProductId,
            registrationIdentity.AllUsers
        );
        if (Files.Text(current["kind"]) == "key")
        {
            // The durable pre-operation intent owns this exact reserved UUID.
            // Qt can stop before publishing either ownership string. Missing
            // strings are permitted; an existing conflicting string is not.
            var owner = current.DeepClone().AsObject();
            var values = owner["values"]!.AsObject();
            void Missing(string name, string value)
            {
                if (
                    values.Any(pair =>
                        string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)
                    )
                )
                    return;
                values[name] = new JsonObject
                {
                    ["type"] = 1u,
                    ["data"] = Convert.ToBase64String(Encoding.Unicode.GetBytes(value + "\0")),
                };
            }
            Missing("InstallLocation", root);
            Missing(
                "UninstallString",
                "\"" + Installation.EnginePath(root) + "\" --start-uninstaller"
            );
            QtRegistration.VerifyOwner(root, owner);
        }
        return current;
    }

    JsonObject RollbackPlan()
    {
        VerifyRollbackAuthority();
        return new JsonObject
        {
            ["files"] = RecoverySnapshot.PlanRestore(
                root,
                directory,
                Files.Text(intent["snapshot_sha256"])
            ),
            ["registration"] = RollbackRegistration(),
            ["running_applications"] = Directory.Exists(root)
                ? new JsonArray(
                    RunningApplications
                        .Describe(root, RollbackPackages(), new JsonObject(), Selected)
                        .OrderBy(entry => entry!["pid"]!.GetValue<int>())
                        .Select(entry => entry!.DeepClone())
                        .ToArray()
                )
                : new JsonArray(),
        };
    }

    JsonObject RollbackStorage(JsonObject plan) =>
        DiskSpace.Assess(
            RecoverySnapshot
                .RestoreAllocations(
                    root,
                    directory,
                    Files.Text(intent["snapshot_sha256"]),
                    plan["files"]!.AsObject()
                )
                .Append(
                    new SpaceRequest(
                        "Preserve interrupted registration",
                        directory,
                        checked(
                            Archive.Canonical(plan["registration"] ?? new JsonObject()).LongLength
                            + 8192
                        )
                    )
                )
        );

    async Task<string> Rollback(
        JsonObject reviewed,
        IEnumerable<string> closeApplications,
        Action<string> log,
        OperationControl control
    )
    {
        Archive.Require(
            JsonNode.DeepEquals(reviewed, RollbackPlan()),
            "Installation changed after rollback review"
        );
        DiskSpace.RequireEnough(RollbackStorage(reviewed));
        if (Directory.Exists(root))
            await RunningApplications.CloseApproved(
                root,
                RollbackPackages(),
                new JsonObject(),
                Selected,
                closeApplications,
                log,
                control.Token
            );
        log("Preserving interrupted files before restoring the original installation…");
        string attempt = "rollback-" + Guid.NewGuid().ToString("N");
        string preservation = FilePath(attempt);
        EnsureDirectory(preservation);
        string snapshot = Files.Text(intent["snapshot_sha256"]);
        string preservedHash = RecoverySnapshot.PreserveInterrupted(
            root,
            directory,
            snapshot,
            preservation,
            reviewed["files"]!.AsObject(),
            control.Token
        );
        Archive.Require(
            JsonNode.DeepEquals(reviewed["registration"], RollbackRegistration()),
            "Registration changed while preserving interrupted files"
        );
        var registrationBytes = Archive.Canonical(reviewed["registration"] ?? new JsonObject());
        DurableFile.Write(
            RecoveryFiles.Under(preservation, "registration.json"),
            registrationBytes
        );
        if (Directory.Exists(root))
            RunningApplications.RequireClosed(root, RollbackPackages(), new JsonObject(), Selected);
        control.BeginApply();
        control.Stage(OperationStage.SavingInstallation);
        Save(
            FilePath("restoring.json"),
            new JsonObject
            {
                ["intent"] = identity,
                ["attempt"] = attempt,
                ["snapshot_sha256"] = preservedHash,
                ["registration_sha256"] = Storage.Hash(registrationBytes),
            }
        );
        Checkpoint?.Invoke("rollback-preserved");
        RecoverySnapshot.Restore(root, directory, snapshot, preservation, preservedHash, point =>
            Checkpoint?.Invoke("rollback-" + point)
        );
        if (OperatingSystem.IsWindows())
            RecoveryRegistration.Restore(
                intent["before_registration"]!.AsObject(),
                reviewed["registration"]!.AsObject(),
                checkpoint: point => Checkpoint?.Invoke("rollback-" + point)
            );
        RecoverySnapshot.VerifyRestored(root, directory, snapshot);
        QtRegistration.VerifyPrepared(root, before is null, intent["before_registration"]);
        Archive.Require(
            StateHash == intent["before_sha256"]?.GetValue<string>()
                && RecoveryFiles.Fingerprint(root, Affected) == Files.Text(intent["before_files"])
                && RecoveryFiles.QtFingerprint(root) == Files.Text(intent["before_qt"]),
            "Rollback did not restore the original installation proof"
        );
        foreach (var (name, asset) in intent["assets"]!.AsObject())
            Archive.Require(
                JsonNode.DeepEquals(RecoveryFiles.Record(Target(name)), asset!["before"]),
                "A maintenance asset was not restored"
            );
        Save(
            RecoveryFiles.Under(preservation, "restored.json"),
            new JsonObject { ["intent"] = identity, ["snapshot_sha256"] = snapshot }
        );
        Checkpoint?.Invoke("rollback-verified");
        string archive = Location(root) + ".recovered-" + Guid.NewGuid().ToString("N");
        DurableFile.Move(directory, archive);
        retired = true;
        log("Original installation restored. Recovery copies are preserved at " + archive);
        return archive;
    }
}
