using Wpilib.Installer;

internal static class OperationProgressTests
{
    public static void Run()
    {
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
}
