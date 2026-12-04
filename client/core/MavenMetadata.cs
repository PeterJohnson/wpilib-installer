using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Wpilib.Installer;

// Derived A-level Maven indexes. Package bytes, POMs and snapshot/plugin metadata
// remain untouched. Callers hold the installation lease across scan and publication.
internal static class MavenMetadata
{
    const int FileLimit = 4 * 1024 * 1024;
    const int ReceiptLimit = 32 * 1024 * 1024;
    const int IndexLimit = 10000;
    static readonly string[] Suffixes = ["", ".sha1", ".sha256", ".sha512", ".md5"];

    static bool Segment(string value) =>
        value.Length is > 0 and <= 200
        && value is not "." and not ".."
        && value.All(c => char.IsAsciiLetterOrDigit(c) || "-_.+".Contains(c));

    static bool MetadataName(string name)
    {
        var parts = name.Split('/');
        return parts.Length >= 4
            && parts.Length <= 64
            && parts[0] == "maven"
            && parts.Skip(1).SkipLast(1).All(Segment)
            && Suffixes.Append(".asc").Any(s => parts[^1] == "maven-metadata.xml" + s);
    }

    static byte[]? Read(string root, string name)
    {
        string path = RecoveryFiles.Under(root, name);
        if (RecoveryFiles.Attributes(path) is null)
            return null;
        Files.RejectLink(path);
        return Storage.ReadBounded(path, FileLimit, "Maven metadata");
    }

    static XDocument Xml(byte[] bytes, string name)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(
                stream,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = FileLimit,
                }
            );
            return XDocument.Load(reader);
        }
        catch (XmlException e)
        {
            throw new IOException("Invalid Maven XML: " + name, e);
        }
    }

    static void CheckPom(byte[] bytes, string path, string group, string artifact, string version)
    {
        var project = Xml(bytes, path).Root;
        Archive.Require(project?.Name.LocalName == "project", "Invalid Maven POM: " + path);
        XNamespace ns = project!.Name.Namespace;
        string? Value(string key) =>
            (string?)project.Element(ns + key)
            ?? (
                key == "artifactId"
                    ? null
                    : (string?)project.Element(ns + "parent")?.Element(ns + key)
            );
        foreach (
            var (key, expected) in new[]
            {
                ("groupId", group),
                ("artifactId", artifact),
                ("version", version),
            }
        )
        {
            string? actual = Value(key)?.Trim();
            // Published CI-friendly POMs may retain properties. The repository layout
            // still supplies the concrete coordinate; Gradle resolves POM properties.
            Archive.Require(
                actual is not null
                    && (actual == expected || actual.Contains("${", StringComparison.Ordinal)),
                "Maven POM coordinate differs from its repository path: " + path
            );
        }
    }

    static Dictionary<string, byte[]> Scan(string root, CancellationToken token)
    {
        var modules = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        string repository = RecoveryFiles.Under(root, "maven");
        RecoveryFiles.Directory(repository);
        if (!Directory.Exists(repository))
            return new(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push("maven");
        int count = 0;
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (
                string path in Directory.EnumerateFileSystemEntries(
                    RecoveryFiles.Under(root, directory)
                )
            )
            {
                token.ThrowIfCancellationRequested();
                Archive.Require(++count <= 250000, "Maven repository exceeds the scan limit");
                string name = directory + "/" + Path.GetFileName(path);
                var attributes = File.GetAttributes(path);
                Archive.Require(
                    (attributes & FileAttributes.ReparsePoint) == 0,
                    "Maven repository contains a link: " + path
                );
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Archive.Require(
                        name.Count(c => c == '/') < 63,
                        "Maven repository is too deeply nested"
                    );
                    pending.Push(name);
                    continue;
                }
                var parts = name.Split('/');
                if (parts.Length < 5 || !parts.Skip(1).SkipLast(1).All(Segment))
                    continue;
                string artifact = parts[^3],
                    version = parts[^2],
                    file = parts[^1];
                string prefix = artifact + "-" + version;
                bool coordinateFile =
                    file.StartsWith(prefix + ".", StringComparison.Ordinal)
                    || file.StartsWith(prefix + "-", StringComparison.Ordinal);
                // Timestamped snapshots keep their publisher-provided version-level mapping.
                if (!coordinateFile && version.EndsWith("-SNAPSHOT", StringComparison.Ordinal))
                    coordinateFile = Regex.IsMatch(
                        file,
                        "^"
                            + Regex.Escape(artifact + "-" + version[..^9])
                            + @"-\d{8}\.\d{6}-\d+(?:[.-])",
                        RegexOptions.CultureInvariant
                    );
                // Incomplete downloads and sidecars alone do not make a version available.
                string extension = Path.GetExtension(file);
                if (
                    !coordinateFile
                    || extension
                        is ".sha1"
                            or ".sha256"
                            or ".sha512"
                            or ".md5"
                            or ".asc"
                            or ".lastUpdated"
                            or ".part"
                            or ".tmp"
                            or ".lock"
                            or ""
                )
                    continue;
                if (extension == ".pom")
                    CheckPom(
                        Read(root, name)!,
                        name,
                        string.Join('.', parts[1..^3]),
                        artifact,
                        version
                    );
                string module = string.Join('/', parts[..^2]);
                if (!modules.TryGetValue(module, out var versions))
                {
                    Archive.Require(modules.Count < IndexLimit, "Too many Maven artifacts");
                    modules.Add(module, versions = new(StringComparer.Ordinal));
                }
                versions.Add(version);
            }
        }
        var desired = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (module, versions) in modules)
        {
            var parts = module.Split('/');
            // Ordering is deliberately not a home-grown Maven/Gradle version comparator.
            // Consumers select from the complete list using their own version semantics.
            var xml = new XElement(
                "metadata",
                new XElement("groupId", string.Join('.', parts[1..^1])),
                new XElement("artifactId", parts[^1]),
                new XElement(
                    "versioning",
                    new XElement("versions", versions.Select(v => new XElement("version", v)))
                )
            );
            byte[] bytes = Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + xml + "\n"
            );
            Archive.Require(bytes.Length <= FileLimit, "Maven version index is too large");
            string name = module + "/maven-metadata.xml";
            desired.Add(name, bytes);
            foreach (
                var (suffix, hash) in new[]
                {
                    (".sha1", SHA1.HashData(bytes)),
                    (".sha256", SHA256.HashData(bytes)),
                    (".sha512", SHA512.HashData(bytes)),
                    (".md5", MD5.HashData(bytes)),
                }
            )
                desired.Add(
                    name + suffix,
                    Encoding.ASCII.GetBytes(Convert.ToHexStringLower(hash) + "\n")
                );
        }
        return desired;
    }

    internal static JsonObject Refresh(
        string root,
        JsonObject packages,
        bool replace = false,
        CancellationToken token = default,
        Action<string>? checkpoint = null
    )
    {
        var desired = Scan(root, token); // Validate the whole input before changing any index.
        string receipt = RecoveryFiles.Under(root, ".wpilib-manager/maven-metadata.json");
        if (RecoveryFiles.Attributes(receipt) is not null)
            Files.RejectLink(receipt);
        JsonObject owned = RecoveryFiles.Attributes(receipt) is null
            ? new()
            : Storage.Object(Storage.ReadBounded(receipt, ReceiptLimit, "Maven metadata receipt"));
        Archive.Require(
            owned.Count <= IndexLimit * 6
                && owned.All(p =>
                    MetadataName(p.Key)
                    && p.Value is JsonArray a
                    && a.Count is > 0 and <= 2
                    && a.All(v =>
                        v is JsonValue value
                        && value.TryGetValue<string>(out var h)
                        && h.Length == 64
                        && h.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
                    )
                ),
            "Invalid Maven metadata ownership receipt"
        );
        var protectedNames = packages
            .SelectMany(p => p.Value!["file_records"]!.AsObject().Select(f => f.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = owned
            .Select(p => p.Key)
            .Union(desired.Keys)
            .Concat(
                desired
                    .Keys.Where(n => n.EndsWith("/maven-metadata.xml", StringComparison.Ordinal))
                    .Select(n => n + ".asc")
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var observed = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        var conflicts = new List<string>();
        foreach (string name in names)
        {
            token.ThrowIfCancellationRequested();
            Archive.Require(
                !protectedNames.Contains(name),
                "Package-owned Maven metadata cannot be regenerated: " + name
            );
            var bytes = Read(root, name);
            observed.Add(name, bytes);
            if (
                bytes is not null
                && (
                    owned[name] is not JsonArray hashes
                    || !hashes.Any(h => Files.Text(h) == Storage.Hash(bytes))
                )
            )
            {
                // A directory can be both a group and artifact. Never replace Maven's
                // plugin-prefix or timestamped-snapshot records with an artifact index.
                if (replace && name.EndsWith("/maven-metadata.xml", StringComparison.Ordinal))
                {
                    XDocument? document = null;
                    try
                    {
                        document = Xml(bytes, name);
                    }
                    catch (IOException) { }
                    Archive.Require(
                        document is null
                            || !document
                                .Descendants()
                                .Any(e =>
                                    e.Name.LocalName
                                        is "plugins"
                                            or "snapshot"
                                            or "snapshotVersions"
                                ),
                        "Snapshot or plugin-prefix metadata must be preserved: " + name
                    );
                }
                conflicts.Add(name);
            }
        }
        Archive.Require(
            replace || conflicts.Count == 0,
            "Existing or edited Maven metadata was preserved: "
                + string.Join(", ", conflicts.Take(5))
                + ". Review it, then use --replace-maven-metadata to back it up and regenerate it."
        );
        string? backup = null;
        if (conflicts.Count > 0)
        {
            backup = ".wpilib-manager/maven-metadata-backups/" + Guid.NewGuid().ToString("N");
            foreach (string name in conflicts)
            {
                token.ThrowIfCancellationRequested();
                string path = RecoveryFiles.Under(root, backup + "/" + name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                DurableFile.Write(path, observed[name]!);
            }
        }
        int written = 0,
            removed = 0;
        void Save()
        {
            var bytes = Archive.Canonical(owned);
            Archive.Require(
                bytes.Length <= ReceiptLimit,
                "Maven metadata receipt exceeds its limit"
            );
            Directory.CreateDirectory(Path.GetDirectoryName(receipt)!);
            DurableFile.Write(receipt, bytes);
        }
        foreach (string name in names)
        {
            token.ThrowIfCancellationRequested();
            string path = RecoveryFiles.Under(root, name);
            byte[]? actualBytes = Read(root, name);
            string? actual = actualBytes is null ? null : Storage.Hash(actualBytes);
            Archive.Require(
                actual == (observed[name] is { } prior ? Storage.Hash(prior) : null),
                "Maven metadata changed during refresh: " + name
            );
            if (!desired.TryGetValue(name, out var bytes))
            {
                if (actual is not null)
                {
                    File.Delete(path);
                    DurableFile.DirectoryBarrier(Path.GetDirectoryName(path)!);
                    removed++;
                }
                if (actual is not null || owned.ContainsKey(name))
                    Prune(root, Path.GetDirectoryName(path)!);
                if (owned.Remove(name))
                    Save();
                continue;
            }
            string next = Storage.Hash(bytes);
            if (actual != next)
            {
                owned[name] = actual is null ? new JsonArray(next) : new JsonArray(actual, next);
                Save();
                checkpoint?.Invoke("prepared");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                DurableFile.Write(path, bytes);
                written++;
                checkpoint?.Invoke("written");
            }
            if (
                owned[name] is not JsonArray saved
                || saved.Count != 1
                || Files.Text(saved[0]) != next
            )
            {
                owned[name] = new JsonArray(next);
                Save();
            }
        }
        return new JsonObject
        {
            ["status"] = "ok",
            ["artifacts"] = desired.Count / 5,
            ["written_files"] = written,
            ["removed_files"] = removed,
            ["backup"] = backup is null ? null : Path.Combine(root, backup),
        };
    }

    static void Prune(string root, string directory)
    {
        string repository = Path.Combine(root, "maven");
        while (directory.Length >= repository.Length)
        {
            RecoveryFiles.Directory(directory);
            if (!Directory.Exists(directory))
            {
                directory = Path.GetDirectoryName(directory)!;
                continue;
            }
            if (Directory.EnumerateFileSystemEntries(directory).Any())
                break;
            Directory.Delete(directory);
            DurableFile.DirectoryBarrier(Path.GetDirectoryName(directory)!);
            directory = Path.GetDirectoryName(directory)!;
        }
    }

    internal static JsonObject TryRefresh(string root, JsonObject packages, Action<string> log)
    {
        try
        {
            return Refresh(root, packages);
        }
        catch (Exception e)
            when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log(
                "Packages are committed, but Maven metadata needs attention. Run --command refresh-maven-metadata --root \""
                    + root
                    + "\". "
                    + e.Message
            );
            return new JsonObject { ["status"] = "error", ["error"] = e.Message };
        }
    }
}
