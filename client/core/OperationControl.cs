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
