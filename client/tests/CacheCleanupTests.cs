using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class CacheCleanupTests
{
    static void Require(bool value, string message)
    {
        if (!value)
        {
            throw new Exception(message);
        }
    }

    static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }
        throw new Exception("Unsafe or unapproved cache cleanup was accepted");
    }

    public static void Run()
    {
        using var work = new Workspace();
        var root = Path.Combine(work.Path, "installation");
        var objects = Path.Combine(work.Path, ".installation.online", "objects");
        var bundles = Path.Combine(root, ".wpilib-manager");
        var inventory = new JsonObject { ["org.wpilib.java"] = "1.0.0" };
        var empty = CacheCleanup.Plan(root, inventory);
        Require(
            !Directory.Exists(root) && empty["files"]!.AsArray().Count == 0,
            "Preview created an installation"
        );
        Directory.CreateDirectory(objects);
        Directory.CreateDirectory(bundles);
        var trust = Path.Combine(work.Path, ".installation.online", "tuf", "root-history");
        Directory.CreateDirectory(trust);
        var preserved = new[]
        {
            Path.Combine(root, "installed-package.txt"),
            Path.Combine(root, "user-project.txt"),
            Path.Combine(root, ".wpilib-manager.json"),
            Path.Combine(root, "wpilib-manager"),
            Path.Combine(bundles, "notes.zip"),
            Path.Combine(objects, "notes.txt"),
            Path.Combine(trust, "1025.root.json"),
            Path.Combine(trust, "checkpoint.json"),
        };
        foreach (var path in preserved)
        {
            File.WriteAllText(path, "Must remain byte-for-byte");
        }
        var candidates = new[]
        {
            Path.Combine(bundles, new string('a', 64) + ".zip"),
            Path.Combine(objects, new string('b', 64)),
            Path.Combine(objects, new string('c', 64) + ".partial"),
            Path.Combine(objects, new string('d', 64) + "." + new string('e', 32) + ".tmp"),
            Path.Combine(bundles, new string('f', 64) + ".zip." + new string('e', 32) + ".tmp"),
        };
        foreach (var path in candidates)
        {
            File.WriteAllText(path, "Download bytes");
        }
        JsonObject Plan() => CacheCleanup.Plan(root, inventory);
        var plan = Plan();
        Require(
            plan["files"]!.AsArray().Count == 5
                && plan["selected_cache_bytes"]!.GetValue<long>() == 70,
            "Cleanup selected the wrong files or size"
        );
        var identity = Files.Text(plan["plan_id"]);
        Require(
            identity == Files.Text(Plan()["plan_id"]),
            "Stable cache produced unstable approval"
        );
        using var control = new OperationControl();
        Reject(() => CacheCleanup.Apply(root, inventory, identity, false, control, _ => { }));
        Reject(() => CacheCleanup.Apply(root, inventory, null, true, control, _ => { }));
        File.AppendAllText(candidates[0], " changed");
        Reject(() => CacheCleanup.Apply(root, inventory, identity, true, control, _ => { }));
        Require(candidates.All(File.Exists), "A rejected plan partially removed cache files");
        identity = Files.Text(Plan()["plan_id"]);
        var changedInventory = new JsonObject { ["org.wpilib.java"] = "2.0.0" };
        Reject(() => CacheCleanup.Apply(root, changedInventory, identity, true, control, _ => { }));
        using (var canceled = new OperationControl())
        {
            canceled.Cancel();
            try
            {
                CacheCleanup.Apply(root, inventory, identity, true, canceled, _ => { });
                throw new Exception("Cleanup ignored cancellation");
            }
            catch (OperationCanceledException) { }
        }
        var result = CacheCleanup.Apply(root, inventory, identity, true, control, _ => { });
        Require(
            result["removed_files"]!.GetValue<int>() == 5 && candidates.All(p => !File.Exists(p)),
            "Cleanup missed recognized cache files"
        );
        Require(
            preserved.All(p => File.ReadAllText(p) == "Must remain byte-for-byte"),
            "Cleanup changed installed files, user files or trust history"
        );
        Require(Plan()["files"]!.AsArray().Count == 0, "Cleanup was not idempotent");

        // A filesystem or diagnostic failure can leave a partially cleaned cache.
        // The next attempt must review only the remaining files and need new consent.
        File.WriteAllText(candidates[0], "first copy");
        File.WriteAllText(candidates[1], "second copy");
        identity = Files.Text(Plan()["plan_id"]);
        using (var interrupted = new OperationControl())
        {
            Reject(() =>
                CacheCleanup.Apply(root, inventory, identity, true, interrupted, _ =>
                    throw new IOException("Simulated interruption after unlink")
                )
            );
        }
        Require(
            candidates.Count(File.Exists) == 1,
            "Interrupted cleanup did not retain remaining files"
        );
        var remaining = Files.Text(Plan()["plan_id"]);
        Require(remaining != identity, "Partial cleanup did not invalidate the old approval");
        using (var retry = new OperationControl())
        {
            Reject(() => CacheCleanup.Apply(root, inventory, identity, true, retry, _ => { }));
            CacheCleanup.Apply(root, inventory, remaining, true, retry, _ => { });
        }
        Require(
            preserved.All(p => File.ReadAllText(p) == "Must remain byte-for-byte"),
            "Retry changed preserved files"
        );

        // Links and candidate-shaped directories must not redirect deletion.
        var outside = Path.Combine(work.Path, "outside");
        Directory.CreateDirectory(outside);
        var link = candidates[1];
        Directory.CreateDirectory(link);
        Reject(() => Plan());
        Directory.Delete(link);
        try
        {
            File.CreateSymbolicLink(link, preserved[0]);
            Reject(() => Plan());
            File.Delete(link);
            File.Delete(Path.Combine(objects, "notes.txt"));
            Directory.Delete(objects);
            Directory.CreateSymbolicLink(objects, outside);
            Reject(() => Plan());
            Directory.Delete(objects);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            Console.WriteLine("Symlink cleanup rejection requires Windows symlink privileges");
        }
        Console.WriteLine(
            "Passed scoped cache cleanup, approval, cancellation and trust-preservation contracts"
        );
    }
}
