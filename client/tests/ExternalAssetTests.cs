using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class ExternalAssetTests
{
    static void Require(bool value, string message)
    {
        if (!value)
            throw new Exception(message);
    }

    static async Task Reject(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (IOException)
        {
            return;
        }
        throw new Exception("Invalid external archive was accepted");
    }

    public static async Task Run()
    {
        using var work = new Workspace();
        var policy = new JsonObject
        {
            ["external_origins"] = new JsonArray("https://assets.example.org"),
        };
        var source = new JsonObject
        {
            ["url"] = "https://assets.example.org/editor.zip?download=1",
            ["download_name"] = "editor.zip",
        };
        var bytes = Encoding.UTF8.GetBytes("signed external archive content");
        var record = new JsonObject
        {
            ["size"] = (long)bytes.Length,
            ["sha256"] = Storage.Hash(bytes),
        };
        var file = new RepositoryFile(
            "editor",
            "org.example.editor/1.0.0upstream.zip",
            record,
            "org.example.editor",
            source
        );
        foreach (
            var url in new[]
            {
                "https://other.example.org/editor.zip",
                "https://assets.example.org@other.example.org/file.zip",
                "https://@assets.example.org/editor.zip",
                "https://assets.example.org/editor.zip#fragment",
                "http://assets.example.org/editor.zip",
                "https://assets.example.org\\other/file.zip",
            }
        )
        {
            var bad = source.DeepClone().AsObject();
            bad["url"] = url;
            await Reject(() =>
            {
                ExternalAssets.ValidateSource(bad, policy, false);
                return Task.CompletedTask;
            });
        }
        foreach (
            var name in new[] { "../editor.zip", "CON.zip", "editor.exe", "folder/editor.zip" }
        )
        {
            var bad = source.DeepClone().AsObject();
            bad["download_name"] = name;
            await Reject(() =>
            {
                ExternalAssets.ValidateSource(bad, policy, false);
                return Task.CompletedTask;
            });
        }
        await Reject(() =>
        {
            ExternalAssets.Origin("http://127.0.0.1:18765", false);
            return Task.CompletedTask;
        });
        Require(
            ExternalAssets.Origin("http://127.0.0.1:18765/archive.zip", true)
                == "http://127.0.0.1:18765",
            "Explicit fixture origin changed"
        );
        var release = new JsonObject { ["schema"] = 1, ["external_files"] = new JsonObject() };
        await Reject(() =>
        {
            ExternalAssets.ValidateRelease(release, policy, false);
            return Task.CompletedTask;
        });
        release["schema"] = 2;
        await Reject(() =>
        {
            ExternalAssets.ValidateRelease(release, policy, false);
            return Task.CompletedTask;
        });
        var cache = Path.Combine(work.Path, "cache");
        var destination = Path.Combine(work.Path, "staging", "archive.zip");
        var local = Path.Combine(work.Path, "editor.zip");
        Require(
            !ExternalAssets.Prerequisites([file], cache, [], false)["ready"]!.GetValue<bool>(),
            "Missing archive was ready offline"
        );
        Require(
            ExternalAssets.Prerequisites([file], cache, [], true)["ready"]!.GetValue<bool>(),
            "Authorized online download blocked"
        );
        await Reject(() =>
            ExternalAssets.Materialize(file, cache, destination, [], false, false, policy, _ => { })
        );
        Require(!File.Exists(destination), "Missing archive created staging payload");
        File.WriteAllBytes(local, bytes.Concat(new byte[] { 0 }).ToArray());
        await Reject(() =>
            ExternalAssets.Materialize(file, cache, destination, [local], false, false, policy, _ =>
            { })
        );
        Require(
            !File.Exists(ExternalAssets.CachePath(cache, record)),
            "Bad sidecar entered verified cache"
        );
        File.WriteAllBytes(local, bytes);
        var renamed = Path.Combine(work.Path, "browser-renamed.zip");
        File.Move(local, renamed);
        await ExternalAssets.Materialize(
            file,
            cache,
            destination,
            [renamed],
            false,
            false,
            policy,
            _ => { }
        );
        File.Delete(renamed);
        File.Delete(destination);
        await ExternalAssets.Materialize(file, cache, destination, [], false, false, policy, _ =>
        { });
        Require(File.ReadAllBytes(destination).SequenceEqual(bytes), "Retained archive changed");
        File.WriteAllText(ExternalAssets.CachePath(cache, record), "corrupt");
        Require(
            !ExternalAssets.Prerequisites([file], cache, [], false)["ready"]!.GetValue<bool>(),
            "Corrupt cache was ready"
        );
        await Reject(() =>
            ExternalAssets.Materialize(file, cache, destination, [], false, false, policy, _ => { })
        );
        Require(
            ExternalAssets.Prerequisites([], cache, [], false)["ready"]!.GetValue<bool>(),
            "Unselected archive blocked removal"
        );
        var request = Request.Parse(["--asset", "first.zip", "--asset", "second.zip"]);
        Require(
            request.Assets.SequenceEqual(new[] { "first.zip", "second.zip" }),
            "Repeated asset arguments lost"
        );
        Require(request.DownloadAssets is null, "CLI enabled downloads without opt-in");
        Require(
            Request.Parse(["--download-assets"]).DownloadAssets == true,
            "Download opt-in lost"
        );
        Require(
            Request.Parse(["--no-download-assets"]).DownloadAssets == false,
            "Offline choice lost"
        );
        foreach (bool? download in new bool?[] { null, false, true })
        {
            request.Command = "install";
            request.DownloadAssets = download;
            var decoded = CoordinatorRequest.Decode(CoordinatorRequest.Encode(request));
            Require(
                decoded.DownloadAssets == download,
                "Coordinator changed archive download policy"
            );
            Require(
                new OperationRetry(request).CreateRequest().DownloadAssets == download,
                "Retry changed archive download policy"
            );
        }
        Console.WriteLine(
            "Passed external source policy, local archive import, prerequisite and retained-cache checks"
        );
    }
}
