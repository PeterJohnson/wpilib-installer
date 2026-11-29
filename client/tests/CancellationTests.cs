using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class CancellationTests
{
    sealed class PausedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Waiting { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Position == 0)
            {
                return await base.ReadAsync(buffer[..3], cancellationToken);
            }
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    static void Require(bool value, string message)
    {
        if (!value)
        {
            throw new Exception(message);
        }
    }

    public static async Task Run()
    {
        for (int i = 0; i < 64; i++)
        {
            using var control = new OperationControl();
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var cancel = Task.Run(async () =>
            {
                await start.Task;
                return control.Cancel();
            });
            var apply = Task.Run(async () =>
            {
                await start.Task;
                try
                {
                    control.BeginApply();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            });
            start.SetResult();
            Require(
                await cancel != await apply,
                "Cancellation and package apply must be mutually exclusive"
            );
        }
        using (var control = new OperationControl())
        {
            control.BeginApply();
            Require(
                !control.Cancel() && !control.Token.IsCancellationRequested,
                "Apply must finish without interruption"
            );
        }

        using var workspace = new Workspace();
        var path = Path.Combine(workspace.Path, "object");
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7];
        var record = new JsonObject
        {
            ["size"] = (long)bytes.Length,
            ["sha256"] = Storage.Hash(bytes),
        };
        using (var control = new OperationControl())
        {
            using var stream = new PausedStream(bytes);
            using var client = new HttpClient(
                new Handler(_ =>
                {
                    var content = new StreamContent(stream);
                    content.Headers.ContentLength = bytes.Length;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                })
            );
            var transfer = VerifiedDownloads.Fetch(
                client,
                new Uri("https://example.invalid/archive"),
                record,
                path,
                control.Token
            );
            if (await Task.WhenAny(stream.Waiting.Task, transfer) == transfer)
                await transfer; // Surface an early transfer failure rather than a misleading timeout.
            await stream.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(control.Cancel(), "Download should be cancellable");
            try
            {
                await transfer;
                throw new Exception("Transfer ignored cancellation");
            }
            catch (OperationCanceledException) { }
            Require(!File.Exists(path), "Canceled bytes entered verified cache");
            Require(
                File.ReadAllBytes(path + ".partial").SequenceEqual(bytes[..3]),
                "Canceled download did not retain its bounded prefix"
            );
        }
        using (
            var client = new HttpClient(
                new Handler(request =>
                {
                    Require(
                        request.Headers.Range?.Ranges.Single().From == 3,
                        "Retry did not resume canceled download"
                    );
                    var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(bytes[3..]),
                    };
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                        3,
                        bytes.Length - 1,
                        bytes.Length
                    );
                    return response;
                })
            )
        )
        {
            await VerifiedDownloads.Fetch(
                client,
                new Uri("https://example.invalid/archive"),
                record,
                path
            );
            Require(
                File.ReadAllBytes(path).SequenceEqual(bytes),
                "Resumed download did not authenticate the complete object"
            );
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        using var input = new MemoryStream(bytes);
        try
        {
            Files.CopyVerified(input, path, record, canceled.Token);
            throw new Exception("Copy ignored cancellation");
        }
        catch (OperationCanceledException) { }
        Require(
            File.ReadAllBytes(path).SequenceEqual(bytes),
            "Cancellation replaced a verified destination"
        );
        Require(
            !Directory.EnumerateFiles(workspace.Path, "*.tmp").Any(),
            "Canceled copy left temporary data"
        );
        Console.WriteLine("Cancellation/apply boundary and resumable transfer contracts passed");
    }
}
