using System.Collections.Concurrent;

namespace Wpilib.Installer;

// A batch bounds network/disk pressure and serializes objects sharing a digest.
// Locks are operation-scoped rather than an ever-growing process-wide cache.
internal sealed class TransferBatch : IDisposable
{
    readonly ConcurrentDictionary<string, SemaphoreSlim> objects = new(StringComparer.Ordinal);

    public static Action<string> Synchronized(Action<string> log)
    {
        var gate = new object();
        return message =>
        {
            lock (gate)
            {
                log(message);
            }
        };
    }

    public async Task Object(
        string key,
        Func<Task> action,
        CancellationToken cancellationToken = default
    )
    {
        var gate = objects.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await action();
        }
        finally
        {
            gate.Release();
        }
    }

    public static Task ForEach<T>(
        IEnumerable<T> values,
        Func<T, Task> action,
        CancellationToken cancellationToken = default
    ) =>
        Parallel.ForEachAsync(
            values,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (value, _) => await action(value)
        );

    public void Dispose()
    {
        foreach (var gate in objects.Values)
        {
            gate.Dispose();
        }
    }
}
