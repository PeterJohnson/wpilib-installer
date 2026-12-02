using System.Diagnostics;
using Wpilib.Installer.Launcher;
using Wpilib.Installer.Processes;

// This native child is test tooling, never part of the delivered application.
// Bound even a broken launcher's pipe deadlock without trusting stored PIDs.
using var deadline = new Timer(_ => Environment.Exit(97), null, 20000, Timeout.Infinite);
if (args.Contains("contracts"))
{
    var bytes = new byte[2 * 1024 * 1024];
    Random.Shared.NextBytes(bytes);
    using var source = new MemoryStream(bytes);
    using var destination = new MemoryStream();
    Require(await ProcessOutput.Forward(source, destination) is null, "Normal forwarding failed");
    Require(destination.ToArray().SequenceEqual(bytes), "Normal output changed");
    source.Position = 0;
    using var failing = new FailingOutput();
    Require(await ProcessOutput.Forward(source, failing) == failing.Failure, "Lost output failure");
    Require(source.Position == source.Length, "Failed consumer stopped source draining");
    Require(failing.Attempts == 1, "Failed destination was used again");
    source.Position = 0;
    destination.Dispose();
    Require(
        await ProcessOutput.Forward(source, destination) is not null,
        "Closed destination ignored"
    );
    Require(source.Position == source.Length, "Closed destination stopped source draining");
    Console.WriteLine("Passed normal, failing and disposed output forwarding contracts");
    return 0;
}

var work = Environment.GetEnvironmentVariable("WPILIB_OUTPUT_PROBE")
    ?? throw new IOException("Missing test workspace");
if (args.Contains("grandchild"))
{
    File.WriteAllText(Path.Combine(work, "grandchild-started"), "started");
    while (!File.Exists(Path.Combine(work, "release-grandchild")))
    {
        await Task.Delay(25);
    }
    File.WriteAllText(Path.Combine(work, "grandchild-completed"), "completed");
    return 0;
}
File.WriteAllText(Path.Combine(work, "child-started"), "started");
if (args.Contains("detached-child"))
{
    // Keep the independent executable outside the launcher's extraction so its
    // lifetime cannot delay cleanup of the temporary private application.
    var executable = Path.Combine(work, OperatingSystem.IsWindows() ? "tool.exe" : "tool");
    File.Copy(Environment.ProcessPath!, executable);
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, StartDetached = true };
    start.ArgumentList.Add("grandchild");
    ProcessHandles.OnlyStandard(start);
    using var process = Process.Start(start)!;
    File.WriteAllText(Path.Combine(work, "child-completed"), "completed");
    Console.WriteLine("Detached tool started");
    return 0;
}
var block = new byte[32 * 1024];
Array.Fill(block, (byte)'x');
using var stdout = Console.OpenStandardOutput();
using var stderr = Console.OpenStandardError();
for (var i = 0; i < 128; i++)
{
    stdout.Write(block);
    stderr.Write(block);
}
File.WriteAllText(Path.Combine(work, "child-completed"), "completed");
return args.Contains("child-error") ? 17 : 0;

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new IOException(message);
    }
}

sealed class FailingOutput : Stream
{
    public IOException Failure { get; } = new("Simulated full output device");
    public int Attempts { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        Attempts++;
        throw Failure;
    }
}
