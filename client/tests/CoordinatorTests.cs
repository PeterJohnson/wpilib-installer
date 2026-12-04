using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class CoordinatorTests
{
    const string Scope = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new IOException(message);
        }
    }

    static async Task Reject(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (Exception error)
            when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        throw new IOException("Invalid/disconnected coordinator operation was accepted");
    }

    static JsonObject Envelope() =>
        new()
        {
            ["protocol"] = 1,
            ["bootstrap"] = Scope,
            ["request"] = CoordinatorRequest.Encode(
                new Request
                {
                    Command = "install",
                    Root = Path.Combine(Path.GetTempPath(), "coordinator-fixture-root"),
                    AcceptLicenses = true,
                    ExpectedPlan = "reviewed-plan",
                    Packages = ["org.example.tool"],
                    CloseApplications = [new string('a', 64)],
                }
            ),
            // Missing network configuration must not break this offline delegate.
            ["network"] = new NetworkSnapshot
            {
                SettingsPath = Path.Combine(
                    Path.GetTempPath(),
                    "missing-coordinator-settings-" + Guid.NewGuid().ToString("N")
                ),
                PasswordRequired = true,
            }.Encode(),
        };

    sealed class Pair : IDisposable
    {
        public readonly string Name = CoordinatorEndpoint.Create();
        public readonly NamedPipeServerStream Front;
        public readonly NamedPipeClientStream Worker;

        public Pair()
        {
            Front = new NamedPipeServerStream(
                Name,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
            Worker = new NamedPipeClientStream(
                ".",
                Name,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
            );
        }

        public async Task Connect() =>
            await Task.WhenAll(Front.WaitForConnectionAsync(), Worker.ConnectAsync());

        public void Dispose()
        {
            Front.Dispose();
            Worker.Dispose();
        }
    }

    static async Task Frames()
    {
        var endpoint = CoordinatorEndpoint.Create();
        Require(
            CoordinatorEndpoint.IsValid(endpoint)
                && endpoint.Length < 104
                && !CoordinatorEndpoint.IsValid(endpoint + "/../other")
                && !CoordinatorEndpoint.IsValid("unrelated-pipe"),
            "Coordinator endpoint is not a bounded private address"
        );
        using var bytes = new MemoryStream();
        var value = new JsonObject { ["text"] = "Unicode: café λ 🤖", ["number"] = 42 };
        await CoordinatorWire.Write(bytes, value, 1024);
        bytes.Position = 0;
        Require(
            JsonNode.DeepEquals(value, await CoordinatorWire.Read(bytes, 1024)),
            "Private frame changed JSON"
        );
        foreach (var size in new[] { -1, 0, 1025 })
        {
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, size);
            using var invalid = new MemoryStream(header);
            await Reject(async () => await CoordinatorWire.Read(invalid, 1024));
        }
        using var partial = new MemoryStream(bytes.ToArray()[..^1]);
        await Reject(async () => await CoordinatorWire.Read(partial, 1024));
        using var oversized = new MemoryStream();
        await Reject(() =>
            CoordinatorWire.Write(
                oversized,
                new JsonObject { ["secret"] = new string('x', 4096) },
                128
            )
        );
        Require(oversized.Length == 0, "Rejected request wrote a partial frame");
        foreach (
            var error in new Exception[]
            {
                new RootUpdatePendingException(),
                new FileNotFoundException("missing"),
                new UnauthorizedAccessException("denied"),
                new InvalidDataException("bad archive"),
                new TaskCanceledException("timed out"),
                new TimeoutException("timed out"),
                new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS failed"),
                new HttpRequestException("denied", null, HttpStatusCode.Forbidden),
            }
        )
        {
            var restored = CoordinatorFailure.Decode(CoordinatorFailure.Encode(error));
            Require(
                restored.Message == error.Message
                    && OperationFailure.Summary(restored, false)
                        == OperationFailure.Summary(error, false),
                "Coordinator changed error guidance or CLI diagnostics"
            );
        }
        var request = CoordinatorRequest.Decode(Envelope()["request"]!.AsObject());
        Require(
            request.AcceptLicenses
                && request.ExpectedPlan == "reviewed-plan"
                && request.Packages.SequenceEqual(["org.example.tool"])
                && request.CloseApplications.SequenceEqual([new string('a', 64)]),
            "Coordinator handoff lost reviewed consent or selection"
        );
        request.Operation = "remove";
        await Reject(() => Task.FromResult(CoordinatorRequest.Encode(request)));
        request.Operation = null;
        var altered = CoordinatorRequest.Encode(request);
        altered["proxy_password"] = "must-not-be-a-request-field";
        await Reject(() => Task.FromResult(CoordinatorRequest.Decode(altered)));
    }

    static async Task Authentication()
    {
        using var pair = new Pair();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var authenticating = Coordinator.Authenticate(pair.Front, Scope, timeout.Token);
        using (
            var impostor = new NamedPipeClientStream(
                ".",
                pair.Name,
                PipeDirection.InOut,
                PipeOptions.Asynchronous
            )
        )
        {
            await impostor.ConnectAsync(timeout.Token);
            await CoordinatorWire.Write(
                impostor,
                new JsonObject { ["proof"] = new string('b', 64) },
                1024,
                timeout.Token
            );
            var empty = new byte[1];
            Require(
                await impostor.ReadAsync(empty, timeout.Token) == 0,
                "Unproven peer received operation data"
            );
        }
        await pair.Worker.ConnectAsync(timeout.Token);
        await CoordinatorWire.Write(
            pair.Worker,
            new JsonObject { ["proof"] = Scope },
            1024,
            timeout.Token
        );
        await authenticating;
    }

    static async Task Sessions()
    {
        foreach (
            var mode in new[]
            {
                "normal",
                "cancel",
                "disconnect-before",
                "disconnect-after",
                "callback-failure",
                "slow-reader",
            }
        )
        {
            using var pair = new Pair();
            await pair.Connect();
            using var frontControl = new OperationControl();
            var prepared = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var applied = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var completed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var release = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            using var readerRelease = new ManualResetEventSlim(false);
            var mutated = false;
            var omitted = false;
            var server = new CoordinatorServer(pair.Worker, pair.Worker).Run(
                Scope,
                async (request, log, control) =>
                {
                    Require(
                        request.ExpectedPlan == "reviewed-plan",
                        "Server received another plan"
                    );
                    control.Stage(OperationStage.PreparingPackages, 100);
                    control.Advance(42);
                    prepared.SetResult();
                    if (mode is "cancel" or "disconnect-before")
                    {
                        await Task.Delay(Timeout.Infinite, control.Token);
                    }
                    control.BeginApply();
                    applied.SetResult();
                    log("after-apply");
                    if (mode is "disconnect-after" or "callback-failure")
                    {
                        await release.Task;
                    }
                    if (mode == "slow-reader")
                    {
                        for (var i = 0; i < 5000; i++)
                        {
                            log("Bounded progress " + i);
                        }
                    }
                    Require(
                        !control.Token.IsCancellationRequested,
                        "Front-end loss cancelled an approved operation"
                    );
                    mutated = true;
                    completed.SetResult();
                    return new JsonObject { ["status"] = "ok" };
                }
            );
            var front = Task.Run(async () =>
            {
                try
                {
                    return await Coordinator.RunConnected(
                        pair.Front,
                        pair.Front,
                        Envelope(),
                        text =>
                        {
                            if (text == "after-apply" && mode == "callback-failure")
                            {
                                throw new IOException("Display callback failed");
                            }
                            if (text == "after-apply" && mode == "slow-reader")
                            {
                                Require(
                                    readerRelease.Wait(TimeSpan.FromSeconds(10)),
                                    "Fixture reader was not released"
                                );
                            }
                            if (
                                text.Contains("progress messages omitted", StringComparison.Ordinal)
                            )
                            {
                                omitted = true;
                            }
                        },
                        frontControl
                    );
                }
                finally
                {
                    pair.Front.Dispose();
                }
            });
            try
            {
                await prepared.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (mode == "cancel")
                {
                    Require(frontControl.Cancel(), "Preparation could not be cancelled");
                }
                if (mode == "disconnect-before")
                {
                    pair.Front.Dispose();
                }
                if (mode is "disconnect-after" or "callback-failure")
                {
                    await applied.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (mode == "disconnect-after")
                    {
                        pair.Front.Dispose();
                    }
                    await Reject(async () => await front);
                    release.SetResult();
                }
                if (mode == "slow-reader")
                {
                    await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    readerRelease.Set();
                }
                if (mode is "normal" or "slow-reader")
                {
                    Require(
                        Files.Text((await front.WaitAsync(TimeSpan.FromSeconds(10)))["status"])
                            == "ok",
                        "Missing result"
                    );
                    Require(
                        frontControl.Progress.TotalBytes == 100
                            && frontControl.Progress.Bytes == 42,
                        "Coordinator dropped determinate package progress"
                    );
                }
                else
                {
                    await Reject(async () => await front.WaitAsync(TimeSpan.FromSeconds(10)));
                }
                var exitCode = await server.WaitAsync(TimeSpan.FromSeconds(10));
                Require(
                    mutated == (mode is not ("cancel" or "disconnect-before")),
                    "Incorrect mutation boundary"
                );
                Require(exitCode == (mutated ? 0 : 1), "Incorrect coordinator outcome");
                if (mode == "slow-reader")
                {
                    Require(omitted, "Saturated progress queue did not report truncation");
                }
            }
            finally
            {
                readerRelease.Set();
                release.TrySetResult();
                pair.Dispose();
            }
        }

        // Losing the connection while waiting for consent must not return from
        // BeginApply. Neither a progress message nor a prepared plan is consent.
        using (var pair = new Pair())
        {
            await pair.Connect();
            var mutated = false;
            var server = new CoordinatorServer(pair.Worker, pair.Worker).Run(
                Scope,
                (request, log, control) =>
                {
                    control.BeginApply();
                    mutated = true;
                    return Task.FromResult(new JsonObject());
                }
            );
            await CoordinatorWire.Write(pair.Front, Envelope(), CoordinatorWire.RequestLimit);
            while (
                Files.Text(
                    (await CoordinatorWire.Read(pair.Front, CoordinatorWire.ResponseLimit))["kind"]
                ) != "apply"
            ) { }
            pair.Front.Dispose();
            Require(
                await server.WaitAsync(TimeSpan.FromSeconds(10)) == 1 && !mutated,
                "Missing consent started mutation"
            );
        }
    }

    static void NetworkHandoff()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "wpilib-network-handoff-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            NetworkTransport.Initialize(
                Path.Combine(directory, "missing.json"),
                "fixture-user",
                "WPILIB_TEST_MISSING_" + Guid.NewGuid().ToString("N")
            );
            var lazy = NetworkTransport.ExportForCoordinator();
            NetworkTransport.ImportForCoordinator(NetworkSnapshot.Decode(lazy.Encode()));
            Require(
                NetworkTransport.ExportForCoordinator().SettingsPath == lazy.SettingsPath,
                "Lazy handoff changed settings identity"
            );
            Require(
                !Directory.EnumerateFiles(directory).Any(),
                "Network handoff persisted settings or credentials"
            );
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=Coordinator fixture CA",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1
            );
            request.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(true, false, 0, true)
            );
            using var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(1)
            );
            var ca = Path.Combine(directory, "ca.pem");
            File.WriteAllText(ca, certificate.ExportCertificatePem());
            NetworkTransport.Initialize(Path.Combine(directory, "unused.json"));
            NetworkTransport.Configure(
                new NetworkOptions
                {
                    ProxyMode = "manual",
                    ProxyUrl = "http://127.0.0.1:9",
                    ExtraCaFile = ca,
                },
                new NetworkCredential("session-user", "session-secret"),
                false
            );
            var snapshot = NetworkSnapshot.Decode(NetworkTransport.ExportForCoordinator().Encode());
            Require(
                !snapshot.ToString()!.Contains("session-secret", StringComparison.Ordinal),
                "Snapshot diagnostics exposed credentials"
            );
            File.Delete(ca);
            NetworkTransport.ImportForCoordinator(snapshot);
            _ = NetworkTransport.Metadata; // Recreate from captured public roots, not the deleted CA file.
            Require(
                NetworkTransport.EditableCredentials?.Password == "session-secret",
                "Session credentials changed during handoff"
            );
            Require(
                NetworkTransport.EditableOptions.ProxyUrl == "http://127.0.0.1:9",
                "Session proxy settings changed"
            );
            Require(
                !Directory.EnumerateFiles(directory).Any(),
                "Handoff wrote private configuration"
            );
        }
        finally
        {
            NetworkTransport.Initialize();
            Directory.Delete(directory, true);
        }
    }

    public static async Task Run()
    {
        await Frames();
        await Authentication();
        await Sessions();
        NetworkHandoff();
        Console.WriteLine(
            "Passed coordinator framing, peer proof, cancellation, disconnection, bounded progress and lazy network handoff checks"
        );
    }
}
