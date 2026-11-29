using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

internal sealed class OperationTiming(Action<string> log, string phase) : IDisposable
{
    readonly Stopwatch clock = Stopwatch.StartNew();
    bool disposed;

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        log(
            "TIMING "
                + new JsonObject
                {
                    ["phase"] = phase,
                    ["elapsed_ms"] = clock.ElapsedMilliseconds,
                }.ToJsonString()
        );
    }
}
