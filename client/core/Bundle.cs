using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public sealed record RepositoryFile(
    string Publisher,
    string Name,
    JsonNode Record,
    string? Package,
    JsonObject? External = null
);

public sealed class Bundle : IDisposable
{
    public Workspace Workspace { get; }
    public JsonObject Registry { get; }
    public JsonObject Identity { get; }
    public JsonObject Packages { get; } = new();
    public SortedDictionary<string, string> Repositories { get; } = new(StringComparer.Ordinal);
    public JsonObject? Remote { get; set; }
    public List<RepositoryFile> RepositoryFiles { get; } = [];
    BundleArchive? archive;
    readonly HashSet<string> materialized = new(StringComparer.Ordinal);

    public bool HasUnstagedPayloads => archive is not null;

    public IEnumerable<RepositoryFile> RequiredFiles(IReadOnlySet<string> selected) =>
        RepositoryFiles.Where(f => f.Package is null || selected.Contains(f.Package));

    Bundle(Workspace workspace, JsonObject registry, JsonObject identity)
    {
        Workspace = workspace;
        Registry = registry;
        Identity = identity;
    }

    public void Dispose()
    {
        archive?.Dispose();
        Workspace.Dispose();
    }

    internal void ReleaseArchive()
    {
        archive?.Dispose();
        archive = null;
    }

    public static Bundle Open(
        string path,
        JsonObject source,
        Action<string> log,
        bool metadataOnly = false,
        CancellationToken cancellationToken = default,
        string? workspaceParent = null
    )
    {
        var workspace = new Workspace(workspaceParent);
        BundleArchive? archive = null;
        try
        {
            log(metadataOnly ? "Verifying offline bundle metadata…" : "Verifying offline bundle…");
            cancellationToken.ThrowIfCancellationRequested();
            archive = new BundleArchive(path);
            var root = workspace.Path;
            archive.Metadata("registry.json", System.IO.Path.Combine(root, "registry.json"));
            archive.Metadata(
                "bundle-manifest.json",
                System.IO.Path.Combine(root, "bundle-manifest.json")
            );
            var identity = Archive.Authorize(source, root);
            var registry = Storage.Object(System.IO.Path.Combine(root, "registry.json"))["signed"]![
                "registry"
            ]!.AsObject();
            var manifest = Storage.Object(System.IO.Path.Combine(root, "bundle-manifest.json"))[
                "signed"
            ]!;
            Scope(manifest, registry);
            foreach (var (publisher, _) in registry["repositories"]!.AsObject())
            {
                Files.Safe(publisher);
                Archive.Require(!publisher.Contains('/'), "Invalid publisher");
                foreach (var name in new[] { "release.json", "Updates.xml" })
                {
                    var relative = "repos/" + publisher + "/" + name;
                    archive.Metadata(relative, Storage.Under(root, relative));
                }
            }
            var result = Load(
                workspace,
                root,
                registry,
                identity,
                manifest["repositories"]!.AsObject(),
                true,
                log,
                source["allow_loopback_http"]?.GetValue<bool>() == true
            );
            ExternalAssets.VerifyBundle(manifest, result);
            foreach (var file in result.RepositoryFiles)
            {
                var relative = "repos/" + file.Publisher + "/" + file.Name;
                if (file.External is not null)
                {
                    Archive.Require(
                        !archive.Contains(relative),
                        "External archive bytes must not be embedded in the bundle"
                    );
                }
                else
                {
                    archive.CheckRecord(relative, file.Record);
                    if (file.Name == "Updates.xml")
                    {
                        result.materialized.Add(relative);
                    }
                }
            }
            result.archive = archive;
            if (!metadataOnly)
            {
                result.Materialize(
                    result.Packages.Select(p => p.Key).ToHashSet(),
                    log,
                    cancellationToken
                );
            }
            return result;
        }
        catch
        {
            archive?.Dispose();
            workspace.Dispose();
            throw;
        }
    }

    public void Materialize(
        IReadOnlySet<string> selected,
        Action<string> log,
        CancellationToken cancellationToken = default
    )
    {
        if (archive is null)
        {
            return;
        }
        foreach (var file in RequiredFiles(selected).Where(f => f.External is null))
        {
            var relative = "repos/" + file.Publisher + "/" + file.Name;
            if (materialized.Contains(relative))
            {
                continue;
            }
            log("Verifying/extracting " + file.Publisher + "/" + file.Name);
            archive.Materialize(
                relative,
                Storage.Under(Repositories[file.Publisher], file.Name),
                file.Record,
                cancellationToken
            );
            materialized.Add(relative);
        }
    }

    public static void Scope(JsonNode value, JsonNode scope)
    {
        foreach (var field in new[] { "target", "season", "channel" })
        {
            Archive.Require(
                JsonNode.DeepEquals(value[field], scope[field]),
                "Scope mismatch: " + field
            );
        }
    }

    public static Bundle Load(
        Workspace workspace,
        string root,
        JsonObject registry,
        JsonObject identity,
        JsonObject references,
        bool metadataOnly,
        Action<string> log,
        bool development = false
    )
    {
        var result = new Bundle(workspace, registry, identity);
        var policies = registry["repositories"]!.AsObject();
        Archive.Require(policies.Count == references.Count, "Publisher set mismatch");
        var allowedOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (
            var (publisher, policyNode) in policies.OrderBy(x => x.Key, StringComparer.Ordinal)
        )
        {
            Files.Safe(publisher);
            Archive.Require(!publisher.Contains('/'), "Invalid publisher");
            var policy = policyNode!.AsObject();
            var allowed = policy["components"]!
                .AsArray()
                .Select(Files.Text)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var id in allowed)
            {
                Archive.Require(allowedOwners.Add(id), "Ambiguous component owner");
            }
            var repo = System.IO.Path.Combine(root, "repos", publisher);
            var envelope = Storage.Object(System.IO.Path.Combine(repo, "release.json"));
            var release = Archive.Signed(envelope, Files.Text(policy["public_key"]));
            Archive.Require(
                release["schema"]!.GetValue<int>() is 1 or 2
                    && Files.Text(release["publisher"]) == publisher
                    && JsonNode.DeepEquals(release["revision"], references[publisher]!["revision"])
                    && Storage.Hash(Archive.Canonical(envelope))
                        == Files.Text(references[publisher]!["sha256"]),
                "Release identity mismatch"
            );
            Archive.Require(
                release["revision"]!.GetValue<long>()
                    >= (policy["minimum_revision"]?.GetValue<long>() ?? 1),
                "Release below revision floor"
            );
            Scope(release, registry);
            ExternalAssets.ValidateRelease(release, policy, development);
            var external = release["external_files"]?.AsObject() ?? new JsonObject();
            var files = release["files"]!.AsObject();
            foreach (var (name, record) in files)
            {
                Files.Safe(name);
                var hash = Files.Text(record!["sha256"]);
                Archive.Require(
                    hash.Length == 64
                        && hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
                        && record["size"]!.GetValue<long>() >= 0,
                    "Invalid repository file record"
                );
                if (external.ContainsKey(name))
                {
                    Archive.Require(
                        metadataOnly || !File.Exists(Storage.Under(repo, name)),
                        "External archive bytes must not be embedded in the bundle"
                    );
                }
                else if (!metadataOnly || name == "Updates.xml")
                {
                    Files.Verify(Storage.Under(repo, name), record);
                }
            }
            var expected = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            foreach (var p in release["packages"]!.AsArray())
            {
                var id = Files.Text(p!["id"]);
                Archive.Require(
                    id.Length > 0
                        && id.All(c =>
                            char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '.'
                        )
                        && allowed.Contains(id)
                        && !result.Packages.ContainsKey(id),
                    "Unauthorized/duplicate component"
                );
                Files.Version(Files.Text(p["version"]));
                result.Packages[id] = p.DeepClone();
                expected.Add(id, p);
                var records = p["file_records"]!.AsObject();
                var names = p["owned_files"]!.AsArray();
                Archive.Require(records.Count == names.Count, "Ownership records differ");
                foreach (var n in names)
                {
                    var name = Files.Text(n);
                    InstallationPaths.ValidateOwnedName(name);
                    Archive.Require(records.ContainsKey(name), "Missing owned file record");
                }
            }
            var xml = Files.Xml(System.IO.Path.Combine(repo, "Updates.xml"));
            Archive.Require(
                !xml.Descendants()
                    .Any(n => n.Name.LocalName is "RepositoryUpdate" or "RepositoryCategories"),
                "Repository redirects forbidden"
            );
            var seen = new HashSet<string>();
            var payloadOwners = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var node in xml.Root!.Elements("PackageUpdate"))
            {
                string Value(string name) => node.Element(name)?.Value ?? "";
                var id = Value("Name");
                Archive.Require(
                    expected.ContainsKey(id) && seen.Add(id),
                    "Unknown/duplicate Qt component"
                );
                var p = expected[id];
                Archive.Require(
                    Value("Version") == Files.Text(p["version"]),
                    "Qt version mismatch"
                );
                var dependencies = Dependencies
                    .QtExpressions(p["dependencies"]?.AsObject())
                    .ToHashSet();
                Archive.Require(
                    dependencies.SetEquals(
                        Value("Dependencies").Split(',', StringSplitOptions.RemoveEmptyEntries)
                    ),
                    "Qt dependency mismatch"
                );
                foreach (
                    var archive in Value("DownloadableArchives")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                )
                {
                    var name = id + "/" + Files.Text(p["version"]) + archive;
                    payloadOwners.Add(name, id);
                    Archive.Require(files.ContainsKey(name), "Unsigned Qt archive");
                }
            }
            Archive.Require(seen.Count == expected.Count, "Incomplete Qt index");
            Archive.Require(
                external.All(f => payloadOwners.ContainsKey(f.Key)),
                "Only Qt data archives may have external sources"
            );
            foreach (var (name, record) in files)
            {
                result.RepositoryFiles.Add(
                    new RepositoryFile(
                        publisher,
                        name,
                        record!.DeepClone(),
                        payloadOwners.GetValueOrDefault(name),
                        external[name]?.DeepClone().AsObject()
                    )
                );
            }
            result.Repositories.Add(publisher, repo);
            log(
                "Verified "
                    + publisher
                    + (metadataOnly ? " catalog and index" : " repository files")
            );
        }
        ValidatePlan(result.Packages);
        foreach (var (_, profile) in registry["profiles"]!.AsObject())
        {
            foreach (var id in profile!.AsArray())
            {
                Archive.Require(
                    result.Packages.ContainsKey(Files.Text(id)),
                    "Profile requires absent package"
                );
            }
        }
        return result;
    }

    public HashSet<string> Closure(IEnumerable<string> selected) =>
        PackageSelection.Expand(Packages, selected);

    public static void ValidatePlan(JsonObject packages) =>
        ValidatePlan(packages.ToDictionary(p => p.Key, p => p.Value!, StringComparer.Ordinal));

    internal static void ValidatePlan(IReadOnlyDictionary<string, JsonNode> packages)
    {
        var claims = new Dictionary<string, (string Name, JsonNode? Record)>(
            StringComparer.OrdinalIgnoreCase
        );
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, p) in packages)
        {
            LicenseMetadata.Validate(p!["licenses"]);
            foreach (var (_, record) in p["file_records"]?.AsObject() ?? new JsonObject())
            {
                MacMetadata.ValidateRecord(record!);
            }
            foreach (var (id, constraint) in p!["dependencies"]?.AsObject() ?? new JsonObject())
            {
                var dependency = packages.GetValueOrDefault(id)
                    ?? throw new IOException("Plan would remove a required dependency");
                Archive.Require(
                    Dependencies.Satisfies(Files.Text(dependency["version"]), constraint),
                    "Package "
                        + Files.Text(p["id"])
                        + " requires a compatible version of "
                        + id
                        + "; select its matching update as well"
                );
            }
            var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in p["owned_files"]!.AsArray())
            {
                var name = Files.Text(n);
                InstallationPaths.ValidateOwnedName(name);
                Archive.Require(local.Add(name), "Duplicate package file claim");
                MavenArtifacts.AddClaim(claims, name, p["file_records"]?[name]);
                owned.Add(name);
            }
        }
        foreach (var name in owned)
        {
            var parent = name;
            while (parent.LastIndexOf('/') is var i && i >= 0)
            {
                parent = parent[..i];
                Archive.Require(!owned.Contains(parent), "File/directory ownership conflict");
            }
        }
    }
}
