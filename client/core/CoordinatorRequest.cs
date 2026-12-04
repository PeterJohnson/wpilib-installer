using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static class CoordinatorRequest
{
    public static bool NeedsCoordinator(Request request) =>
        request.Command
            is "install"
                or "update"
                or "remove"
                or "uninstall"
                or "recover"
                or "update-manager";

    public static JsonObject Encode(Request request)
    {
        // This option belongs only to previews. Do not silently discard an
        // invalid CLI option when selecting fields for the mutation handoff.
        Archive.Require(request.Operation is null, "--operation requires --command plan");
        Archive.Require(
            !request.ReuseCatalogForPreview,
            "Catalog reuse requires an operation preview"
        );
        Archive.Require(
            !request.ConfirmLinuxSandboxSetup,
            "Sandbox setup approval requires the sandbox setup operation"
        );
        return new JsonObject
        {
            ["command"] = request.Command,
            ["root"] = request.Root,
            ["bundle"] = request.Bundle,
            ["packages"] = new JsonArray(
                request.Packages.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()
            ),
            ["assets"] = new JsonArray(
                request.Assets.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()
            ),
            ["profile"] = request.Profile,
            ["online"] = request.Online,
            ["download_assets"] = request.DownloadAssets,
            ["cached"] = request.Cached,
            ["accept_licenses"] = request.AcceptLicenses,
            ["close_applications"] = new JsonArray(
                request.CloseApplications.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()
            ),
            ["confirm_recovery"] = request.ConfirmRecovery,
            ["confirm_manager_update"] = request.ConfirmManagerUpdate,
            ["expected_plan"] = request.ExpectedPlan,
        };
    }

    public static Request Decode(JsonObject message)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal)
        {
            "command",
            "root",
            "bundle",
            "packages",
            "assets",
            "profile",
            "online",
            "download_assets",
            "cached",
            "accept_licenses",
            "close_applications",
            "confirm_recovery",
            "confirm_manager_update",
            "expected_plan",
        };
        Archive.Require(
            message.Count == fields.Count && message.All(p => fields.Contains(p.Key)),
            "Unsupported private coordinator request fields"
        );
        string? Text(string name, bool required = false)
        {
            var text = message[name]?.GetValue<string>();
            Archive.Require(
                (!required || !string.IsNullOrWhiteSpace(text)) && (text?.Length ?? 0) <= 32768,
                "Invalid private coordinator request value"
            );
            return text;
        }
        List<string> Items(string name)
        {
            var items = message[name]?.AsArray()
                ?? throw new IOException("Missing private coordinator selection");
            Archive.Require(items.Count <= 4096, "Private coordinator selection is too large");
            return items
                .Select(p =>
                {
                    var value = p?.GetValue<string>();
                    Archive.Require(
                        !string.IsNullOrEmpty(value) && value.Length <= 32768,
                        "Invalid private coordinator selection"
                    );
                    return value!;
                })
                .ToList();
        }
        var request = new Request
        {
            Command = Text("command", true),
            Root = Text("root", true)!,
            Bundle = Text("bundle"),
            Packages = Items("packages"),
            Assets = Items("assets"),
            Profile = Text("profile"),
            Online = message["online"]!.GetValue<bool>(),
            DownloadAssets = message["download_assets"]?.GetValue<bool>(),
            Cached = message["cached"]!.GetValue<bool>(),
            AcceptLicenses = message["accept_licenses"]!.GetValue<bool>(),
            CloseApplications = Items("close_applications"),
            ConfirmRecovery = message["confirm_recovery"]!.GetValue<bool>(),
            ConfirmManagerUpdate = message["confirm_manager_update"]!.GetValue<bool>(),
            ExpectedPlan = Text("expected_plan"),
        };
        Archive.Require(NeedsCoordinator(request), "Unsupported private coordinator operation");
        return request;
    }
}
