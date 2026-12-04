using System.Net;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public static class OnlinePackages
{
    public static void Monotonic(JsonNode value, JsonNode? previous)
    {
        if (previous is null)
        {
            return;
        }
        long revision = value["signed"]!["revision"]!.GetValue<long>(),
            old = previous["signed"]!["revision"]!.GetValue<long>();
        Archive.Require(
            revision > old || revision == old && JsonNode.DeepEquals(value, previous),
            "Registry/publisher revision rollback or mutation"
        );
    }

    static JsonObject ManifestReference(JsonNode row)
    {
        var reference = row.AsObject();
        var record = reference["manifest"]?.AsObject()
            ?? throw new IOException("Missing publisher manifest reference");
        var size = record["size"]!.GetValue<long>();
        var hash = Files.Text(record["sha256"]);
        Archive.Require(
            reference.Count == 2
                && record.Count == 2
                && reference["revision"]!.GetValue<long>() > 0
                && size > 0
                && size <= Storage.Limit
                && hash.Length == 64
                && hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'),
            "Invalid publisher manifest reference"
        );
        return record;
    }

    // A format change must not reset the publisher rollback floor or permit a
    // different manifest at the same revision. Inline catalogs bind the same
    // canonical bytes (including the publication newline) as reference catalogs.
    public static JsonObject LatestIdentity(JsonNode catalog)
    {
        var rows = catalog["releases"]!.AsArray();
        Archive.Require(rows.Count is > 0 and <= 8, "Invalid retained history");
        var latest = rows.Last()!;
        var schema = catalog["schema"]!.GetValue<int>();
        JsonNode revision;
        JsonObject manifest;
        if (schema == 1)
        {
            var canonical = Archive.Canonical(latest);
            var bytes = new byte[canonical.Length + 1];
            canonical.CopyTo(bytes, 0);
            bytes[^1] = (byte)'\n';
            manifest = new JsonObject { ["size"] = bytes.Length, ["sha256"] = Storage.Hash(bytes) };
            revision = latest["signed"]!["revision"]!;
        }
        else
        {
            Archive.Require(schema == 2, "Unsupported publisher catalog format");
            manifest = ManifestReference(latest);
            revision = latest["revision"]!;
        }
        return new JsonObject
        {
            ["signed"] = new JsonObject
            {
                ["revision"] = revision.DeepClone(),
                ["manifest"] = manifest.DeepClone(),
            },
        };
    }

    static async Task<List<JsonObject>> Releases(
        JsonNode catalog,
        JsonObject registry,
        JsonNode policy,
        string publisher,
        string cache,
        bool development,
        bool cacheOnly,
        Action<string> log,
        TransferBatch transfers,
        CancellationToken cancellationToken
    )
    {
        var schema = catalog["schema"]!.GetValue<int>();
        Archive.Require(
            Files.Text(catalog["kind"]) == "publisher-catalog"
                && schema is 1 or 2
                && Files.Text(catalog["publisher"]) == publisher,
            "Publisher catalog identity mismatch"
        );
        Bundle.Scope(catalog, registry);
        var rows = catalog["releases"]!.AsArray();
        Archive.Require(rows.Count is > 0 and <= 8, "Invalid retained history");
        var all = new List<JsonObject>();
        if (schema == 2)
        {
            using var staging = new Workspace();
            long previousReference = 0;
            foreach (var row in rows)
            {
                var file = ManifestReference(row!);
                long revision = row!["revision"]!.GetValue<long>();
                Archive.Require(
                    revision > previousReference,
                    "Invalid referenced publisher history"
                );
                previousReference = revision;
                var name = "releases/" + revision + "/release.json";
                var path = Path.Combine(staging.Path, revision + ".json");
                log("Verifying publisher manifest " + publisher + "/" + revision);
                await VerifiedFile(
                    Files.Text(policy["url"]),
                    name,
                    file,
                    cache,
                    path,
                    development,
                    cacheOnly,
                    transfers,
                    cancellationToken
                );
                var envelope = Storage.Object(path);
                Archive.Require(
                    envelope["signed"]!["revision"]!.GetValue<long>() == revision,
                    "Publisher manifest revision differs from catalog reference"
                );
                all.Add(envelope);
            }
        }
        else
        {
            all.AddRange(rows.Select(row => row!.AsObject()));
        }
        long previous = 0;
        var result = new List<JsonObject>();
        foreach (var envelope in all)
        {
            var record = Archive.Signed(envelope!.AsObject(), Files.Text(policy["public_key"]));
            var revision = record["revision"]!.GetValue<long>();
            Archive.Require(
                revision > previous
                    && record["schema"]!.GetValue<int>() is 1 or 2
                    && Files.Text(record["publisher"]) == publisher,
                "Invalid publisher history"
            );
            previous = revision;
            Bundle.Scope(record, registry);
            ExternalAssets.ValidateRelease(record, policy, development);
            foreach (var package in record["packages"]!.AsArray())
            {
                LicenseMetadata.Validate(package!["licenses"]);
                foreach (
                    var (_, constraint) in package["dependencies"]?.AsObject() ?? new JsonObject()
                )
                    Dependencies.Bounds(constraint);
            }
            foreach (var (name, file) in record["files"]!.AsObject())
            {
                Files.Safe(name);
                var hash = Files.Text(file!["sha256"]);
                Archive.Require(
                    hash.Length == 64
                        && hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
                        && file["size"]!.GetValue<long>() >= 0,
                    "Invalid release file record"
                );
            }
            if (revision >= (policy["minimum_revision"]?.GetValue<long>() ?? 1))
            {
                result.Add(envelope.AsObject());
            }
        }
        Archive.Require(result.Count > 0, "No publisher release meets registry floor");
        result.Reverse();
        return result;
    }

    static Dictionary<string, JsonObject> Choose(
        string[] order,
        Dictionary<string, List<JsonObject>> available
    )
    {
        // Try newest releases first in registry-defined publisher order. Fall back through
        // retained releases when dependencies conflict, with a bounded combination search.
        var indices = new int[order.Length];
        for (int attempt = 0; attempt < 4096; attempt++)
        {
            var packages = new Dictionary<string, JsonNode>();
            bool valid = true;
            for (int i = 0; i < order.Length; i++)
            {
                foreach (
                    var package in available[order[i]][indices[i]]["signed"]!["packages"]!.AsArray()
                )
                {
                    var id = Files.Text(package!["id"]);
                    if (packages.ContainsKey(id))
                    {
                        valid = false;
                        break;
                    }
                    packages[id] = package;
                }
            }
            if (valid)
            {
                try
                {
                    Bundle.ValidatePlan(packages);
                    return order
                        .Select((p, i) => (p, release: available[p][indices[i]]))
                        .ToDictionary(x => x.p, x => x.release);
                }
                catch (IOException) { }
            }
            bool carry = true;
            for (int i = order.Length - 1; i >= 0; i--)
            {
                if (++indices[i] < available[order[i]].Count)
                {
                    carry = false;
                    break;
                }
                indices[i] = 0;
            }
            if (carry)
            {
                break;
            }
        }
        throw new IOException("No compatible retained package set");
    }

    public static async Task<Bundle> Load(
        JsonObject source,
        string cache,
        bool cacheOnly,
        Action<string> log,
        CancellationToken cancellationToken = default,
        string? workspaceParent = null
    )
    {
        log = TransferBatch.Synchronized(log);
        bool dev = source["allow_loopback_http"]?.GetValue<bool>() == true;
        var catalog = await CatalogStore.Load(
            source["tuf"]!,
            cache,
            dev,
            cacheOnly,
            log,
            cancellationToken
        );
        var record = catalog.Value;
        var signed = record["signed"]!;
        var registry = signed["registry"]!.AsObject();
        Archive.Require(
            record.AsObject().Count == 2
                && record["signature"] is not null
                && Files.Text(signed["kind"]) == "registry"
                && signed["schema"]!.GetValue<int>() == 1
                && JsonNode.DeepEquals(signed["registry_id"], source["registry_id"])
                && registry["schema"]!.GetValue<int>() == 1
                && Files.Text(registry["online_trust"]) == "tuf",
            "Invalid registry identity/schema"
        );
        Bundle.Scope(registry, source);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Archive.Require(
            signed["issued_at"]!.GetValue<long>() > 0
                && signed["issued_at"]!.GetValue<long>() <= now
                && signed["expires_at"]!.GetValue<long>() > now
                && signed["revision"]!.GetValue<long>()
                    >= (source["minimum_revision"]?.GetValue<long>() ?? 1),
            "Registry online authorization expired or below revision floor"
        );
        Monotonic(record, catalog.Previous);
        var policies = registry["repositories"]!.AsObject();
        Archive.Require(policies.Count is > 0 and <= 64, "Invalid publisher count");
        var order = registry["repository_order"]?.AsArray().Select(Files.Text).ToArray()
            ?? policies.Select(p => p.Key).Order(StringComparer.Ordinal).ToArray();
        Archive.Require(
            order.Length == policies.Count
                && order.ToHashSet().SetEquals(policies.Select(p => p.Key)),
            "Invalid publisher order"
        );
        var ids = new HashSet<string> { Files.Text(source["tuf"]!["repository_id"]) };
        using var transfers = new TransferBatch();
        var available = new Dictionary<string, List<JsonObject>>();
        var catalogs = new List<VerifiedCatalog> { catalog };
        var statuses = new JsonArray(
            new JsonObject
            {
                ["repository"] = "registry",
                ["status"] = catalog.Status,
                ["root_version"] = catalog.RootVersion,
            }
        );
        // Validate identities before starting independent repository refreshes.
        foreach (var publisher in order)
        {
            Archive.Require(
                publisher.Length > 0
                    && publisher.All(c =>
                        char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-'
                    ),
                "Invalid publisher identifier"
            );
            var policy = policies[publisher]!;
            CatalogStore.Url(Files.Text(policy["url"]), dev);
            Archive.Require(
                ids.Add(Files.Text(policy["tuf"]!["repository_id"])),
                "Publishers must have independent TUF identities"
            );
        }
        // JsonNode materializes children lazily. Give each task its own policy/scope
        // rather than sharing even nominally read-only JSON across worker threads.
        var inputs = order
            .Select(publisher =>
                (
                    Publisher: publisher,
                    Policy: policies[publisher]!.DeepClone(),
                    Scope: new JsonObject
                    {
                        ["target"] = registry["target"]!.DeepClone(),
                        ["season"] = registry["season"]!.DeepClone(),
                        ["channel"] = registry["channel"]!.DeepClone(),
                    }
                )
            )
            .ToArray();
        var results = new (VerifiedCatalog Catalog, List<JsonObject> Releases)[order.Length];
        await TransferBatch.ForEach(
            Enumerable.Range(0, inputs.Length),
            async i =>
            {
                var (publisher, policy, scope) = inputs[i];
                log("Refreshing " + publisher + "…");
                var c = await CatalogStore.Load(
                    policy["tuf"]!,
                    cache,
                    dev,
                    cacheOnly,
                    log,
                    cancellationToken
                );
                var candidates = await Releases(
                    c.Value,
                    scope,
                    policy,
                    publisher,
                    cache,
                    dev,
                    cacheOnly,
                    log,
                    transfers,
                    cancellationToken
                );
                if (c.Previous is not null)
                {
                    Monotonic(LatestIdentity(c.Value), LatestIdentity(c.Previous));
                }
                results[i] = (c, candidates);
            },
            cancellationToken
        );
        for (int i = 0; i < order.Length; i++)
        {
            var (c, candidates) = results[i];
            statuses.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["repository"] = order[i],
                        ["status"] = c.Status,
                        ["root_version"] = c.RootVersion,
                    }
            );
            available[order[i]] = candidates;
            catalogs.Add(c);
        }
        var chosen = Choose(order, available);
        var workspace = new Workspace(workspaceParent);
        try
        {
            var references = new JsonObject();
            var remote = new JsonObject();
            var held = new JsonArray();
            foreach (var (name, envelope) in chosen)
            {
                var directory = Path.Combine(workspace.Path, "repos", name);
                Directory.CreateDirectory(directory);
                Storage.Write(Path.Combine(directory, "release.json"), Archive.Canonical(envelope));
                var m = envelope["signed"]!;
                references[name] = new JsonObject
                {
                    ["revision"] = m["revision"]!.DeepClone(),
                    ["sha256"] = Storage.Hash(Archive.Canonical(envelope)),
                };
                var url =
                    Files.Text(policies[name]!["url"]).TrimEnd('/') + "/releases/" + m["revision"];
                await VerifiedFile(
                    url,
                    "Updates.xml",
                    m["files"]!["Updates.xml"]!,
                    cache,
                    Path.Combine(directory, "Updates.xml"),
                    dev,
                    cacheOnly,
                    transfers,
                    cancellationToken
                );
                remote[name] = new JsonObject
                {
                    ["url"] = url,
                    ["files"] = m["files"]!.DeepClone(),
                };
                if (!JsonNode.DeepEquals(m["revision"], available[name][0]["signed"]!["revision"]))
                {
                    held.Add(
                        (JsonNode)
                            new JsonObject
                            {
                                ["publisher"] = name,
                                ["selected"] = m["revision"]!.DeepClone(),
                                ["latest"] = available[name][0]["signed"]!["revision"]!.DeepClone(),
                            }
                    );
                }
            }
            var identity = new JsonObject
            {
                ["registry_id"] = source["registry_id"]!.DeepClone(),
                ["registry_revision"] = signed["revision"]!.DeepClone(),
                ["registry_sha256"] = Storage.Hash(Archive.Canonical(record)),
                ["status"] = catalogs.Any(c => c.Status == "verified-cache")
                    ? "verified-cache"
                    : "verified-online",
                ["repositories"] = statuses,
                ["held_back"] = held,
            };
            var bundle = Bundle.Load(
                workspace,
                workspace.Path,
                registry,
                identity,
                references,
                true,
                log,
                dev
            );
            bundle.Remote = remote;
            // Advance application-level acceptance only after the combined catalog validates.
            // TUF rollback checkpoints may already have advanced during metadata refresh.
            foreach (var c in catalogs)
            {
                c.Accept();
            }
            return bundle;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    internal static async Task VerifiedFile(
        string baseUrl,
        string name,
        JsonNode record,
        string cache,
        string destination,
        bool development,
        bool cacheOnly,
        TransferBatch transfers,
        CancellationToken cancellationToken,
        Action<int>? downloaded = null,
        Action<long>? position = null
    )
    {
        Files.Safe(name);
        var hash = Files.Text(record["sha256"]);
        Archive.Require(
            hash.Length == 64 && hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'),
            "Invalid payload hash"
        );
        long size = record["size"]!.GetValue<long>();
        Archive.Require(size is >= 0 and <= 32L * 1024 * 1024 * 1024, "Invalid payload size");
        var cached = Path.Combine(cache, "objects", hash);
        await transfers.Object(
            hash,
            async () =>
            {
                if (!File.Exists(cached))
                {
                    Archive.Require(!cacheOnly, "Verified payload is not cached: " + name);
                    var url = new Uri(
                        CatalogStore.Url(baseUrl.TrimEnd('/') + "/", development),
                        name
                    );
                    await PackageMirrors.Fetch(
                        url,
                        async (location, attempt) =>
                        {
                            await VerifiedDownloads.Fetch(
                                VerifiedDownloads.Client,
                                location,
                                record,
                                cached,
                                attempt,
                                downloaded,
                                position
                            );
                            return true;
                        },
                        TimeSpan.FromMinutes(10),
                        cancellationToken
                    );
                }
                Files.CopyVerified(cached, destination, record, cancellationToken);
                position?.Invoke(size);
            },
            cancellationToken
        );
    }

    public static async Task Materialize(
        Bundle bundle,
        HashSet<string> selected,
        string cache,
        JsonObject source,
        bool cacheOnly,
        Action<string> log,
        IReadOnlyList<string>? assets = null,
        CancellationToken cancellationToken = default,
        Action<int>? downloaded = null,
        Action<RepositoryFile, long>? position = null
    )
    {
        log = TransferBatch.Synchronized(log);
        using var transfers = new TransferBatch();
        bool development = source["allow_loopback_http"]?.GetValue<bool>() == true;
        var inputs = bundle
            .RequiredFiles(selected)
            .Select(file =>
                (
                    File: file,
                    Destination: Storage.Under(bundle.Repositories[file.Publisher], file.Name),
                    Url: Files.Text(bundle.Remote![file.Publisher]!["url"]),
                    Policy: bundle.Registry["repositories"]![file.Publisher]!.DeepClone()
                )
            )
            .ToArray();
        await TransferBatch.ForEach(
            inputs,
            async input =>
            {
                var file = input.File;
                if (file.External is not null)
                {
                    await transfers.Object(
                        Files.Text(file.Record["sha256"]),
                        () =>
                            ExternalAssets.Materialize(
                                file,
                                cache,
                                input.Destination,
                                assets ?? [],
                                !cacheOnly,
                                development,
                                input.Policy,
                                log,
                                cancellationToken,
                                downloaded,
                                bytes => position?.Invoke(file, bytes)
                            ),
                        cancellationToken
                    );
                }
                else
                {
                    log("Verifying/download " + file.Publisher + "/" + file.Name);
                    await VerifiedFile(
                        input.Url,
                        file.Name,
                        file.Record,
                        cache,
                        input.Destination,
                        development,
                        cacheOnly,
                        transfers,
                        cancellationToken,
                        downloaded,
                        bytes => position?.Invoke(file, bytes)
                    );
                }
            },
            cancellationToken
        );
    }
}
