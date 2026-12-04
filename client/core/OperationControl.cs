namespace Wpilib.Installer;

/// <summary>
/// Coordinates a cancellation request with the irreversible package-apply boundary.
/// Verification and transfers may stop; a running Qt transaction must finish and
/// have its inventory/state reconciled before the application can close.
/// </summary>
public sealed class OperationControl : IDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource cancellation = new();
    readonly Action? applying;
    bool startedApplying;
    bool requested;
    OperationProgress progress = new(OperationStage.CheckingInstallation);

    // The GUI polls immutable snapshots. Worker threads never call UI callbacks
    // for individual chunks, so parallel transfers cannot flood the dispatcher.
    public OperationProgress Progress
    {
        get
        {
            lock (gate)
            {
                return progress;
            }
        }
    }

    public void Stage(OperationStage stage, long? totalBytes = null)
    {
        if (totalBytes < 0 || (totalBytes is not null && !HasByteTotal(stage)))
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes));
        }
        lock (gate)
        {
            progress = new(stage, TotalBytes: totalBytes);
        }
    }

    public void Advance(int bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes));
        }
        lock (gate)
        {
            var count = checked(progress.Bytes + bytes);
            if (progress.TotalBytes is long total && count > total)
            {
                throw new IOException("Progress exceeds the expected file length");
            }
            progress = progress with { Bytes = count };
        }
    }

    internal void PackageBytes(long bytes)
    {
        lock (gate)
        {
            if (
                progress.Stage != OperationStage.PreparingPackages
                || bytes < 0
                || progress.TotalBytes is not long total
                || bytes > total
            )
                throw new IOException("Invalid package transfer progress");
            progress = progress with { Bytes = bytes };
        }
    }

    static bool HasByteTotal(OperationStage stage) =>
        stage is OperationStage.CopyingBundle or OperationStage.PreparingPackages;

    internal void ReceiveProgress(OperationProgress snapshot)
    {
        if (
            !Enum.IsDefined(snapshot.Stage)
            || snapshot.Bytes < 0
            || snapshot.TotalBytes < 0
            || snapshot.TotalBytes is long total && snapshot.Bytes > total
            || snapshot.TotalBytes is not null && !HasByteTotal(snapshot.Stage)
        )
        {
            throw new IOException("Invalid private coordinator progress");
        }
        lock (gate)
        {
            progress = snapshot;
        }
    }

    public OperationControl(Action? applying = null) => this.applying = applying;

    public CancellationToken Token => cancellation.Token;

    public bool HasStartedApplying
    {
        get
        {
            lock (gate)
            {
                return startedApplying;
            }
        }
    }

    public bool CancellationRequested
    {
        get
        {
            lock (gate)
            {
                return requested;
            }
        }
    }

    public bool Cancel()
    {
        lock (gate)
        {
            if (startedApplying)
            {
                return false;
            }
            requested = true;
        }
        cancellation.Cancel();
        return true;
    }

    public void BeginApply()
    {
        lock (gate)
        {
            if (requested)
            {
                throw new OperationCanceledException(Token);
            }
            if (startedApplying)
            {
                return;
            }
            startedApplying = true;
        }
        applying?.Invoke();
    }

    public void Dispose() => cancellation.Dispose();
}
