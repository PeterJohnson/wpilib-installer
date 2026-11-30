using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

public static class Coordinator
{
    // Managed development supplies its current apphost/dotnet command. Delivered
    // applications always start another copy of the public, self-contained app,
    // giving the coordinator an extraction whose lifetime is independent of the GUI.
    public static Func<ProcessStartInfo> LaunchApplication { get; set; } =
        () => new ProcessStartInfo(Installation.PublicApplication);

    static string BootstrapHash() => Storage.Hash(Archive.Canonical(Installation.Source()));

    public static Task<JsonObject> Execute(
        Request request,
        Action<string> log,
        OperationControl? control = null
    ) =>
        CoordinatorRequest.NeedsCoordinator(request)
            ? Run(request, log, control)
            : Installation.Execute(request, log, control);

    static async Task<JsonObject> Run(
        Request request,
        Action<string> log,
        OperationControl? control
    )
    {
        using var ownedControl = control is null ? new OperationControl() : null;
        control ??= ownedControl!;
        control.Token.ThrowIfCancellationRequested();
        var envelope = new JsonObject
        {
            ["protocol"] = 1,
            ["bootstrap"] = BootstrapHash(),
            ["request"] = CoordinatorRequest.Encode(request),
            ["network"] = NetworkTransport.ExportForCoordinator().Encode(),
        };
        var name = "wpilib-operation-" + Guid.NewGuid().ToString("N");
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var pipe = new NamedPipeServerStream(
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        var start = LaunchApplication();
        start.ArgumentList.Add("--private-coordinator");
        start.UseShellExecute = false;
        start.StartDetached = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardError = true;
        start.CreateNoWindow = true;
        NetworkTransport.RemoveCredentialEnvironment(start);
        using var process = Process.Start(start)
            ?? throw new IOException("Could not start the installation coordinator");
        var diagnostics = ReadDiagnostics(process.StandardError);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(control.Token);
            startup.CancelAfter(TimeSpan.FromSeconds(60));
            // The launcher passes inherited input to its child without reading it.
            // Only a pipe name and one-time token travel here; operation credentials
            // are sent after the peer proves possession over the asynchronous pipe.
            await CoordinatorWire.Write(
                process.StandardInput.BaseStream,
                new JsonObject { ["pipe"] = name, ["secret"] = secret },
                CoordinatorWire.ControlLimit,
                startup.Token
            );
            process.StandardInput.Close();
            var connected = Authenticate(pipe, secret, startup.Token);
            var exited = process.WaitForExitAsync();
            if (
                await Task.WhenAny(connected, exited) == exited
                && !connected.IsCompletedSuccessfully
            )
            {
                startup.Cancel();
                try
                {
                    await connected;
                }
                catch (OperationCanceledException) { }
                throw new IOException("The installation coordinator could not start");
            }
            try
            {
                await connected;
            }
            catch (OperationCanceledException) when (!control.CancellationRequested)
            {
                throw new TimeoutException("The installation coordinator did not connect in time");
            }
            return await RunConnected(pipe, pipe, envelope, log, control);
        }
        catch (EndOfStreamException error)
        {
            throw new IOException(
                control.HasStartedApplying
                    ? "The installation coordinator connection ended. Inspect the installation before repeating changes."
                    : "The installation coordinator ended before completing preparation.",
                error
            );
        }
        finally
        {
            // Disconnection cancels preparation. Once acknowledged, the coordinator
            // keeps its lease and finishes mutation/state persistence before exit.
            pipe.Dispose();
            process.StandardInput.Close();
            await process.WaitForExitAsync();
            var detail = await diagnostics;
            if (process.ExitCode != 0 && detail.Length != 0)
            {
                log(detail);
            }
        }
    }

    internal static async Task Authenticate(
        NamedPipeServerStream pipe,
        string secret,
        CancellationToken token
    )
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await pipe.WaitForConnectionAsync(token);
            using var proofTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            proofTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var proof = await CoordinatorWire.Read(
                    pipe,
                    CoordinatorWire.ControlLimit,
                    proofTimeout.Token
                );
                if (
                    proof.Count == 1
                    && proof["proof"] is JsonValue value
                    && value.TryGetValue<string>(out var supplied)
                    && supplied.Length == secret.Length
                    && CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(supplied),
                        Encoding.UTF8.GetBytes(secret)
                    )
                )
                {
                    return;
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
            token.ThrowIfCancellationRequested();
            pipe.Disconnect();
        }
        throw new IOException("The private coordinator could not authenticate");
    }

    static async Task<string> ReadDiagnostics(StreamReader reader)
    {
        var text = new StringBuilder();
        var truncated = false;
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer)) != 0)
        {
            text.Append(buffer, 0, count);
            if (text.Length > 32768)
            {
                text.Remove(0, text.Length - 32768);
                truncated = true;
            }
        }
        return (truncated ? "Earlier coordinator diagnostics were truncated.\n" : "") + text;
    }

    internal static async Task<JsonObject> RunConnected(
        Stream input,
        Stream output,
        JsonObject envelope,
        Action<string> log,
        OperationControl control
    )
    {
        using var finished = new CancellationTokenSource();
        using var sendGate = new SemaphoreSlim(1);
        async Task Send(string kind)
        {
            await sendGate.WaitAsync(finished.Token);
            try
            {
                await CoordinatorWire.Write(
                    output,
                    new JsonObject { ["kind"] = kind },
                    CoordinatorWire.ControlLimit,
                    finished.Token
                );
            }
            finally
            {
                sendGate.Release();
            }
        }
        await CoordinatorWire.Write(output, envelope, CoordinatorWire.RequestLimit, finished.Token);
        async Task SendCancellation()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                control.Token,
                finished.Token
            );
            try
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
            }
            catch (OperationCanceledException) { }
            if (control.CancellationRequested && !finished.IsCancellationRequested)
            {
                try
                {
                    await Send("cancel");
                }
                catch (Exception error)
                    when (error
                            is IOException
                                or OperationCanceledException
                                or ObjectDisposedException
                    ) { }
            }
        }
        var cancellation = SendCancellation();
        try
        {
            while (true)
            {
                var value = await CoordinatorWire.Read(
                    input,
                    CoordinatorWire.ResponseLimit,
                    finished.Token
                );
                void Progress()
                {
                    var progress = value["progress"]!.AsObject();
                    control.ReceiveProgress(
                        new OperationProgress(
                            (OperationStage)progress["stage"]!.GetValue<int>(),
                            progress["bytes"]!.GetValue<long>(),
                            progress["total"]?.GetValue<long>()
                        )
                    );
                }
                switch (Files.Text(value["kind"]))
                {
                    case "log":
                        Progress();
                        log(Files.Text(value["text"]));
                        break;
                    case "progress":
                        Progress();
                        break;
                    case "apply":
                        try
                        {
                            control.BeginApply();
                            await Send("apply");
                        }
                        catch (OperationCanceledException) when (control.CancellationRequested)
                        {
                            await Send("cancel");
                        }
                        break;
                    case "result":
                        return value["result"]!.AsObject();
                    case "error":
                        log(Files.Text(value["details"]));
                        throw CoordinatorFailure.Decode(value);
                    default:
                        throw new IOException("Unsupported private coordinator event");
                }
            }
        }
        finally
        {
            finished.Cancel();
            await cancellation;
        }
    }

    public static Task<int> RunWorker() =>
        RunWorker((request, log, control) => Installation.Execute(request, log, control));

    internal static async Task<int> RunWorker(
        Func<Request, Action<string>, OperationControl, Task<JsonObject>> execute
    )
    {
        // Startup reads only a small inherited seed, once. All cancellable reads
        // and writes during an operation use the asynchronous authenticated pipe.
        using var inheritedInput = Console.OpenStandardInput();
        var seed = await CoordinatorWire.Read(inheritedInput, CoordinatorWire.ControlLimit);
        var name = Files.Text(seed["pipe"]);
        var secret = Files.Text(seed["secret"]);
        Archive.Require(
            seed.Count == 2
                && name.StartsWith("wpilib-operation-", StringComparison.Ordinal)
                && Guid.TryParseExact(name["wpilib-operation-".Length..], "N", out _)
                && secret.Length == 64
                && secret.All(char.IsAsciiHexDigit),
            "Invalid private coordinator startup seed"
        );
        using var pipe = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await pipe.ConnectAsync(timeout.Token);
        await CoordinatorWire.Write(
            pipe,
            new JsonObject { ["proof"] = secret },
            CoordinatorWire.ControlLimit,
            timeout.Token
        );
        try
        {
            return await new CoordinatorServer(pipe, pipe).Run(BootstrapHash(), execute);
        }
        catch (Exception error)
        {
            try
            {
                using var responseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await CoordinatorWire.Write(
                    pipe,
                    CoordinatorFailure.Encode(error),
                    CoordinatorWire.ResponseLimit,
                    responseTimeout.Token
                );
            }
            catch (Exception failure)
                when (failure
                        is IOException
                            or OperationCanceledException
                            or ObjectDisposedException
                ) { }
            return 1;
        }
    }
}
