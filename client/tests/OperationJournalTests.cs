using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using Wpilib.Installer;

internal static class OperationJournalTests
{
    const string Id = "org.example.tool";
    static readonly JsonObject Binding = new() { ["registry_id"] = "recovery-fixture" };

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException(message);
    }

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }
        throw new IOException("Unsafe recovery was accepted");
    }

    sealed class Fixture : IDisposable
    {
        readonly Workspace work = new();
        readonly HashSet<Guid> registrations = [];
        readonly string? previousApplication = Environment.GetEnvironmentVariable(
            "WPILIB_MANAGER_APPLICATION"
        );
        public string Root { get; }
        public string Application { get; }
        public string Journal => Path.Combine(work.Path, ".installation.operation");
        public JsonObject State { get; }
        public JsonObject Plan =>
            PlanPreview.Create(
                Root,
                "install",
                new JsonObject(),
                State["packages"]!.AsObject(),
                [Id],
                State["registry"]
            );
        public string ResourceFile => Path.Combine(Root, "installerResources", Id, "license.txt");
        public string QtMarker =>
            OperatingSystem.IsMacOS()
                ? Path.Combine(Installation.EnginePath(Root), "Contents/Resources/installer.dat")
                : Path.Combine(Root, "installer.dat");
        public string QtExecutable =>
            OperatingSystem.IsMacOS()
                ? Path.Combine(Installation.EnginePath(Root), "Contents/MacOS/engine")
                : Installation.EnginePath(Root);

        public Fixture()
        {
            Root = Path.Combine(work.Path, "installation");
            Application = Installation.AppPath(Path.Combine(work.Path, "download"));
            Directory.CreateDirectory(Path.GetDirectoryName(Application)!);
            File.WriteAllText(Application, "fixture public application");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Application, (UnixFileMode)448);
            if (OperatingSystem.IsMacOS())
            {
                File.WriteAllText(
                    Path.Combine(
                        Path.GetDirectoryName(Path.GetDirectoryName(Application)!)!,
                        "Info.plist"
                    ),
                    "fixture plist"
                );
                var contents = Path.GetDirectoryName(Path.GetDirectoryName(Application)!)!;
                Directory.CreateDirectory(Path.Combine(contents, "_CodeSignature"));
                File.WriteAllText(
                    Path.Combine(contents, "_CodeSignature/CodeResources"),
                    "fixture seal"
                );
                File.WriteAllText(Path.Combine(contents, "CodeResources"), "fixture ticket");
            }
            Environment.SetEnvironmentVariable("WPILIB_MANAGER_APPLICATION", Application);
            var packages = new JsonObject
            {
                [Id] = new JsonObject
                {
                    ["id"] = Id,
                    ["name"] = "Fixture",
                    ["version"] = "1.0.0",
                    ["dependencies"] = new JsonObject(),
                    ["owned_files"] = new JsonArray("payload.txt"),
                    ["file_records"] = new JsonObject
                    {
                        ["payload.txt"] = new JsonObject
                        {
                            ["type"] = "file",
                            ["size"] = 3L,
                            ["sha256"] = Storage.Hash(Encoding.UTF8.GetBytes("new")),
                            ["executable"] = false,
                        },
                    },
                    ["licenses"] = new JsonArray(
                        new JsonObject { ["name"] = "Fixture license", ["text"] = "Test only" }
                    ),
                },
            };
            State = new JsonObject
            {
                ["schema"] = 1,
                ["binding"] = Binding.DeepClone(),
                ["packages"] = packages,
                ["inventory"] = new JsonObject { [Id] = "1.0.0" },
                ["registry"] = new JsonObject
                {
                    ["registry_id"] = "fixture",
                    ["registry_revision"] = 1,
                    ["registry_sha256"] = new string('a', 64),
                },
                ["offline_registry"] = new JsonObject { ["registry_revision"] = 1 },
                ["last_source"] = "offline",
                ["bundle_sha256"] = null,
            };
        }

        public OperationJournal Prepare(string? bundle = null, bool takeBundleOwnership = false) =>
            OperationJournal.Prepare(
                Root,
                Binding,
                "install",
                Plan,
                null,
                State,
                new HashSet<string> { Id },
                bundle,
                CancellationToken.None,
                takeBundleOwnership
            );

        public void QtFinished()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "payload.txt"), "new");
            File.WriteAllText(
                Path.Combine(Root, "components.xml"),
                "<Packages><Package><Name>"
                    + Id
                    + "</Name><Version>1.0.0</Version></Package></Packages>"
            );
            var engine = Installation.EnginePath(Root);
            if (OperatingSystem.IsMacOS())
            {
                engine = Path.Combine(engine, "Contents/MacOS/engine");
                Directory.CreateDirectory(Path.GetDirectoryName(engine)!);
                File.WriteAllText(
                    Path.Combine(Installation.EnginePath(Root), "Contents/Info.plist"),
                    "fixture Qt plist"
                );
            }
            File.WriteAllText(engine, "fixture Qt worker");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(engine, (UnixFileMode)448);
            File.WriteAllText(Path.Combine(Root, ".wpilib-engine.dat"), "fixture maintenance data");
            if (OperatingSystem.IsWindows())
                PublishRegistration(writeSettings: true);
            else
                File.WriteAllText(
                    Path.Combine(Root, ".wpilib-engine.ini"),
                    "fixture saved settings"
                );
            Directory.CreateDirectory(Path.GetDirectoryName(QtMarker)!);
            File.WriteAllText(QtMarker, "fixture installer marker");
            File.WriteAllText(Path.Combine(Root, "network.xml"), "<Network/>");
            Directory.CreateDirectory(Path.GetDirectoryName(ResourceFile)!);
            File.WriteAllText(ResourceFile, "fixture component license");
        }

        [SupportedOSPlatform("windows")]
        public Guid PublishRegistration(bool writeSettings = false)
        {
            var intentPath = Path.Combine(Journal, "intent.json");
            var id = File.Exists(intentPath)
                ? Guid.Parse(
                    Files.Text(
                        Storage.Object(intentPath)["body"]!["before_registration"]!["product_uuid"]
                    )
                )
                : Guid.NewGuid();
            using var hive = RegistryKey.OpenBaseKey(
                RegistryHive.CurrentUser,
                RegistryView.Registry64
            );
            string path = RecoveryRegistration.KeyPath(id);
            using (var existing = hive.OpenSubKey(path))
                Require(
                    existing is null || registrations.Contains(id),
                    "Fixture must not overwrite an unowned registry key"
                );
            using var key = hive.CreateSubKey(path, true);
            registrations.Add(id);
            key.SetValue("InstallLocation", Root);
            key.SetValue(
                "UninstallString",
                "\"" + Installation.EnginePath(Root) + "\" --start-uninstaller"
            );
            key.SetValue("DisplayName", "owned journal fixture");
            if (writeSettings)
                File.WriteAllText(
                    Path.Combine(Root, ".wpilib-engine.ini"),
                    QtSavedVariablesTests.Encode(
                        ("ProductUUID", id.ToString("B")),
                        ("AllUsers", "false")
                    )
                );
            return id;
        }

        public OperationJournal PrepareExisting()
        {
            Storage.Write(
                Path.Combine(Root, ".wpilib-manager.json"),
                InstallationState.Encode(State)
            );
            var packages = State["packages"]!.AsObject();
            var plan = PlanPreview.Create(
                Root,
                "update",
                packages,
                packages,
                [Id],
                State["registry"]
            );
            return OperationJournal.Prepare(
                Root,
                Binding,
                "update",
                plan,
                State,
                State,
                new HashSet<string> { Id },
                null,
                CancellationToken.None
            );
        }

        public JsonObject Inspect() => OperationJournal.Inspect(Root, Binding);

        public void Recover()
        {
            var plan = Inspect();
            Require(
                plan["can_finish"]!.GetValue<bool>(),
                "Completed operation was not recoverable"
            );
            using var control = new OperationControl();
            var result = OperationJournal.Recover(
                Root,
                Binding,
                Files.Text(plan["plan_id"]),
                true,
                control
            );
            Require(result["recovered"]!.GetValue<bool>(), "Recovery did not report completion");
            Require(
                !Inspect()["pending"]!.GetValue<bool>(),
                "Successful recovery left a pending operation"
            );
            if (OperatingSystem.IsMacOS())
                foreach (var (name, source) in MacManagerAssets.Collect(Application, Root))
                    Require(
                        File.ReadAllBytes(source)
                            .SequenceEqual(
                                File.ReadAllBytes(
                                    Path.Combine(Root, MacManagerAssets.Relative(name))
                                )
                            ),
                        "Recovery did not retain the macOS bundle signature and ticket"
                    );
            Require(
                JsonNode.DeepEquals(
                    InstallationState.Read(Path.Combine(Root, ".wpilib-manager.json")),
                    State
                ),
                "Recovery changed approved state or offline identity"
            );
        }

        public void Dispose()
        {
            OperationJournal.Checkpoint = null;
            Environment.SetEnvironmentVariable("WPILIB_MANAGER_APPLICATION", previousApplication);
            if (OperatingSystem.IsWindows())
            {
                using var hive = RegistryKey.OpenBaseKey(
                    RegistryHive.CurrentUser,
                    RegistryView.Registry64
                );
                foreach (var id in registrations)
                    hive.DeleteSubKeyTree(
                        RecoveryRegistration.KeyPath(id),
                        throwOnMissingSubKey: false
                    );
            }
            work.Dispose();
        }
    }

    static void VerifySnapshots()
    {
        using (var fixture = new Fixture())
        {
            fixture.QtFinished();
            File.WriteAllText(Path.Combine(fixture.Root, "payload.txt"), "user-modified original");
            using var journal = fixture.Prepare();
            var manifest = Storage.Object(Path.Combine(fixture.Journal, "snapshot.json"));
            var entries = manifest["entries"]!.AsObject();
            Require(
                entries.ContainsKey("payload.txt")
                    && entries.ContainsKey("components.xml")
                    && entries.ContainsKey(".wpilib-engine.ini")
                    && entries.ContainsKey("installerResources/" + Id + "/license.txt"),
                "Preparation omitted payload or Qt preimages"
            );
            var backup = Path.Combine(
                fixture.Journal,
                "snapshot-data",
                Storage.Hash(Encoding.UTF8.GetBytes("payload.txt"))
            );
            Require(
                File.ReadAllText(backup) == "user-modified original",
                "Snapshot restored publisher bytes instead of saving the user file"
            );
            File.AppendAllText(backup, "tampered");
            Reject(journal.Start);
            Require(
                !File.Exists(Path.Combine(fixture.Journal, "started.json")),
                "Tampered backup allowed Qt to start"
            );
            Require(
                !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                "Tampered backup authorized recovery"
            );
        }
        using (var fixture = new Fixture())
        {
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            journal.Complete();
            File.AppendAllText(Path.Combine(fixture.Journal, "snapshot.json"), " ");
            Require(
                !fixture.Inspect()["can_finish"]!.GetValue<bool>(),
                "Changed snapshot manifest authorized completion recovery"
            );
        }
    }

    static void VerifyMacMetadataProof()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }
        using var fixture = new Fixture();
        fixture.State["packages"]![Id]!["file_records"]!["payload.txt"]!["xattrs"] =
            MacMetadataTests.Attributes();
        using var journal = fixture.Prepare();
        journal.Start();
        fixture.QtFinished();
        var path = Path.Combine(fixture.Root, "payload.txt");
        Reject(journal.Complete); // Bytes and inventory match, but signed metadata is missing.
        Require(
            !File.Exists(Path.Combine(fixture.Journal, "completed.json")),
            "Missing metadata received a completion receipt"
        );
        MacMetadataTests.Set(path, MacMetadataTests.Attribute, MacMetadataTests.Value);
        journal.Complete();
        MacMetadataTests.Remove(path, MacMetadataTests.Attribute);
        Require(
            !fixture.Inspect()["can_finish"]!.GetValue<bool>(),
            "Changed signed metadata authorized recovery"
        );
        MacMetadataTests.Set(path, MacMetadataTests.Attribute, MacMetadataTests.Value);
        fixture.Recover();
    }

    static void VerifyMaintenanceProof()
    {
        // Missing files must fail before a receipt is issued, not only when they
        // disappear afterward. Even an empty inventory still needs maintenance.
        foreach (
            var name in new[]
            {
                "components.xml",
                ".wpilib-engine.dat",
                ".wpilib-engine.ini",
                "installer.dat",
                "executable",
            }
        )
        {
            using var fixture = new Fixture();
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            var path =
                name == "executable" ? fixture.QtExecutable
                : name == "installer.dat" ? fixture.QtMarker
                : Path.Combine(fixture.Root, name);
            File.Delete(path);
            Reject(journal.Complete);
            Require(
                !File.Exists(Path.Combine(fixture.Journal, "completed.json")),
                "Incomplete worker received a completion receipt"
            );
            Require(
                Files.Text(fixture.Inspect()["action"]) == "rollback"
                    && !fixture.Inspect()["can_finish"]!.GetValue<bool>(),
                "Incomplete worker did not require rollback"
            );
        }
        foreach (
            var change in new[]
            {
                "settings",
                "network",
                "resource",
                "resource-added",
                "resource-deleted",
                "resource-directory",
                "engine-deleted",
                "proof-version",
                "earlier-proof",
            }
        )
        {
            using var fixture = new Fixture();
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            journal.Complete();
            switch (change)
            {
                case "settings":
                    File.AppendAllText(
                        Path.Combine(fixture.Root, ".wpilib-engine.ini"),
                        "modified"
                    );
                    break;
                case "network":
                    File.AppendAllText(Path.Combine(fixture.Root, "network.xml"), "modified");
                    break;
                case "resource":
                    File.AppendAllText(fixture.ResourceFile, "modified");
                    break;
                case "resource-added":
                    File.WriteAllText(fixture.ResourceFile + ".extra", "new resource");
                    break;
                case "resource-deleted":
                    File.Delete(fixture.ResourceFile);
                    break;
                case "resource-directory":
                    Directory.CreateDirectory(
                        Path.Combine(fixture.Root, "installerResources", "extra")
                    );
                    break;
                case "engine-deleted":
                    File.Delete(fixture.QtExecutable);
                    break;
                case "proof-version":
                case "earlier-proof":
                    var path = Path.Combine(fixture.Journal, "intent.json");
                    var value = Storage.Object(path);
                    if (change == "earlier-proof")
                        value["body"]!["proof_version"] = 6;
                    else
                        value["body"]!.AsObject().Remove("proof_version");
                    value["sha256"] = Storage.Hash(Archive.Canonical(value["body"]!));
                    Storage.Write(path, Archive.Canonical(value));
                    break;
            }
            Require(
                !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                "Changed Qt proof authorized recovery: " + change
            );
            using var control = new OperationControl();
            Reject(() =>
                OperationJournal.Recover(fixture.Root, Binding, "anything", true, control)
            );
            Require(!control.HasStartedApplying, "Invalid Qt proof crossed the apply boundary");
        }
        using (var fixture = new Fixture())
        {
            // Optional network.xml must be covered even when initially absent.
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            var network = Path.Combine(fixture.Root, "network.xml");
            File.Delete(network);
            journal.Complete();
            Require(
                fixture.Inspect()["can_finish"]!.GetValue<bool>(),
                "Absent optional Qt settings blocked completion"
            );
            File.WriteAllText(network, "<Network/>");
            Require(
                !fixture.Inspect()["can_finish"]!.GetValue<bool>(),
                "New Qt settings escaped completion proof"
            );
        }
        if (!OperatingSystem.IsWindows())
        {
            foreach (
                var change in new[] { "resource-link", "resource-root-link", "executable-mode" }
            )
            {
                using var fixture = new Fixture();
                using var journal = fixture.Prepare();
                journal.Start();
                fixture.QtFinished();
                if (change == "resource-link")
                {
                    File.Delete(fixture.ResourceFile);
                    File.CreateSymbolicLink(fixture.ResourceFile, fixture.Application);
                }
                else if (change == "resource-root-link")
                {
                    var resources = Path.Combine(fixture.Root, "installerResources");
                    Directory.Delete(resources, true);
                    Directory.CreateSymbolicLink(
                        resources,
                        Path.GetDirectoryName(fixture.Application)!
                    );
                }
                else
                    File.SetUnixFileMode(fixture.QtExecutable, (UnixFileMode)384);
                Reject(journal.Complete);
                Require(
                    !File.Exists(Path.Combine(fixture.Journal, "completed.json")),
                    "Unsafe Qt maintenance received a receipt: " + change
                );
            }
        }
    }

    [SupportedOSPlatform("windows")]
    static void VerifyRegistration()
    {
        using (var fixture = new Fixture())
        {
            using var journal = fixture.Prepare();
            Guid id = fixture.PublishRegistration(); // No filesystem changes.
            Reject(journal.Start);
            Require(
                !File.Exists(Path.Combine(fixture.Journal, "started.json")),
                "A newly occupied GUID must not reach Qt"
            );
            using var hive = RegistryKey.OpenBaseKey(
                RegistryHive.CurrentUser,
                RegistryView.Registry64
            );
            hive.DeleteSubKeyTree(RecoveryRegistration.KeyPath(id));
            journal.Start();
            fixture.QtFinished();
            hive.DeleteSubKeyTree(RecoveryRegistration.KeyPath(id));
            Reject(journal.Complete);
            Require(
                !File.Exists(Path.Combine(fixture.Journal, "completed.json")),
                "A fresh install without registration received a completion receipt"
            );
            fixture.PublishRegistration();
            journal.Complete();
            string plan = Files.Text(fixture.Inspect()["plan_id"]);
            using var key = hive.OpenSubKey(RecoveryRegistration.KeyPath(id), true)!;
            key.SetValue("UserNote", "changed after completion");
            Require(
                !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                "Changed Windows registration authorized completion"
            );
            using var control = new OperationControl();
            Reject(() => OperationJournal.Recover(fixture.Root, Binding, plan, true, control));
            key.DeleteValue("UserNote");
            Require(
                Files.Text(fixture.Inspect()["plan_id"]) == plan,
                "Restored registration changed recovery plan"
            );
            fixture.Recover();
        }
        using (var fixture = new Fixture())
        {
            fixture.QtFinished();
            var identity = QtRegistration.SavedIdentity(fixture.Root);
            using var journal = fixture.PrepareExisting();
            Require(
                journal.QtArguments.Contains("ProductUUID=" + identity.ProductId.ToString("B")),
                "Existing installation identity was not passed to Qt"
            );
            using var hive = RegistryKey.OpenBaseKey(
                RegistryHive.CurrentUser,
                RegistryView.Registry64
            );
            using var key = hive.OpenSubKey(
                RecoveryRegistration.KeyPath(identity.ProductId),
                true
            )!;
            key.SetValue("UserNote", "changed after preparation");
            Reject(journal.Start);
            Require(
                !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                "Changed existing registration authorized prepared discard"
            );
            key.DeleteValue("UserNote");
            journal.Start();
            journal.Complete();
            fixture.Recover();
        }
        using (var fixture = new Fixture())
        {
            fixture.QtFinished();
            var identity = QtRegistration.SavedIdentity(fixture.Root);
            using var hive = RegistryKey.OpenBaseKey(
                RegistryHive.CurrentUser,
                RegistryView.Registry64
            );
            using var key = hive.OpenSubKey(
                RecoveryRegistration.KeyPath(identity.ProductId),
                true
            )!;
            key.SetValue("InstallLocation", fixture.Root + "-other");
            Reject(() => fixture.PrepareExisting());
            Require(
                !Directory.Exists(fixture.Journal),
                "Foreign registration was adopted into an active journal"
            );
        }
        Console.WriteLine(
            "Passed Windows registration reservation ownership and recovery proof checks"
        );
    }

    [SupportedOSPlatform("windows")]
    static void VerifyPublicationCapacity()
    {
        using var fixture = new Fixture();
        fixture.QtFinished();
        var id = QtRegistration.SavedIdentity(fixture.Root);
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var key = hive.OpenSubKey(RecoveryRegistration.KeyPath(id.ProductId), true)!;
        // The fixture has three values, with three publication values absent.
        for (int i = key.ValueCount; i < RecoveryRegistration.ValueCountLimit - 2; i++)
            key.SetValue("Foreign" + i, i);
        var original = RecoveryRegistration.Inspect(id.ProductId, id.AllUsers);
        Reject(() => fixture.PrepareExisting());
        Require(
            !Directory.Exists(fixture.Journal),
            "Capacity failure published an active operation"
        );
        Require(
            JsonNode.DeepEquals(original, RecoveryRegistration.Inspect(id.ProductId, id.AllUsers)),
            "Capacity failure changed the registration"
        );
        key.DeleteValue("Foreign" + (RecoveryRegistration.ValueCountLimit - 3));
        using var journal = fixture.PrepareExisting();
        journal.Start();
        journal.Complete();
        journal.Commit();
        var current = RecoveryRegistration.Inspect(id.ProductId, id.AllUsers);
        Require(
            current["values"]!.AsObject().Count == RecoveryRegistration.ValueCountLimit,
            "Publication did not fit the exact capture limit"
        );
        foreach (var (name, value) in original["values"]!.AsObject())
            if (
                name.StartsWith("Foreign")
                && name != "Foreign" + (RecoveryRegistration.ValueCountLimit - 3)
            )
                Require(
                    JsonNode.DeepEquals(value, current["values"]![name]),
                    "Publication changed a foreign value"
                );
        Console.WriteLine(
            "Passed native registration capacity preflight and exact-limit publication"
        );
        using var interrupted = new Fixture();
        using var pending = interrupted.Prepare();
        pending.Start();
        interrupted.QtFinished();
        var nextId = QtRegistration.SavedIdentity(interrupted.Root);
        using var nextKey = hive.OpenSubKey(RecoveryRegistration.KeyPath(nextId.ProductId), true)!;
        for (int i = nextKey.ValueCount; i < RecoveryRegistration.ValueCountLimit - 2; i++)
            nextKey.SetValue("Foreign" + i, i);
        var beforeRejection = RecoveryRegistration.Inspect(nextId.ProductId, nextId.AllUsers);
        Reject(pending.Complete);
        Require(
            !File.Exists(Path.Combine(interrupted.Journal, "completed.json")),
            "Capacity growth during Qt received a publishable completion receipt"
        );
        Require(
            JsonNode.DeepEquals(
                beforeRejection,
                RecoveryRegistration.Inspect(nextId.ProductId, nextId.AllUsers)
            ),
            "Completion capacity rejection changed registry values"
        );
    }

    [SupportedOSPlatform("windows")]
    static void VerifyPublicationOrder()
    {
        using var fixture = new Fixture();
        using var journal = fixture.Prepare();
        journal.Start();
        fixture.QtFinished();
        journal.Complete();
        var id = QtRegistration.SavedIdentity(fixture.Root);
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var key = hive.OpenSubKey(RecoveryRegistration.KeyPath(id.ProductId), true)!;
        // A desired value outside the authorized prefix is still an external edit.
        key.SetValue("ModifyPath", MaintenanceRegistration.Command(fixture.Root, "modify"));
        Require(
            !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
            "Out-of-order registration change was adopted as publication progress"
        );
        key.DeleteValue("ModifyPath");
        Require(
            fixture.Inspect()["can_finish"]!.GetValue<bool>(),
            "Restoring the receipt did not restore completion proof"
        );
        journal.Commit();
        var current = RecoveryRegistration.Inspect(id.ProductId, id.AllUsers);
        // A public registration from a preceding operation is a valid preimage.
        QtRegistration.Validate(fixture.Root, current, false);
        Console.WriteLine("Passed ordered public registration publication checks");
    }

    static void VerifyOriginalStateRecovery()
    {
        foreach (bool existing in new[] { false, true })
        {
            using var fixture = new Fixture();
            if (existing)
            {
                fixture.QtFinished();
                // The preimage must preserve user edits, not substitute the
                // publisher's original file hash when deciding to clear a record.
                File.WriteAllText(Path.Combine(fixture.Root, "payload.txt"), "custom before");
            }
            using var journal = existing ? fixture.PrepareExisting() : fixture.Prepare();
            journal.Start();
            var status = fixture.Inspect();
            Require(
                Files.Text(status["phase"]) == "original-intact"
                    && Files.Text(status["action"]) == "discard"
                    && !status["can_finish"]!.GetValue<bool>(),
                "An intact preimage after start did not offer safe record cleanup"
            );
            using var control = new OperationControl();
            Reject(() =>
                OperationJournal.Recover(
                    fixture.Root,
                    Binding,
                    Files.Text(status["plan_id"]),
                    false,
                    control
                )
            );
            Reject(() => OperationJournal.Recover(fixture.Root, Binding, "stale", true, control));
            Require(!control.HasStartedApplying, "Unreviewed original-state cleanup crossed apply");
            var result = OperationJournal.Recover(
                fixture.Root,
                Binding,
                Files.Text(status["plan_id"]),
                true,
                control
            );
            Require(
                Files.Text(result["action"]) == "discard" && !Directory.Exists(fixture.Journal),
                "Original-state cleanup did not retire the operation"
            );
            Require(
                Directory.Exists(fixture.Root) == existing,
                "Original-state cleanup changed the installation's presence"
            );
            if (existing)
                Require(
                    File.ReadAllText(Path.Combine(fixture.Root, "payload.txt")) == "custom before",
                    "Original-state cleanup changed payloads"
                );
        }
        foreach (string change in new[] { "payload", "marker", "registration" })
        {
            if (change == "registration" && !OperatingSystem.IsWindows())
                continue;
            using var fixture = new Fixture();
            using var journal = fixture.Prepare();
            journal.Start();
            var original = fixture.Inspect();
            if (change == "payload")
            {
                Directory.CreateDirectory(fixture.Root);
                File.WriteAllText(Path.Combine(fixture.Root, "user.txt"), "preserve");
            }
            else if (change == "marker")
                File.AppendAllText(Path.Combine(fixture.Journal, "started.json"), "corrupt");
            else if (OperatingSystem.IsWindows())
                fixture.PublishRegistration();
            Require(
                change == "marker"
                    ? !fixture.Inspect()["can_recover"]!.GetValue<bool>()
                    : Files.Text(fixture.Inspect()["action"]) == "rollback",
                "Changed state did not require verified rollback: " + change
            );
            using var control = new OperationControl();
            Reject(() =>
                OperationJournal.Recover(
                    fixture.Root,
                    Binding,
                    Files.Text(original["plan_id"]),
                    true,
                    control
                )
            );
            Require(
                !control.HasStartedApplying && Directory.Exists(fixture.Journal),
                "Rejected cleanup removed recovery evidence"
            );
            if (change == "payload")
                Require(
                    File.ReadAllText(Path.Combine(fixture.Root, "user.txt")) == "preserve",
                    "Rejected cleanup removed a user file"
                );
        }
        using (var fixture = new Fixture())
        {
            using var journal = fixture.Prepare();
            journal.Start();
            var original = fixture.Inspect();
            // Even an equivalent, valid receipt changes the reviewed evidence.
            File.AppendAllText(Path.Combine(fixture.Journal, "started.json"), "\n");
            var current = fixture.Inspect();
            Require(
                current["can_recover"]!.GetValue<bool>()
                    && Files.Text(current["plan_id"]) != Files.Text(original["plan_id"]),
                "Recovery consent was not bound to the start receipt"
            );
            using var control = new OperationControl();
            Reject(() =>
                OperationJournal.Recover(
                    fixture.Root,
                    Binding,
                    Files.Text(original["plan_id"]),
                    true,
                    control
                )
            );
            Require(!control.HasStartedApplying, "Changed receipt reused old recovery consent");
            OperationJournal.Recover(
                fixture.Root,
                Binding,
                Files.Text(current["plan_id"]),
                true,
                control
            );
        }
        Console.WriteLine(
            "Passed verified original-state recovery, consent and changed-state preservation"
        );
    }

    static void VerifyRollbackRecovery()
    {
        foreach (bool existing in new[] { false, true })
        foreach (
            string stop in new[]
            {
                "",
                "rollback-preserved",
                "rollback-file-published:payload.txt",
                "rollback-verified",
            }
        )
        {
            if (!existing && stop == "rollback-file-published:payload.txt")
                continue;
            using var fixture = new Fixture();
            if (existing)
            {
                fixture.QtFinished();
                File.WriteAllText(
                    Path.Combine(fixture.Root, "payload.txt"),
                    "actual original user edits"
                );
            }
            using var journal = existing ? fixture.PrepareExisting() : fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            File.WriteAllText(
                Path.Combine(fixture.Root, "payload.txt"),
                "interrupted bytes and later user edits"
            );
            File.WriteAllText(Path.Combine(fixture.Root, "components.xml"), "partial Qt metadata");
            var user = Path.Combine(fixture.Root, "user-project.txt");
            File.WriteAllText(user, "preserve user work");
            var plan = fixture.Inspect();
            Require(
                Files.Text(plan["action"]) == "rollback"
                    && plan["can_recover"]!.GetValue<bool>()
                    && !plan["can_finish"]!.GetValue<bool>(),
                "Partial Qt mutation did not offer verified rollback: "
                    + Files.Text(plan["message"])
            );
            using (var noConsent = new OperationControl())
                Reject(() =>
                    OperationJournal.Recover(
                        fixture.Root,
                        Binding,
                        Files.Text(plan["plan_id"]),
                        false,
                        noConsent
                    )
                );
            File.AppendAllText(Path.Combine(fixture.Root, "payload.txt"), " newer edit");
            using (var stale = new OperationControl())
                Reject(() =>
                    OperationJournal.Recover(
                        fixture.Root,
                        Binding,
                        Files.Text(plan["plan_id"]),
                        true,
                        stale
                    )
                );
            plan = fixture.Inspect();
            bool stopped = false;
            OperationJournal.Checkpoint = point =>
            {
                if (stop.Length > 0 && point == stop)
                {
                    stopped = true;
                    throw new IOException("simulated rollback stop");
                }
            };
            JsonObject? recovered = null;
            try
            {
                using var control = new OperationControl();
                recovered = OperationJournal.Recover(
                    fixture.Root,
                    Binding,
                    Files.Text(plan["plan_id"]),
                    true,
                    control
                );
            }
            catch (IOException) when (stopped) { }
            finally
            {
                OperationJournal.Checkpoint = null;
            }
            if (stop.Length > 0)
            {
                Require(stopped, "rollback stop was not reached: " + stop);
                plan = fixture.Inspect();
                Require(
                    Files.Text(plan["action"]) == "rollback",
                    "rollback resume must preserve its archives"
                );
                using var control = new OperationControl();
                recovered = OperationJournal.Recover(
                    fixture.Root,
                    Binding,
                    Files.Text(plan["plan_id"]),
                    true,
                    control
                );
            }
            string archive = Files.Text(recovered!["recovery_archive"]);
            Require(
                Files.Text(recovered["action"]) == "rollback"
                    && Directory.Exists(archive)
                    && !Directory.Exists(fixture.Journal),
                "verified rollback did not archive its evidence"
            );
            Require(
                File.ReadAllText(user) == "preserve user work",
                "rollback changed unowned user files"
            );
            if (existing)
                Require(
                    File.ReadAllText(Path.Combine(fixture.Root, "payload.txt"))
                        == "actual original user edits",
                    "rollback restored publisher bytes instead of actual original bytes"
                );
            else
                Require(
                    !File.Exists(Path.Combine(fixture.Root, "payload.txt")),
                    "fresh rollback retained a partially installed owned file"
                );
            string savedName = Storage.Hash(Encoding.UTF8.GetBytes("payload.txt"));
            Require(
                Directory
                    .EnumerateDirectories(archive, "rollback-*")
                    .Any(path =>
                        File.Exists(Path.Combine(path, "snapshot-data", savedName))
                        && File.ReadAllText(Path.Combine(path, "snapshot-data", savedName))
                            .Contains("newer edit", StringComparison.Ordinal)
                    ),
                "rollback lost post-interruption user edits"
            );
            Require(
                !fixture.Inspect()["pending"]!.GetValue<bool>(),
                "rollback left the installation blocked"
            );
        }
        Console.WriteLine(
            "Passed reviewed rollback, stale-consent rejection, archive preservation and journal restart contracts"
        );
    }

    static void VerifyManagerReplacementRecovery()
    {
        foreach (
            string interruption in new[]
            {
                "completed",
                OperatingSystem.IsMacOS() ? "manager-bundle-swapped" : "saved-application",
                "state-saved",
            }
        )
        {
            using var fixture = new Fixture();
            using (var install = fixture.Prepare())
            {
                install.Start();
                fixture.QtFinished();
                install.Complete();
                install.Commit();
            }
            File.WriteAllText(fixture.Application, "new independently authenticated manager");
            if (OperatingSystem.IsMacOS())
            {
                foreach (
                    var (_, source) in MacManagerAssets.Collect(fixture.Application, fixture.Root)
                )
                {
                    File.WriteAllText(source, "updated manager companion");
                }
            }
            var release = new JsonObject
            {
                ["version"] = "2027.0.0-alpha.8",
                ["sequence"] = 2L,
                ["entrypoint"] = new JsonObject
                {
                    ["sha256"] = RecoveryFiles.Record(fixture.Application)!["sha256"]!.DeepClone(),
                },
            };
            var after = fixture.State.DeepClone().AsObject();
            after[ManagerMaintenance.StateKey] = release.DeepClone();
            var plan = ManagerMaintenance.Plan(
                fixture.Root,
                fixture.State,
                release,
                RecoveryFiles.Record(Installation.AppPath(fixture.Root))
            );
            using (
                var journal = OperationJournal.Prepare(
                    fixture.Root,
                    Binding,
                    "update-manager",
                    plan,
                    fixture.State,
                    after,
                    new HashSet<string>(),
                    null,
                    CancellationToken.None
                )
            )
            {
                OperationJournal.Checkpoint = point =>
                {
                    if (point == interruption)
                    {
                        throw new IOException("Fixture manager replacement interruption");
                    }
                };
                Reject(() =>
                {
                    journal.Start();
                    journal.Complete();
                    journal.Commit();
                });
                OperationJournal.Checkpoint = null;
            }
            fixture.State[ManagerMaintenance.StateKey] = release.DeepClone();
            fixture.Recover();
            Require(
                JsonNode.DeepEquals(
                    RecoveryFiles.Record(fixture.Application),
                    RecoveryFiles.Record(Installation.AppPath(fixture.Root))
                ),
                "Manager replacement recovery did not retain the approved application"
            );
            Require(
                File.ReadAllText(Path.Combine(fixture.Root, "payload.txt")) == "new",
                "Manager replacement changed installed packages"
            );
        }
    }

    static void VerifyUpdatedManagerPreserved()
    {
        using var fixture = new Fixture();
        using (var journal = fixture.Prepare())
        {
            journal.Start();
            fixture.QtFinished();
            journal.Complete();
            journal.Commit();
        }
        var installedApplication = Installation.AppPath(fixture.Root);
        var managerRecord = RecoveryFiles.Record(installedApplication);
        var companionRecords = OperatingSystem.IsMacOS()
            ? MacManagerAssets
                .Collect(installedApplication, fixture.Root)
                .ToDictionary(pair => pair.Key, pair => RecoveryFiles.Record(pair.Value))
            : [];
        fixture.State[ManagerMaintenance.StateKey] = new JsonObject
        {
            ["version"] = "2027.0.0-alpha.8",
            ["sequence"] = 2L,
        };
        File.WriteAllText(fixture.Application, "different older installation media");
        if (OperatingSystem.IsMacOS())
        {
            foreach (var (_, source) in MacManagerAssets.Collect(fixture.Application, fixture.Root))
            {
                File.WriteAllText(source, "older bundle companion");
            }
        }
        using (var journal = fixture.PrepareExisting())
        {
            journal.Start();
            journal.Complete();
            journal.Commit();
        }
        Require(
            JsonNode.DeepEquals(RecoveryFiles.Record(installedApplication), managerRecord),
            "Package maintenance replaced a separately updated manager with older media"
        );
        if (OperatingSystem.IsMacOS())
        {
            foreach (
                var (name, source) in MacManagerAssets.Collect(installedApplication, fixture.Root)
            )
            {
                Require(
                    JsonNode.DeepEquals(RecoveryFiles.Record(source), companionRecords[name]),
                    "Package maintenance replaced an updated manager bundle companion"
                );
            }
        }
        Require(
            JsonNode.DeepEquals(
                InstallationState.Read(Path.Combine(fixture.Root, ".wpilib-manager.json")),
                fixture.State
            ),
            "Package maintenance lost the installed manager release"
        );
    }

    public static void Run()
    {
        foreach (bool owned in new[] { false, true })
        {
            using var fixture = new Fixture();
            var bundle = Path.Combine(Path.GetDirectoryName(fixture.Application)!, "bundle.zip");
            File.WriteAllText(bundle, "authenticated offline fixture");
            var hash = Files.Hash(bundle);
            fixture.State["bundle_sha256"] = hash;
            using var journal = fixture.Prepare(bundle, owned);
            Require(File.Exists(bundle) != owned, "Bundle ownership transfer was ignored");
            journal.Start();
            fixture.QtFinished();
            journal.Complete();
            // Recover after a completed worker: the moved snapshot must remain
            // available in the journal until retained maintenance is committed.
            fixture.Recover();
            Require(
                Files.Hash(Path.Combine(fixture.Root, ".wpilib-manager", hash + ".zip")) == hash,
                "Recovery did not retain the authenticated offline bundle"
            );
        }
        if (OperatingSystem.IsWindows())
        {
            VerifyRegistration();
            VerifyPublicationCapacity();
            VerifyPublicationOrder();
        }
        VerifySnapshots();
        VerifyOriginalStateRecovery();
        VerifyRollbackRecovery();
        VerifyManagerReplacementRecovery();
        VerifyUpdatedManagerPreserved();
        using (var fixture = new Fixture())
        {
            using (var journal = fixture.Prepare())
            {
                Require(
                    fixture.Inspect()["phase"]!.GetValue<string>() == "prepared",
                    "Prepared phase was lost"
                );
                Reject(() => OperationJournal.Guard(fixture.Root));
            }
            Require(
                !fixture.Inspect()["pending"]!.GetValue<bool>() && !Directory.Exists(fixture.Root),
                "Preparation cancellation changed installation or retained a journal"
            );
        }
        foreach (bool changed in new[] { false, true })
        {
            using var fixture = new Fixture();
            OperationJournal.Checkpoint = point =>
            {
                if (point == "prepared")
                    throw new IOException("Fixture termination before worker start");
            };
            Reject(() => fixture.Prepare());
            OperationJournal.Checkpoint = null;
            if (changed)
            {
                Directory.CreateDirectory(fixture.Root);
                File.WriteAllText(Path.Combine(fixture.Root, "payload.txt"), "user file");
            }
            var status = fixture.Inspect();
            Require(
                status["can_recover"]!.GetValue<bool>() == !changed,
                "Prepared recovery did not verify original files"
            );
            using var control = new OperationControl();
            if (changed)
                Reject(() =>
                    OperationJournal.Recover(
                        fixture.Root,
                        Binding,
                        Files.Text(status["plan_id"]),
                        true,
                        control
                    )
                );
            else
            {
                var result = OperationJournal.Recover(
                    fixture.Root,
                    Binding,
                    Files.Text(status["plan_id"]),
                    true,
                    control
                );
                Require(
                    Files.Text(result["action"]) == "discard"
                        && !Directory.Exists(fixture.Root)
                        && !fixture.Inspect()["pending"]!.GetValue<bool>(),
                    "Prepared recovery changed the installation"
                );
            }
        }
        var commitCheckpoints = new List<string>
        {
            "completed",
            "saved-application",
            "state-saved",
        };
        if (OperatingSystem.IsWindows())
            commitCheckpoints.AddRange([
                "registration-UninstallString",
                "registration-ModifyPath",
                "registration-DisplayIcon",
                "registration-NoModify",
                "registration-saved",
            ]);
        foreach (var checkpoint in commitCheckpoints)
        {
            using var fixture = new Fixture();
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            if (checkpoint == "completed")
                journal.Complete();
            else
            {
                journal.Complete();
                OperationJournal.Checkpoint = point =>
                {
                    if (point == checkpoint)
                        throw new IOException("Fixture termination boundary");
                };
                Reject(journal.Commit);
                OperationJournal.Checkpoint = null;
            }
            if (OperatingSystem.IsWindows() && checkpoint.StartsWith("registration-"))
            {
                var id = QtRegistration.SavedIdentity(fixture.Root);
                using var hive = RegistryKey.OpenBaseKey(
                    RegistryHive.CurrentUser,
                    RegistryView.Registry64
                );
                using var key = hive.OpenSubKey(RecoveryRegistration.KeyPath(id.ProductId), true)!;
                key.SetValue("UserNote", "preserve external change");
                Require(
                    !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                    "Partial registration publication adopted unrelated changes"
                );
                key.DeleteValue("UserNote");
            }
            File.Delete(fixture.Application); // Recovery must use independently staged bytes.
            var preview = fixture.Inspect();
            using (var control = new OperationControl())
            {
                Reject(() =>
                    OperationJournal.Recover(
                        fixture.Root,
                        Binding,
                        Files.Text(preview["plan_id"]),
                        false,
                        control
                    )
                );
                Reject(() =>
                    OperationJournal.Recover(fixture.Root, Binding, "stale-approval", true, control)
                );
                Require(!control.HasStartedApplying, "Invalid recovery consent crossed apply");
            }
            fixture.Recover();
            if (OperatingSystem.IsWindows())
            {
                var id = QtRegistration.SavedIdentity(fixture.Root);
                using var hive = RegistryKey.OpenBaseKey(
                    RegistryHive.CurrentUser,
                    RegistryView.Registry64
                );
                using var key = hive.OpenSubKey(RecoveryRegistration.KeyPath(id.ProductId))!;
                Require(
                    (string?)key.GetValue("UninstallString")
                        == MaintenanceRegistration.Command(fixture.Root, "uninstall")
                        && (string?)key.GetValue("ModifyPath")
                            == MaintenanceRegistration.Command(fixture.Root, "modify")
                        && (int?)key.GetValue("NoModify") == 0,
                    "Recovery did not publish public maintenance entry points"
                );
                // The original download was deliberately deleted above. Later
                // maintenance must stage the independently retained application.
                Environment.SetEnvironmentVariable(
                    "WPILIB_MANAGER_APPLICATION",
                    Installation.AppPath(fixture.Root)
                );
                using var upgrade = fixture.PrepareExisting();
                Require(
                    Files.Text(fixture.Inspect()["action"]) == "discard",
                    "Public registration blocked next maintenance"
                );
            }
        }
        using (var fixture = new Fixture())
        {
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished(); // Version numbers match, but no completed receipt exists.
            Require(
                !fixture.Inspect()["can_finish"]!.GetValue<bool>(),
                "Inventory alone authorized recovery"
            );
            using var control = new OperationControl();
            Reject(() =>
                OperationJournal.Recover(fixture.Root, Binding, "anything", true, control)
            );
            Require(
                !File.Exists(Path.Combine(fixture.Root, ".wpilib-manager.json")),
                "Unproven Qt completion was committed"
            );
        }
        VerifyMacMetadataProof();
        VerifyMaintenanceProof();
        foreach (
            var change in new[]
            {
                "payload",
                "maintenance",
                "application",
                "state",
                "scope",
                "path",
            }
        )
        {
            using var fixture = new Fixture();
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            journal.Complete();
            if (change == "payload")
                File.WriteAllText(Path.Combine(fixture.Root, "payload.txt"), "user edit");
            if (change == "maintenance")
                File.AppendAllText(Path.Combine(fixture.Root, ".wpilib-engine.dat"), "changed");
            if (change == "application")
            {
                Directory.CreateDirectory(
                    Path.GetDirectoryName(Installation.AppPath(fixture.Root))!
                );
                File.WriteAllText(Installation.AppPath(fixture.Root), "user file");
            }
            if (change == "state")
                File.AppendAllText(Path.Combine(fixture.Journal, "after.json"), " ");
            if (change == "scope")
                Require(
                    !OperationJournal.Inspect(
                        fixture.Root,
                        new JsonObject { ["registry_id"] = "another" }
                    )["can_recover"]!.GetValue<bool>(),
                    "Another trust scope accepted recovery"
                );
            else if (change == "path")
            {
                var path = Path.Combine(fixture.Journal, "intent.json");
                var value = Storage.Object(path);
                value["body"]!["assets"]!["../outside"] = new JsonObject();
                value["sha256"] = Storage.Hash(Archive.Canonical(value["body"]!));
                Storage.Write(path, Archive.Canonical(value));
                Require(
                    !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                    "Corrupt record authorized recovery"
                );
            }
            else if (change == "state")
                Require(
                    !fixture.Inspect()["can_recover"]!.GetValue<bool>(),
                    "Corrupt record authorized recovery"
                );
            else
                Require(
                    !fixture.Inspect()["can_finish"]!.GetValue<bool>(),
                    "Changed files were accepted for recovery"
                );
            Reject(() => OperationJournal.Guard(fixture.Root));
        }
        using (var fixture = new Fixture())
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fixture.Application, (UnixFileMode)292); // Read-only source.
            using var journal = fixture.Prepare();
            journal.Start();
            fixture.QtFinished();
            journal.Complete();
            journal.Commit();
            Require(
                !fixture.Inspect()["pending"]!.GetValue<bool>(),
                "Read-only maintenance asset prevented commit"
            );
        }
        var request = new Request
        {
            Command = "recover",
            Root = "/fixture",
            ExpectedPlan = "review",
            ConfirmRecovery = true,
        };
        var decoded = CoordinatorRequest.Decode(CoordinatorRequest.Encode(request));
        Require(
            decoded.ConfirmRecovery
                && decoded.ExpectedPlan == "review"
                && decoded.Command == "recover",
            "Private coordinator lost explicit recovery consent"
        );
        Require(
            CoordinatorFailure.Decode(
                CoordinatorFailure.Encode(new RecoveryRequiredException("/fixture"))
            )
                is RecoveryRequiredException { Root: "/fixture" },
            "Recovery guidance lost across coordinator boundary"
        );
        Console.WriteLine(
            "Passed operation intent, completion proof, consent, interrupted commit, original-media removal and tamper rejection contracts"
        );
    }
}
