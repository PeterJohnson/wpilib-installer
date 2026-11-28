using System.Text.Json.Nodes;
using Wpilib.Installer;

// No test framework/runtime is shipped with the application. These focused core
// contract checks run before the native build and complement process-level tests.
static JsonObject Package(string text) =>
    new()
    {
        ["id"] = "org.example.sdk",
        ["name"] = "SDK",
        ["version"] = "1.0.0",
        ["owned_files"] = new JsonArray("sdk.txt"),
        ["licenses"] = new JsonArray(
            (JsonNode)new JsonObject { ["name"] = "Terms", ["text"] = text }
        ),
    };

static void Require(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

static void Reject(Action action, string message)
{
    try
    {
        action();
    }
    catch (IOException)
    {
        return;
    }
    throw new Exception(message);
}

var package = Package("Original license terms");
LicenseMetadata.Validate(package["licenses"]);
LicenseMetadata.Validate(null);
LicenseMetadata.Validate(Package("Upstream page\fbreak")["licenses"]);
var packages = new JsonObject { ["org.example.sdk"] = package };
var catalog = new JsonObject
{
    ["registry_id"] = "test",
    ["registry_revision"] = 1,
    ["registry_sha256"] = "trusted-catalog",
    ["status"] = "verified-online",
};
var plan = PlanPreview.Create(
    "/installation",
    "install",
    new JsonObject(),
    packages,
    ["org.example.sdk"],
    catalog
);
Require(plan["licenses"]!.AsArray().Count == 1, "Plan must include the selected terms");
Require(
    Files.Text(plan["licenses"]![0]!["text"]) == "Original license terms",
    "Text changed during review"
);
Require(
    plan["licenses"]![0]!["available"]!.GetValue<bool>(),
    "New metadata must be available for review"
);
var originalId = Files.Text(plan["plan_id"]);
catalog["status"] = "verified-cache";
var cached = PlanPreview.Create(
    "/installation",
    "install",
    new JsonObject(),
    packages,
    ["org.example.sdk"],
    catalog
);
Require(Files.Text(cached["plan_id"]) == originalId, "Cache diagnostics changed approval");
package["licenses"]![0]!["text"] = "Changed license terms";
var changed = PlanPreview.Create(
    "/installation",
    "install",
    new JsonObject(),
    packages,
    ["org.example.sdk"],
    catalog
);
Reject(
    () => PlanPreview.RequireApproval(changed, originalId),
    "Changed terms reused an approved plan"
);
package.Remove("licenses");
var archived = LicenseMetadata.ForReview(packages, ["org.example.sdk"]);
Require(!archived[0]!["available"]!.GetValue<bool>(), "Missing archived text must be explicit");
Require(
    Files.Text(archived[0]!["text"]).Contains("does not include inline license text"),
    "Missing terms need clear explanation"
);

foreach (
    var invalid in new JsonNode[]
    {
        new JsonObject(),
        new JsonArray((JsonNode)new JsonObject { ["name"] = "Terms", ["text"] = "" }),
        new JsonArray(
            (JsonNode)
                new JsonObject
                {
                    ["name"] = "Terms",
                    ["text"] = "x",
                    ["markup"] = true,
                }
        ),
        new JsonArray(
            (JsonNode)
                new JsonObject { ["name"] = "Terms", ["text"] = new string('x', 256 * 1024 + 1) }
        ),
        new JsonArray((JsonNode)new JsonObject { ["name"] = "Terms", ["text"] = "hidden\0terms" }),
        new JsonArray(
            (JsonNode)new JsonObject { ["name"] = new string('é', 513), ["text"] = "Terms" }
        ),
        new JsonArray((JsonNode)new JsonObject { ["name"] = "Terms", ["text"] = "\ud800" }),
    }
)
{
    Reject(() => LicenseMetadata.Validate(invalid), "Invalid license metadata was accepted");
}
var tooMany = new JsonArray();
for (int i = 0; i < 257; i++)
    tooMany.Add((JsonNode)new JsonObject { ["name"] = "Terms", ["text"] = "Text" });
Reject(() => LicenseMetadata.Validate(tooMany), "Too many notices were accepted");
var tooLarge = new JsonArray();
for (int i = 0; i < 9; i++)
    tooLarge.Add(
        (JsonNode)new JsonObject { ["name"] = "Terms", ["text"] = new string('x', 256 * 1024) }
    );
Reject(() => LicenseMetadata.Validate(tooLarge), "Combined notice limit was ignored");
Console.WriteLine("Passed core plan approval and license contract checks");
