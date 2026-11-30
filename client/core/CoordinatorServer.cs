using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Wpilib.Installer;

internal sealed class CoordinatorServer(Stream input, Stream output)
{
    readonly object gate = new();
    readonly CancellationTokenSource disconnected = new();
    readonly CancellationTokenSource finished = new();
    readonly TaskCompletionSource<bool> applyPermission = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    readonly Channel<JsonObject> outgoing = Channel.CreateBounded<JsonObject>(
        new BoundedChannelOptions(64)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        }
    );
    OperationControl? control;
    bool applyRequested;
    bool connectionLost;
    int droppedLogs;

    public static JsonObject Progress(OperationProgress progress) =>
        new()
        {
            ["stage"] = (int)progress.Stage,
            ["bytes"] = progress.Bytes,
            ["total"] = progress.TotalBytes,
        };

    void Disconnect()
    {
        lock (gate)
        {
            if (connectionLost)
            {
                return;
            }
            connectionLost = true;
            // Once the apply acknowledgment was received, losing the front end
            // cannot revoke it. Before that point, the callback must never return.
            applyPermission.TrySetCanceled();
        }
        control?.Cancel();
        disconnected.Cancel();
        input.Dispose();
        output.Dispose();
    }

    void Log(string text)
    {
        if (disconnected.IsCancellationRequested)
        {
            return;
        }
        if (text.Length > 8192)
        {
            text = text[..8192] + " [message truncated]";
        }
        if (
            !outgoing.Writer.TryWrite(
                new JsonObject
                {
                    ["kind"] = "log",
                    ["text"] = text,
                    ["progress"] = Progress(control!.Progress),
                }
            )
        )
        {
            Interlocked.Increment(ref droppedLogs);
        }
    }

    async Task Send(JsonObject value)
    {
        await outgoing.Writer.WriteAsync(value, disconnected.Token);
    }

    void BeginApply()
    {
        lock (gate)
        {
            if (connectionLost || applyPermission.Task.IsCanceled)
            {
                throw new OperationCanceledException();
            }
            applyRequested = true;
        }
        Send(new JsonObject { ["kind"] = "apply" }).GetAwaiter().GetResult();
        applyPermission.Task.GetAwaiter().GetResult();
    }

    async Task ReadCommands()
    {
        try
        {
            while (!finished.IsCancellationRequested)
            {
                var command = await CoordinatorWire.Read(
                    input,
                    CoordinatorWire.ControlLimit,
                    finished.Token
                );
                Archive.Require(command.Count == 1, "Invalid private coordinator control message");
                switch (Files.Text(command["kind"]))
                {
                    case "apply":
                        lock (gate)
                        {
                            Archive.Require(
                                applyRequested && !applyPermission.Task.IsCompleted,
                                "Unexpected private coordinator apply acknowledgment"
                            );
                            applyPermission.SetResult(true);
                        }
                        break;
                    case "cancel":
                        applyPermission.TrySetCanceled();
                        control!.Cancel();
                        break;
                    default:
                        throw new IOException("Unsupported private coordinator control message");
                }
            }
        }
        catch (Exception)
        {
            if (!finished.IsCancellationRequested)
            {
                Disconnect();
            }
        }
    }

    async Task WriteMessages()
    {
        try
        {
            await foreach (var value in outgoing.Reader.ReadAllAsync(disconnected.Token))
            {
                // An open but unresponsive reader must not keep the coordinator
                // blocked indefinitely after consent. Failure disconnects IPC;
                // it does not interrupt an authorized Qt/state transaction.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                    disconnected.Token
                );
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var dropped = Interlocked.Exchange(ref droppedLogs, 0);
                if (dropped > 0)
                {
                    await CoordinatorWire.Write(
                        output,
                        new JsonObject
                        {
                            ["kind"] = "log",
                            ["text"] =
                                $"{dropped} progress messages omitted because the display could not keep up.",
                            ["progress"] = Progress(control!.Progress),
                        },
                        CoordinatorWire.ResponseLimit,
                        timeout.Token
                    );
                }
                await CoordinatorWire.Write(
                    output,
                    value,
                    CoordinatorWire.ResponseLimit,
                    timeout.Token
                );
            }
        }
        catch (Exception error)
            when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Disconnect();
        }
    }

    async Task PollProgress()
    {
        OperationProgress? previous = null;
        try
        {
            while (!finished.IsCancellationRequested && !disconnected.IsCancellationRequested)
            {
                var progress = control!.Progress;
                if (
                    previous != progress
                    && outgoing.Writer.TryWrite(
                        new JsonObject { ["kind"] = "progress", ["progress"] = Progress(progress) }
                    )
                )
                {
                    previous = progress;
                }
                await Task.Delay(150, finished.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task<int> Run(
        string bootstrapHash,
        Func<Request, Action<string>, OperationControl, Task<JsonObject>> execute
    )
    {
        using var requestTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var envelope = await CoordinatorWire.Read(
            input,
            CoordinatorWire.RequestLimit,
            requestTimeout.Token
        );
        Archive.Require(
            envelope.Count == 4
                && envelope["protocol"]?.GetValue<int>() == 1
                && Files.Text(envelope["bootstrap"]) == bootstrapHash,
            "Coordinator application differs from the operation's trust bootstrap"
        );
        var request = CoordinatorRequest.Decode(envelope["request"]!.AsObject());
        NetworkTransport.ImportForCoordinator(
            NetworkSnapshot.Decode(envelope["network"]!.AsObject())
        );
        using var operationControl = new OperationControl(BeginApply);
        control = operationControl;
        var reader = ReadCommands();
        var writer = WriteMessages();
        var progress = PollProgress();
        var exitCode = 0;
        JsonObject result;
        try
        {
            result = new JsonObject
            {
                ["kind"] = "result",
                ["result"] = await Task.Run(() => execute(request, Log, operationControl)),
            };
        }
        catch (Exception error)
        {
            exitCode = 1;
            result = CoordinatorFailure.Encode(error);
        }
        try
        {
            if (!disconnected.IsCancellationRequested)
            {
                await Send(result);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            finished.Cancel();
            await progress;
            outgoing.Writer.TryComplete();
            await writer;
            input.Dispose();
            output.Dispose();
            await reader;
            disconnected.Dispose();
            finished.Dispose();
        }
        return exitCode;
    }
}
