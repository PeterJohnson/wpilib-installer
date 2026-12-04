using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class OperationProgressTests
{
    public static void Run()
    {
        PackagePositions();
        using var control = new OperationControl();
        control.Stage(OperationStage.PreparingPackages);
        Parallel.For(0, 4, _ =>
        {
            for (int i = 0; i < 1000; i++)
            {
                control.Advance(65536);
            }
        });
        if (control.Progress.Bytes != 4L * 1000 * 65536 || control.Progress.TotalBytes is not null)
        {
            throw new Exception("Parallel downloads lost bytes or invented an overall total");
        }
        using var work = new Workspace();
        var bytes = new byte[150000];
        var destination = Path.Combine(work.Path, "copied");
        control.Stage(OperationStage.CopyingBundle, bytes.Length);
        using (var input = new MemoryStream(bytes))
        {
            Files.CopyHashed(input, destination, bytes.Length, copied: control.Advance);
        }
        if (
            control.Progress.Bytes != bytes.Length
            || !File.ReadAllBytes(destination).SequenceEqual(bytes)
        )
        {
            throw new Exception("Copy progress did not account for the final partial chunk");
        }
        File.Delete(destination);
        control.Stage(OperationStage.CopyingBundle, bytes.Length);
        try
        {
            using var input = new MemoryStream(bytes);
            Files.CopyHashed(
                input,
                destination,
                bytes.Length,
                new string('0', 64),
                copied: control.Advance
            );
            throw new Exception("Progress completed a corrupt copy");
        }
        catch (IOException) { }
        if (File.Exists(destination) || Directory.EnumerateFiles(work.Path).Any())
        {
            throw new Exception("Progress bypassed atomic verification or leaked a temporary copy");
        }
        if (control.HasStartedApplying || !control.Cancel())
        {
            throw new Exception("A completed byte counter crossed the apply boundary");
        }
        control.Stage(OperationStage.CheckingSource);
        if (control.Progress.Bytes != 0 || control.Progress.TotalBytes is not null)
        {
            throw new Exception("Phase transition retained misleading byte progress");
        }
        Console.WriteLine(
            "Passed concurrent transfer progress, bounded copy and verification boundaries"
        );
    }

    static void PackagePositions()
    {
        using var control = new OperationControl();
        JsonNode first = new JsonObject { ["sha256"] = "first", ["size"] = 100L };
        JsonNode second = new JsonObject { ["sha256"] = "second", ["size"] = 200L };
        var progress = new PackageProgress([first, second, first], control);
        if (control.Progress.TotalBytes != 300 || control.Progress.Bytes != 0)
            throw new Exception("Shared package object inflated the total");
        Parallel.Invoke(() => progress.Report(first, 40), () => progress.Report(second, 120));
        if (control.Progress.Bytes != 160)
            throw new Exception("Parallel object progress lost positions");
        progress.Report(first, 0); // Range ignored or a replica starts over.
        progress.Report(second, 120); // Retry reports the same resumed prefix.
        if (control.Progress.Bytes != 120)
            throw new Exception("Restarted/resumed transfer inflated progress");
        progress.Report(first, 100);
        progress.Report(second, 200); // Verified cache hit completes without traffic.
        using var frontend = new OperationControl();
        frontend.ReceiveProgress(control.Progress);
        if (
            frontend.Progress.Bytes != 300
            || frontend.Progress.TotalBytes != 300
            || control.HasStartedApplying
        )
            throw new Exception("Package progress lost its total or granted apply consent");
        try
        {
            progress.Report(first, 101);
            throw new Exception("Oversized progress was accepted");
        }
        catch (IOException) { }
    }
}
