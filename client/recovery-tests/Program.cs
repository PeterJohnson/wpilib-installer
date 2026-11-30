using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

if (args.Length != 1)
    throw new ArgumentException("Expected report path");
var report = new JsonObject
{
    ["runtime"] = RuntimeInformation.RuntimeIdentifier,
    ["checks"] = RecoveryCopyTests.Run(),
    ["status"] = "passed",
};
report["registration_checks"] = RecoveryRegistrationTests.Run();
report["structure_checks"] = RecoveryStructureTests.Run();
RecoverySnapshotTests.Run();
report["snapshot_contracts"] = "passed";
QtSavedVariablesTests.Run();
MaintenanceEntryTests.Run();
OperationJournalTests.Run();
report["journal_contracts"] = "passed";
File.WriteAllText(args[0], report.ToJsonString());
