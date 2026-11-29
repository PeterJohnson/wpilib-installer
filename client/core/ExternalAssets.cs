using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Wpilib.Installer;

/// <summary>
/// Data archives obtained directly from an upstream publisher. Registry authority
/// approves origins; signed releases bind exact bytes and browser filenames.
/// Metadata and installation scripts are never external downloads.
/// </summary>
public static class ExternalAssets
{
    public static string Origin(string value, bool development)
    {
        Archive.Require(
            value.Length <= 8192
                && value.All(c => c > 32 && c < 127 && c != '\\')
                && !value.Contains('#'),
            "Invalid external archive URL"
        );
        var match = Regex.Match(value, @"^(https?)://([^/?#]+)", RegexOptions.CultureInvariant);
        Archive.Require(
            match.Success && Uri.TryCreate(value, UriKind.Absolute, out _),
            "Invalid external archive URL"
        );
        var uri = new Uri(value);
        Archive.Require(
            uri.UserInfo.Length == 0
                && Regex.IsMatch(
                    match.Groups[2].Value,
                    @"\A[A-Za-z0-9.:\[\]-]+\z",
                    RegexOptions.CultureInvariant
                )
                && uri.Port is > 0 and <= 65535
                && Regex.IsMatch(
                    uri.Host,
                    @"\A[A-Za-z0-9.:\[\]-]+\z",
                    RegexOptions.CultureInvariant
                )
                && (
                    uri.Scheme == "https"
                    || development
                        && uri.Scheme == "http"
                        && uri.Host is "127.0.0.1" or "localhost" or "[::1]"
                ),
            "External archives require HTTPS or an enabled loopback test origin"
        );
        // Preserve an explicit default port: it is part of the registry's exact
        // origin spelling, rather than silently broadening the allowlist.
        return match.Groups[1].Value + "://" + match.Groups[2].Value.ToLowerInvariant();
    }

    public static void ValidateSource(JsonObject source, JsonNode policy, bool development)
    {
        Archive.Require(
            source.Count == 2 && source.ContainsKey("url") && source.ContainsKey("download_name"),
            "External source requires a URL and browser download name"
        );
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in policy["external_origins"]?.AsArray() ?? new JsonArray())
        {
            var value = Files.Text(node);
            Archive.Require(
                Origin(value, development) == value && allowed.Add(value),
                "External origins must be canonical and unique"
            );
        }
        Archive.Require(
            allowed.Contains(Origin(Files.Text(source["url"]), development)),
            "External archive origin is not authorized by the registry"
        );
        var name = Files.Text(source["download_name"]);
        Archive.Require(
            name.Length <= 200
                && Regex.IsMatch(
                    name,
                    @"\A[A-Za-z0-9][A-Za-z0-9._-]*\.(zip|tar\.gz)\z",
                    RegexOptions.CultureInvariant
                )
                && !Regex.IsMatch(
                    name.Split('.')[0],
                    @"\A(con|prn|aux|nul|com[1-9]|lpt[1-9])\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                ),
            "Invalid external browser download name"
        );
    }

    public static void ValidateRecord(JsonNode record)
    {
        var hash = Files.Text(record["sha256"]);
        Archive.Require(
            record.AsObject().Count == 2
                && record["size"]!.GetValue<long>() is > 0 and <= 32L * 1024 * 1024 * 1024
                && hash.Length == 64
                && hash.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'),
            "External archive requires an exact signed file record"
        );
    }

    public static void ValidateRelease(JsonNode release, JsonNode policy, bool development)
    {
        var schema = release["schema"]!.GetValue<int>();
        if (schema == 1)
        {
            Archive.Require(
                !release.AsObject().ContainsKey("external_files"),
                "External archives require release schema 2"
            );
            return;
        }
        Archive.Require(
            schema == 2 && release["external_files"] is JsonObject { Count: > 0 },
            "Unsupported release schema or empty external archive set"
        );
        foreach (var (name, source) in release["external_files"]!.AsObject())
        {
            Files.Safe(name);
            ValidateSource(source!.AsObject(), policy, development);
            ValidateRecord(
                release["files"]![name] ?? throw new IOException("Unsigned external archive")
            );
            Archive.Require(
                release["packages"]!
                    .AsArray()
                    .Any(p =>
                        name.StartsWith(
                            Files.Text(p!["id"]) + "/" + Files.Text(p["version"]),
                            StringComparison.Ordinal
                        )
                        && (
                            name.EndsWith(".zip", StringComparison.Ordinal)
                            || name.EndsWith(".tar.gz", StringComparison.Ordinal)
                        )
                    ),
                "External source is not a component data archive"
            );
        }
    }

    public static JsonArray Downloads(IEnumerable<RepositoryFile> files)
    {
        var result = new JsonArray();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (
            var file in files
                .Where(f => f.External is not null)
                .OrderBy(f => f.Publisher, StringComparer.Ordinal)
                .ThenBy(f => f.Name, StringComparer.Ordinal)
        )
        {
            var source = file.External!;
            var name = Files.Text(source["download_name"]);
            var content = file.Record["size"] + ":" + Files.Text(file.Record["sha256"]);
            Archive.Require(
                !names.TryGetValue(name, out var prior) || prior == content,
                "External download filenames refer to different archives"
            );
            names[name] = content;
            result.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["publisher"] = file.Publisher,
                        ["package"] = file.Package,
                        ["file"] = file.Name,
                        ["url"] = source["url"]!.DeepClone(),
                        ["download_name"] = name,
                        ["size"] = file.Record["size"]!.DeepClone(),
                        ["sha256"] = file.Record["sha256"]!.DeepClone(),
                    }
            );
        }
        return result;
    }

    public static void VerifyBundle(JsonNode manifest, Bundle bundle)
    {
        var required = Downloads(bundle.RepositoryFiles);
        Archive.Require(
            required.Count > 0
                ? manifest["schema"]!.GetValue<int>() == 4
                    && JsonNode.DeepEquals(manifest["external_downloads"], required)
                : manifest["schema"]!.GetValue<int>() == 3
                    && !manifest.AsObject().ContainsKey("external_downloads"),
            "Bundle external downloads differ from its signed releases"
        );
    }

    public static string CachePath(string cache, JsonNode record) =>
        Path.Combine(cache, "objects", Files.Text(record["sha256"]));

    public static JsonObject Prerequisites(
        IEnumerable<RepositoryFile> files,
        string cache,
        IReadOnlyList<string> assets,
        bool online
    )
    {
        var downloads = Downloads(files);
        bool ready = true;
        foreach (var row in downloads)
        {
            var record = new JsonObject
            {
                ["size"] = row!["size"]!.DeepClone(),
                ["sha256"] = row["sha256"]!.DeepClone(),
            };
            var cached = CachePath(cache, record);
            var local = MatchingAsset(assets, record, Files.Text(row["download_name"]));
            var path = local ?? cached;
            var state =
                online && local is null && !File.Exists(cached) ? "download online" : "missing";
            if (File.Exists(path))
            {
                try
                {
                    Files.Verify(path, record);
                    state = local is null ? "verified cache" : "verified local file";
                }
                catch (IOException)
                {
                    state = "corrupt file";
                }
            }
            row["status"] = state;
            ready &= state is not "missing" and not "corrupt file";
        }
        return new JsonObject { ["ready"] = ready, ["downloads"] = downloads };
    }

    static string? MatchingAsset(IReadOnlyList<string> assets, JsonNode record, string name) =>
        assets.FirstOrDefault(p =>
            File.Exists(p)
            && new FileInfo(p).Length == record["size"]!.GetValue<long>()
            && Files.Hash(p) == Files.Text(record["sha256"])
        ) ?? assets.FirstOrDefault(p => Path.GetFileName(p) == name);

    static void Import(string input, string cached, JsonNode record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        var pending = cached + ".sidecar-" + Guid.NewGuid().ToString("N");
        try
        {
            // Bound the copy independently of file-picker checks. Removable media
            // may change between inspection and reading; only copied bytes count.
            using (var incoming = File.OpenRead(input))
            using (
                var output = new FileStream(
                    pending,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                long length = 0,
                    expected = record["size"]!.GetValue<long>();
                var buffer = new byte[65536];
                int count;
                while (
                    (
                        count = incoming.Read(
                            buffer,
                            0,
                            (int)Math.Min(buffer.Length, expected - length + 1)
                        )
                    ) > 0
                )
                {
                    length += count;
                    Archive.Require(
                        length <= expected,
                        "External sidecar exceeds its signed length"
                    );
                    output.Write(buffer, 0, count);
                }
                output.Flush(true);
            }
            Files.Verify(pending, record);
            File.Move(pending, cached, true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    public static async Task Materialize(
        RepositoryFile file,
        string cache,
        string destination,
        IReadOnlyList<string> assets,
        bool online,
        bool development,
        JsonNode policy,
        Action<string> log
    )
    {
        var source = file.External ?? throw new IOException("Missing external source");
        ValidateSource(source, policy, development);
        ValidateRecord(file.Record);
        var cached = CachePath(cache, file.Record);
        // Match content first so a browser-renamed file works. A same-name wrong
        // file is rejected explicitly rather than hidden by a network fallback.
        var local = MatchingAsset(assets, file.Record, Files.Text(source["download_name"]));
        if (local is not null)
        {
            log("Verifying local archive " + Path.GetFileName(local));
            Import(local, cached, file.Record);
        }
        if (!File.Exists(cached))
        {
            Archive.Require(
                online,
                "Missing offline archive for "
                    + file.Package
                    + ": "
                    + Files.Text(source["download_name"])
                    + ". Choose the downloaded archive or supply --asset PATH."
            );
            log("Downloading upstream archive " + Files.Text(source["download_name"]));
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await VerifiedDownloads.Fetch(
                client,
                new Uri(Files.Text(source["url"])),
                file.Record,
                cached,
                deadline.Token
            );
        }
        Files.Verify(cached, file.Record);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(cached, destination, true);
        Files.Verify(destination, file.Record);
    }
}
