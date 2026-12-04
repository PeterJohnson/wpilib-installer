using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal static class MaintenanceProfiles
{
    internal static JsonObject Load(
        string root,
        JsonObject? state,
        JsonObject source,
        Action<string> log
    )
    {
        if (state is null)
            return new();
        try
        {
            if (state["profiles"] is JsonObject saved)
                return Validate(saved);
            // Older managers did not retain profile definitions in local state.
            // Authenticate only the small registry/manifest entries of retained media;
            // listing an installation never downloads or extracts package payloads.
            var hash = Files.Text(state["bundle_sha256"]);
            if (hash.Length != 64 || !hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
                return new();
            var path = RecoveryFiles.Under(root, ".wpilib-manager/" + hash + ".zip");
            if (!File.Exists(path))
                return new();
            Files.RejectLink(path);
            using var work = new Workspace();
            using var archive = new BundleArchive(path);
            archive.Metadata("registry.json", Path.Combine(work.Path, "registry.json"));
            archive.Metadata(
                "bundle-manifest.json",
                Path.Combine(work.Path, "bundle-manifest.json")
            );
            var identity = Archive.Authorize(source, work.Path);
            Archive.Require(
                JsonNode.DeepEquals(identity, state["offline_registry"] ?? state["registry"]),
                "Retained workload definitions differ from the installation's registry"
            );
            var profiles =
                Storage
                    .Object(Path.Combine(work.Path, "registry.json"))["signed"]
                    ?["registry"]?["profiles"] as JsonObject
                ?? throw new IOException("Retained registry omits workload profiles");
            return Validate(profiles);
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or System.Text.Json.JsonException
                        or InvalidOperationException
                        or FormatException
            )
        {
            log(
                "Workload definitions are unavailable locally. Check a package source to select workloads. "
                    + error.Message
            );
            return new();
        }
    }

    static JsonObject Validate(JsonObject profiles)
    {
        Archive.Require(profiles.Count <= 128, "Too many workload profiles");
        foreach (var (_, value) in profiles)
            Archive.Require(
                value is JsonArray ids
                    && ids.Count <= 4096
                    && ids.All(id =>
                        id is JsonValue v
                        && v.TryGetValue<string>(out var text)
                        && text.Length is > 0 and <= 256
                    ),
                "Invalid workload profile"
            );
        return profiles.DeepClone().AsObject();
    }
}
