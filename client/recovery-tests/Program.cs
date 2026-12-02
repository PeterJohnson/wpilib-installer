using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

if (args.Length != 1 && !(args.Length == 2 && args[1] is "--copy-only" or "--standard-user"))
    throw new ArgumentException("Expected report path and optional --copy-only or --standard-user");
bool standardUser = args.Length == 2 && args[1] == "--standard-user";
if (standardUser && !OperatingSystem.IsWindows())
    throw new ArgumentException("The standard-user probe targets Windows");
var report = new JsonObject { ["runtime"] = RuntimeInformation.RuntimeIdentifier };
bool failed = false;
void Check(string name, Func<JsonNode> body)
{
    try
    {
        report[name] = body();
    }
    catch (Exception error)
    {
        failed = true;
        report[name] = new JsonObject { ["status"] = "failed", ["error"] = error.ToString() };
        Console.Error.WriteLine(name + ": " + error);
    }
}
Check("checks", RecoveryCopyTests.Run);
if (args.Length == 1 || standardUser)
{
    Check("registration_checks", RecoveryRegistrationTests.Run);
    Check("structure_checks", () => RecoveryStructureTests.Run(directoriesOnly: standardUser));
    Check("snapshot_contracts", () =>
    {
        RecoverySnapshotTests.Run();
        return JsonValue.Create("passed")!;
    });
    Check("journal_contracts", () =>
    {
        QtSavedVariablesTests.Run();
        MaintenanceEntryTests.Run();
        OperationJournalTests.Run();
        return JsonValue.Create("passed")!;
    });
}
else
    report["scope"] = "regular-file-copy-and-restore";
if (standardUser)
    report["scope"] =
        "standard-user file, directory, registration, snapshot and journal recovery; filesystem symlink creation excluded";
report["status"] = failed ? "failed" : "passed";
File.WriteAllText(args[0], report.ToJsonString());
Environment.ExitCode = failed ? 1 : 0;
