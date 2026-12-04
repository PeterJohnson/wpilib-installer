using System.Net;
using System.Text.Json.Nodes;
using Tuf;

namespace Wpilib.Installer;

// Policy adapter, not a second implementation of TUF signature/rotation verification.
public sealed class Online : ITufCache, ITufRepository, IDisposable
{
    readonly byte[] bootstrap;
    readonly string origin,
        state,
        mode,
        roots;
    readonly int budget;
    readonly FileStream gate;

    // Cache-only verification must not depend on proxy credentials or CA files.
    HttpClient Http => NetworkTransport.Metadata;
    readonly JsonObject floors;
    readonly int rootFloor;
    bool reachedEnd;
    JsonObject currentRoot;
    public int RootVersion { get; private set; }
    public int NewRoots { get; private set; }

    public Online(
        byte[] root,
        string origin,
        string state,
        string mode,
        int budget,
        string? rootHistory = null
    )
    {
        currentRoot = Storage.Object(root);
        bootstrap = root;
        this.origin = origin;
        this.state = Path.GetFullPath(state);
        this.mode = mode;
        this.budget = budget;
        roots = rootHistory ?? Path.Combine(this.state, "responses", "metadata");
        Directory.CreateDirectory(state);
        gate = new FileStream(
            Path.Combine(state, ".lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
        try
        {
            var pin = Path.Combine(state, "bootstrap.json");
            if (
                File.Exists(pin)
                && Storage.Hash(Archive.Canonical(Storage.Object(pin)))
                    != Storage.Hash(Archive.Canonical(Storage.Object(root)))
            )
            {
                throw new IOException("cache bootstrap mismatch");
            }
            Storage.Write(pin, root);
            RootVersion = Storage.Object(root)["signed"]!["version"]!.GetValue<int>();
            floors = File.Exists(FloorsPath) ? Storage.Object(FloorsPath) : new JsonObject();
            rootFloor = floors["root"]?.GetValue<int>() ?? RootVersion;
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    string FloorsPath => Path.Combine(state, "floors.json");

    public async Task<JsonObject> Fetch(
        int limit = int.MaxValue,
        CancellationToken cancellationToken = default
    )
    {
        using var client = new TufClient(
            new TufClientOptions
            {
                TrustedRoot = bootstrap,
                MetadataBaseUrl = new Uri("https://unused.invalid/metadata/"),
                Cache = this,
                Repository = this,
                MaxRootRotations = limit == 0 ? 1024 : limit,
            }
        );
        var result = await client.GetTargetAsync("catalog.json", cancellationToken);
        if (!reachedEnd)
        {
            throw new RootUpdatePendingException();
        }
        return new JsonObject
        {
            ["status"] = "ok",
            ["catalog"] = JsonNode.Parse(result.Content.Span),
            ["catalog_sha256"] = Storage.Hash(result.Content.ToArray()),
            ["root_version"] = RootVersion,
            ["new_roots"] = NewRoots,
        };
    }

    public byte[]? LoadMetadata(string role)
    {
        // Always replay from the compiled pin. Library-local roots never become new anchors.
        if (role == "root")
        {
            return bootstrap;
        }
        var p = Storage.Under(Path.Combine(state, "metadata"), role + ".json");
        return File.Exists(p) ? Storage.Read(p) : null;
    }

    public void StoreMetadata(string role, byte[] data)
    {
        var version = Storage.Object(data)["signed"]!["version"]!.GetValue<int>();
        if (role == "root")
        {
            var nextRoot = Storage.Object(data);
            if (
                version > rootFloor
                && new[] { "timestamp", "snapshot" }.Any(role =>
                    !JsonNode.DeepEquals(
                        TrustHistory.RoleKeys(currentRoot, role),
                        TrustHistory.RoleKeys(nextRoot, role)
                    )
                )
            )
            {
                foreach (var r in new[] { "timestamp", "snapshot", "targets" })
                {
                    floors.Remove(r);
                    var old = Path.Combine(state, "metadata", r + ".json");
                    if (File.Exists(old))
                    {
                        File.Delete(old);
                    }
                }
            }
            currentRoot = nextRoot;
            RootVersion = version;
            // Re-verify historical transitions, but never rewrite their durable files.
            // The checkpoint is already seeded at rootFloor; only new progress mutates it.
            if (version <= rootFloor)
            {
                return;
            }
            Storage.Write(Path.Combine(state, "metadata", "root.json"), data);
            var first = Storage.Object(bootstrap)["signed"]!["version"]!.GetValue<int>();
            if (version > first)
            {
                Storage.Write(Path.Combine(roots, $"{version}.root.json"), data);
            }
            // Earlier roots in the authenticated replay must not lower the saved checkpoint.
            floors[role] = Math.Max(version, floors[role]?.GetValue<int>() ?? 0);
        }
        else
        {
            if (version < (floors[role]?.GetValue<int>() ?? 0))
            {
                throw new IOException(role + " rollback checkpoint");
            }
            floors[role] = version;
            Storage.Write(Storage.Under(Path.Combine(state, "metadata"), role + ".json"), data);
        }
        Storage.Write(FloorsPath, Archive.Canonical(floors));
    }

    // Force target/metadata evidence through the verifier on every cache replay.
    public byte[]? LoadTarget(string path) => null;

    public void StoreTarget(string path, byte[] data) { }

    public async Task<byte[]?> FetchMetadataAsync(
        string role,
        int? version = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (role == "root")
        {
            var relative = $"metadata/{version}.root.json";
            var saved = Path.Combine(roots, $"{version}.root.json");
            if (File.Exists(saved))
            {
                return Storage.Read(saved);
            }
            if (version <= rootFloor)
            {
                throw new IOException("missing authenticated root history below checkpoint");
            }
            if (mode != "cache" && budget > 0 && NewRoots >= budget)
            {
                throw new RootUpdatePendingException();
            }
            var data = await Read(relative, cancellationToken, save: false);
            if (data is null)
            {
                reachedEnd = true;
                return null;
            }
            NewRoots++;
            // TufClient calls StoreMetadata only after both thresholds/version verification.
            return data;
        }
        if (!reachedEnd)
        {
            throw new RootUpdatePendingException();
        }
        var result = await Read(
            "metadata/" + (version is null ? "" : version + ".") + role + ".json",
            cancellationToken
        );
        if (
            result is not null
            && Storage.Object(result)["signed"]!["version"]!.GetValue<int>()
                < (floors[role]?.GetValue<int>() ?? 0)
        )
        {
            throw new IOException(role + " rollback checkpoint");
        }
        return result;
    }

    public async Task<byte[]?> FetchTargetAsync(
        string targetPath,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Consistent snapshots name this body by its SHA-256. Reusing those
        // exact bytes does not cache freshness: roots and timestamp still go
        // online, and TufClient checks this body against the current signed
        // targets metadata (including its length/hash) on every refresh.
        const string suffix = ".catalog.json";
        if (
            mode != "cache"
            && targetPath.Length == 64 + suffix.Length
            && targetPath.EndsWith(suffix, StringComparison.Ordinal)
            && targetPath[..64].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
        )
        {
            var saved = Storage.Under(Path.Combine(state, "responses", "targets"), targetPath);
            if (File.Exists(saved))
            {
                var data = Storage.Read(saved);
                Archive.Require(
                    Storage.Hash(data) == targetPath[..64],
                    "Corrupt cached catalog body"
                );
                return data;
            }
        }
        return await Read("targets/" + targetPath, cancellationToken);
    }

    async Task<byte[]?> Read(string relative, CancellationToken token, bool save = true)
    {
        var saved = Storage.Under(Path.Combine(state, "responses"), relative);
        if (mode == "cache")
        {
            return File.Exists(saved) ? Storage.Read(saved) : null;
        }
        byte[] data;
        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            if (uri.Scheme != "https" && !uri.IsLoopback)
            {
                throw new IOException("HTTPS required");
            }
            var location = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/" + relative);
            bool mirrored = PackageMirrors.Covers(location);
            var downloaded = await PackageMirrors.Fetch<byte[]?>(
                location,
                async (location, attempt) =>
                {
                    using var response = await Http.GetAsync(
                        location,
                        HttpCompletionOption.ResponseHeadersRead,
                        attempt
                    );
                    // A missing next root is the normal end of a rotation chain,
                    // not an outage that should switch every healthy refresh.
                    if (
                        response.StatusCode == HttpStatusCode.NotFound
                        && (!mirrored || relative.EndsWith(".root.json", StringComparison.Ordinal))
                    )
                    {
                        return null;
                    }
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > Storage.Limit)
                    {
                        throw new IOException("metadata exceeds 8 MiB");
                    }
                    await using var stream = await response.Content.ReadAsStreamAsync(attempt);
                    using var bytes = new MemoryStream();
                    var buffer = new byte[65536];
                    int count;
                    while ((count = await stream.ReadAsync(buffer, attempt)) > 0)
                    {
                        if (bytes.Length + count > Storage.Limit)
                        {
                            throw new IOException("metadata exceeds 8 MiB");
                        }
                        bytes.Write(buffer, 0, count);
                    }
                    return bytes.ToArray();
                },
                TimeSpan.FromSeconds(120),
                token
            );
            if (downloaded is null)
            {
                return null;
            }
            data = downloaded;
        }
        else
        {
            var local = uri?.IsFile == true ? uri.LocalPath : origin;
            var p = Storage.Under(local, relative);
            if (!File.Exists(p))
            {
                return null;
            }
            data = Storage.Read(p);
        }
        if (save)
        {
            Storage.Write(saved, data);
        }
        return data;
    }

    public void Dispose()
    {
        gate.Dispose();
    }
}
