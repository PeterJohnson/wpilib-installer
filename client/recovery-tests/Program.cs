using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

if (args.Length != 1 && !(args.Length == 2 && args[1] == "--copy-only"))
    throw new ArgumentException("Expected report path");
var report = new JsonObject
{
    ["runtime"] = RuntimeInformation.RuntimeIdentifier,
    ["checks"] = RecoveryCopyTests.Run(),
    ["status"] = "passed",
};
if (args.Length == 2)
{
    report["scope"] = "regular-file-copy-and-restore";
    File.WriteAllText(args[0], report.ToJsonString());
    return;
}
report["registration_checks"] = RecoveryRegistrationTests.Run();
report["structure_checks"] = RecoveryStructureTests.Run();
RecoverySnapshotTests.Run();
report["snapshot_contracts"] = "passed";
QtSavedVariablesTests.Run();
MaintenanceEntryTests.Run();
OperationJournalTests.Run();
report["journal_contracts"] = "passed";
File.WriteAllText(args[0], report.ToJsonString());
