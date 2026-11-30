using System.Diagnostics;

namespace Wpilib.Installer;

// The same open file must remain owned by both processes. Reopening the path in
// the worker would leave a gap between manager death and worker acquisition.
internal sealed class InstallationLease : IDisposable
{
    readonly FileStream gate;

    public InstallationLease(string root)
    {
        gate = new FileStream(
            Path.Combine(
                Path.GetDirectoryName(root)!,
                "." + Path.GetFileName(root) + ".manager-lock"
            ),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        );
    }

    public Process StartWorker(ProcessStartInfo start)
    {
        if (
            start.UseShellExecute
            || start.RedirectStandardInput
            || start.StandardInputHandle is not null
        )
        {
            throw new ArgumentException(
                "The private worker must accept an inherited input handle",
                nameof(start)
            );
        }

        // Qt runs noninteractively and keeps stdin open. .NET duplicates this
        // handle for the child without changing the manager's standard handles.
        // An abrupt manager exit therefore leaves the lease held by Qt. Keep
        // our FileStream alive until Qt exits: disposing it explicitly unlocks
        // the shared open file description on Unix, even if Qt still has it.
        start.StandardInputHandle = gate.SafeFileHandle;
        try
        {
            return Process.Start(start)
                ?? throw new IOException("Could not start the private worker");
        }
        finally
        {
            start.StandardInputHandle = null;
        }
    }

    public void Dispose() => gate.Dispose();
}
