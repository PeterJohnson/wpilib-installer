using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Wpilib.Installer;

internal static class MavenMetadataTests
{
    internal static void Run()
    {
        using var work = new Workspace();
        string root = Path.Combine(work.Path, "SDK with spaces");
        Directory.CreateDirectory(root);
        string module = "maven/org/example/demo";
        string index = module + "/maven-metadata.xml";
        string Put(string name, string text)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        void Pom(string version, bool inherited = false)
        {
            Put(
                module + "/" + version + "/demo-" + version + ".pom",
                "<project xmlns=\"http://maven.apache.org/POM/4.0.0\">"
                    + (
                        inherited
                            ? "<parent><groupId>org.example</groupId><artifactId>parent</artifactId><version>"
                                + version
                                + "</version></parent>"
                            : "<groupId>org.example</groupId><version>" + version + "</version>"
                    )
                    + "<artifactId>demo</artifactId></project>"
            );
        }
        JsonObject Refresh(bool replace = false, Action<string>? fault = null) =>
            MavenMetadata.Refresh(root, new JsonObject(), replace, checkpoint: fault);
        string[] Versions() =>
            XDocument
                .Load(Path.Combine(root, index))
                .Descendants("version")
                .Select(e => e.Value)
                .ToArray();
        void Require(bool value, string message)
        {
            if (!value)
                throw new Exception(message);
        }
        void Reject(Action action)
        {
            try
            {
                action();
            }
            catch (IOException)
            {
                return;
            }
            throw new Exception("Unsafe Maven metadata refresh succeeded");
        }
        Pom("1.9");
        Pom("1.10", true);
        Pom("2.0-SNAPSHOT");
        var first = Refresh();
        Require(
            first["artifacts"]!.GetValue<int>() == 1
                && Versions().SequenceEqual(new[] { "1.10", "1.9", "2.0-SNAPSHOT" }),
            "Incomplete version index"
        );
        byte[] original = File.ReadAllBytes(Path.Combine(root, index));
        Require(
            Refresh()["written_files"]!.GetValue<int>() == 0,
            "Metadata refresh is not idempotent"
        );
        Require(
            File.ReadAllText(Path.Combine(root, index + ".sha256")).Trim()
                == Storage.Hash(original),
            "Invalid metadata checksum"
        );
        Directory.Delete(Path.Combine(root, module, "1.9"), true);
        Pom("3.0");
        Refresh();
        Require(
            Versions().SequenceEqual(new[] { "1.10", "2.0-SNAPSHOT", "3.0" }),
            "Install/removal did not update versions"
        );
        // A caller-installed artifact without a POM is still indexable (e.g. classifier ZIPs).
        Put(module + "/4.0/demo-4.0-headers.zip", "external artifact");
        Refresh();
        Require(Versions().Contains("4.0"), "External artifact omitted");
        Put(module + "/99.0/demo-99.0.jar.lastUpdated", "failed download");
        Put(module + "/99.0/demo-99.0.jar.part", "incomplete download");
        Put(module + "/99.0/demo-99.0.jar.sha1", "orphan checksum");
        Put(
            module + "/7.0-SNAPSHOT/demo-7.0-20261204.120000-1.pom",
            "<project><groupId>org.example</groupId><artifactId>demo</artifactId><version>7.0-SNAPSHOT</version></project>"
        );
        Refresh();
        Require(
            !Versions().Contains("99.0") && Versions().Contains("7.0-SNAPSHOT"),
            "Incomplete downloads indexed or timestamped snapshot omitted"
        );
        Reject(() => Request.Parse(new[] { "--replace-maven-metadata" }));
        foreach (string phase in new[] { "prepared", "written" })
        {
            Pom("5.0");
            Reject(() =>
                Refresh(fault: step =>
                {
                    if (step == phase)
                        throw new IOException("interrupted");
                })
            );
            Refresh();
            Require(Versions().Contains("5.0"), "Interrupted write did not resume");
            Directory.Delete(Path.Combine(root, module, "5.0"), true);
            Refresh();
        }
        Put(index, "user-edited index");
        Put(index + ".asc", "external signature");
        Reject(() => Refresh());
        var messages = new List<string>();
        var warning = MavenMetadata.TryRefresh(root, new JsonObject(), messages.Add);
        Require(
            Files.Text(warning["status"]) == "error"
                && messages.Single().Contains("Packages are committed", StringComparison.Ordinal)
                && messages.Single().Contains("refresh-maven-metadata", StringComparison.Ordinal),
            "Post-commit failure did not provide independent repair instructions"
        );
        var replaced = Refresh(true);
        string backup = Files.Text(replaced["backup"]);
        Require(
            File.ReadAllText(Path.Combine(backup, index)) == "user-edited index"
                && File.ReadAllText(Path.Combine(backup, index + ".asc")) == "external signature"
                && !File.Exists(Path.Combine(root, index + ".asc")),
            "Explicit replacement did not back up old files"
        );
        Put(module + "/2.0-SNAPSHOT/maven-metadata.xml", "snapshot mappings");
        Put("maven/org/example/maven-metadata.xml", "plugin prefixes");
        Refresh();
        Require(
            File.ReadAllText(Path.Combine(root, module, "2.0-SNAPSHOT/maven-metadata.xml"))
                == "snapshot mappings",
            "Snapshot metadata changed"
        );
        Put(index, "<metadata><plugins><plugin /></plugins></metadata>");
        Reject(() => Refresh(true));
        File.Delete(Path.Combine(root, index));
        Refresh();
        var packages = new JsonObject
        {
            ["signed"] = new JsonObject
            {
                ["file_records"] = new JsonObject { [index] = new JsonObject() },
            },
        };
        Reject(() => MavenMetadata.Refresh(root, packages, true));
        string invalid = Put(
            module + "/6.0/demo-6.0.pom",
            "<!DOCTYPE project [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><project>&x;</project>"
        );
        original = File.ReadAllBytes(Path.Combine(root, index));
        Reject(() => Refresh());
        Require(
            File.ReadAllBytes(Path.Combine(root, index)).SequenceEqual(original),
            "Invalid POM changed metadata"
        );
        File.Delete(invalid);
        Directory.Delete(Path.GetDirectoryName(invalid)!);
        if (!OperatingSystem.IsWindows())
        {
            string link = Path.Combine(root, "maven/link");
            Directory.CreateSymbolicLink(link, work.Path);
            Reject(() => Refresh());
            Directory.Delete(link);
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            MavenMetadata.Refresh(root, new JsonObject(), token: cancelled.Token);
            throw new Exception("Cancellation ignored");
        }
        catch (OperationCanceledException) { }
        foreach (string dir in Directory.GetDirectories(Path.Combine(root, module)))
            Directory.Delete(dir, true);
        File.Delete(Path.Combine(root, "maven/org/example/maven-metadata.xml"));
        Refresh();
        Require(
            !Directory.Exists(Path.Combine(root, "maven")),
            "Removed artifacts retained metadata or empty repository directories"
        );
        Require(Refresh()["written_files"]!.GetValue<int>() == 0, "Empty refresh changed files");
        Console.WriteLine(
            "Passed Maven metadata generation, external artifacts, checksums, removal, ownership, backup, interruption, XML/link guards and cancellation"
        );
    }
}
