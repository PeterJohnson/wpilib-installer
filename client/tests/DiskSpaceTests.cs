using System.IO.Compression;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class DiskSpaceTests
{
    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    static void Reject<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new Exception("Expected " + typeof(T).Name);
    }

    public static void Run()
    {
        const long mib = 1024 * 1024;
        // Installation, cache and temporary paths may all consume the same free
        // space. Individually fitting allocations must not pass in aggregate.
        var requests = new[]
        {
            new SpaceRequest("Installation", "/install", 80 * mib),
            new SpaceRequest("Cache", "/cache", 80 * mib),
            new SpaceRequest("Extraction", "/temp", 80 * mib),
        };
        var grouped = DiskSpace.Assess(requests, path => new VolumeCapacity(
            "shared",
            path,
            path == "/cache" ? 300 * mib : 320 * mib,
            false
        ));
        var row = grouped["filesystems"]![0]!;
        Require(grouped["filesystems"]!.AsArray().Count == 1, "Aliased volumes were not grouped");
        Require(
            row["additional_bytes"]!.GetValue<long>() == 240 * mib,
            "Allocations were not summed"
        );
        Require(
            row["available_bytes"]!.GetValue<long>() == 300 * mib,
            "Smallest observation was lost"
        );
        Require(
            !grouped["sufficient"]!.GetValue<bool>(),
            "Shared-volume capacity was overcommitted"
        );
        Reject<IOException>(() => DiskSpace.RequireEnough(grouped));
        var separate = DiskSpace.Assess(requests, path => new VolumeCapacity(
            path,
            path,
            150 * mib,
            false
        ));
        Require(separate["filesystems"]!.AsArray().Count == 3, "Separate filesystems were merged");
        DiskSpace.RequireEnough(separate);
        var exact = DiskSpace.Assess([new("Payload", "/install", mib)], path => new VolumeCapacity(
            "shared",
            path,
            DiskSpace.Reserve + mib,
            false
        ));
        DiskSpace.RequireEnough(exact);
        var readOnly = DiskSpace.Assess(requests, path => new VolumeCapacity(
            "shared",
            path,
            1024 * mib,
            path == "/cache"
        ));
        Reject<IOException>(() => DiskSpace.RequireEnough(readOnly));
        var large = DiskSpace.Assess(
            [new("Payload", "/install", 4000 * mib)],
            path => new VolumeCapacity("large", path, 5000 * mib, false)
        );
        Require(
            large["filesystems"]![0]!["reserve_bytes"]!.GetValue<long>() == 200 * mib,
            "Large operations did not receive a proportional reserve"
        );
        Reject<IOException>(() => DiskSpace.Assess([new("Bad", "/install", -1)]));
        Reject<IOException>(() => DiskSpace.Assess(requests, path => new("bad", path, -1, false)));
        Reject<OverflowException>(() =>
            DiskSpace.Assess([new("Huge", "/install", long.MaxValue)], path =>
                new("huge", path, long.MaxValue, false)
            )
        );
        DiskSpace.RequireEnough(
            DiskSpace.Assess([new("Nothing", "/missing", 0)], _ =>
                throw new Exception("No-op should not probe storage")
            )
        );

        using var zipBytes = new MemoryStream();
        using (var zip = new ZipArchive(zipBytes, ZipArchiveMode.Create, true))
        {
            using (var output = zip.CreateEntry("payload").Open())
                output.Write(new byte[20000]);
            zip.CreateEntry("empty/");
        }
        zipBytes.Position = 0;
        Require(
            DiskSpace.ExpandedZipBytes(zipBytes) == 20000 + 2 * 4096,
            "ZIP budget used compressed size or omitted allocation overhead"
        );
        Require(zipBytes.CanRead, "Estimating closed the caller's archive stream");

        var temp = Path.Combine(
            Path.GetTempPath(),
            "wpilib-space-test-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(temp);
        try
        {
            string staged;
            using (var workspace = new Workspace(temp))
            {
                staged = workspace.Path;
                Require(Path.GetDirectoryName(staged) == temp, "Bulk staging used system temp");
                using var other = new Workspace(temp);
                Require(other.Path != staged, "Concurrent workspaces shared a directory");
                File.WriteAllText(Path.Combine(staged, "owned"), "staged package");
                if (!OperatingSystem.IsWindows())
                {
                    Require(
                        (File.GetUnixFileMode(staged) & (UnixFileMode)63) == 0,
                        "Bulk staging is accessible to other users"
                    );
                }
            }
            Require(!Directory.Exists(staged), "Disposed staging workspace was retained");
            Require(Directory.Exists(temp), "Workspace cleanup deleted its parent");
            // Exercise the native ABI on every CI OS, including nearest-existing
            // parents and filesystem identity through POSIX symbolic links.
            var actual = DiskSpace.Inspect(Path.Combine(temp, "not-created", "install"));
            Require(
                actual.AvailableBytes > 0 && actual.Id.Length > 0 && !actual.ReadOnly,
                "Native storage probe did not find the writable test filesystem"
            );
            var drive = new DriveInfo(temp);
            Require(
                actual.AvailableBytes <= drive.TotalSize,
                "Native free space exceeds the filesystem capacity"
            );
            Require(
                Math.Abs(actual.AvailableBytes - drive.AvailableFreeSpace) < 256L * mib,
                "Native probe disagrees with the runtime's independent free-space observation"
            );
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(Path.Combine(temp, "alias"), temp);
                Require(
                    DiskSpace.Inspect(Path.Combine(temp, "alias", "future")).Id == actual.Id,
                    "Native probe treated a linked path as separate storage"
                );
                Directory.Delete(Path.Combine(temp, "alias"));
            }
        }
        finally
        {
            Directory.Delete(temp, true);
        }

        var plan = PlanPreview.Create("/install", "update", new(), new(), [], null);
        var approved = Files.Text(plan["plan_id"]);
        plan["storage"] = grouped;
        PlanPreview.RequireApproval(plan, approved);
        plan["storage"] = separate;
        PlanPreview.RequireApproval(plan, approved);
        Console.WriteLine(
            "Passed storage aggregation, capacity, archive and native filesystem checks"
        );
    }
}
