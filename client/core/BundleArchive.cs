using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// Inspect every central-directory entry, but read payload bytes only when needed.
// Metadata-only planning never treats unexamined payloads as verified.
internal sealed class BundleArchive : IDisposable
{
    readonly ZipArchive archive;
    readonly Dictionary<string, ZipArchiveEntry> files = new(StringComparer.Ordinal);

    public BundleArchive(string path)
    {
        var input = File.OpenRead(path);
        try
        {
            archive = new ZipArchive(input, ZipArchiveMode.Read);
            Archive.Require(archive.Entries.Count <= 200000, "Too many archive members");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var regular = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? root = null;
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.TrimEnd('/');
                Files.Safe(name);
                var mode = (entry.ExternalAttributes >> 16) & 0xf000;
                Archive.Require(mode is 0 or 0x8000 or 0x4000, "Archive special file rejected");
                Archive.Require(names.Add(name), "Duplicate archive member");
                total = checked(total + entry.Length);
                Archive.Require(total <= 100L * 1024 * 1024 * 1024, "Archive exceeds 100 GiB");
                var slash = name.IndexOf('/');
                var top = slash < 0 ? name : name[..slash];
                root ??= top;
                Archive.Require(root == top, "Expected one bundle directory");
                if (entry.FullName.EndsWith('/'))
                {
                    continue;
                }
                Archive.Require(slash >= 0, "Expected one bundle directory");
                regular.Add(name);
                files.Add(name[(slash + 1)..], entry);
            }
            foreach (var name in names)
            {
                var parent = name;
                while (parent.LastIndexOf('/') is var index && index >= 0)
                {
                    parent = parent[..index];
                    Archive.Require(!regular.Contains(parent), "Archive file/directory conflict");
                }
            }
        }
        catch
        {
            // ZipArchive can throw before taking ownership of the stream.
            archive?.Dispose();
            input.Dispose();
            throw;
        }
    }

    public bool Contains(string name) => files.ContainsKey(name);

    ZipArchiveEntry Entry(string name) =>
        files.GetValueOrDefault(name)
        ?? throw new IOException("Bundle omits repository file: " + name);

    public void Metadata(string name, string destination)
    {
        var entry = Entry(name);
        Archive.Require(entry.Length <= Storage.Limit, "Bundle metadata exceeds 8 MiB");
        using var input = entry.Open();
        Files.CopyHashed(input, destination, entry.Length);
    }

    public void CheckRecord(string name, JsonNode record) =>
        Archive.Require(
            Entry(name).Length == record["size"]!.GetValue<long>(),
            "Bundle file length differs from signed record: " + name
        );

    public void Materialize(
        string name,
        string destination,
        JsonNode record,
        CancellationToken cancellationToken = default
    )
    {
        using var input = Entry(name).Open();
        Files.CopyVerified(input, destination, record, cancellationToken);
    }

    public void Dispose() => archive.Dispose();
}
