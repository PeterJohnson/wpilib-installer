using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class DownloadTests
{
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

    static HttpResponseMessage Response(
        byte[] content,
        HttpStatusCode status = HttpStatusCode.OK
    ) => new(status) { Content = new ByteArrayContent(content) };

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    static async Task Reject(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return;
        }
        throw new Exception("Invalid or incomplete download was accepted");
    }

    static async Task ResetChecks(string file, Uri url, JsonObject record, byte[] bytes)
    {
        const int cut = 3;
        foreach (bool recover in new[] { true, false })
        {
            File.WriteAllBytes(file + ".partial", bytes[..cut]);
            int requests = 0;
            using var client = new HttpClient(
                new Handler(request =>
                {
                    requests++;
                    Require(
                        request.Headers.Range?.ToString() == $"bytes={cut}-",
                        "Reset retry lost its resume boundary"
                    );
                    if (!recover || requests < 3)
                    {
                        throw new HttpRequestException(
                            "Reset before headers",
                            new IOException(
                                "Transport",
                                new SocketException((int)SocketError.ConnectionReset)
                            )
                        );
                    }
                    var response = Response(bytes[cut..], HttpStatusCode.PartialContent);
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                        cut,
                        bytes.Length - 1,
                        bytes.Length
                    );
                    return response;
                })
            );
            try
            {
                await VerifiedDownloads.Fetch(client, url, record, file);
                Require(
                    recover && File.ReadAllBytes(file).SequenceEqual(bytes),
                    "Reset retry accepted unverified bytes"
                );
                File.Delete(file);
            }
            catch (HttpRequestException)
            {
                Require(
                    !recover
                        && !File.Exists(file)
                        && File.ReadAllBytes(file + ".partial").SequenceEqual(bytes[..cut]),
                    "Exhausted reset retries changed the retained prefix"
                );
                File.Delete(file + ".partial");
            }
            Require(requests == 3, "Connection reset retry limit was not enforced");
        }
        foreach (bool corrupt in new[] { true, false })
        {
            int requests = 0;
            using var client = new HttpClient(
                new Handler(_ =>
                {
                    requests++;
                    return corrupt
                        ? Response(bytes.Select(b => (byte)(b ^ 1)).ToArray())
                        : Response([], HttpStatusCode.ServiceUnavailable);
                })
            );
            try
            {
                await VerifiedDownloads.Fetch(client, url, record, file);
                throw new Exception("Invalid download was accepted");
            }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException)
            {
                Require(
                    requests == 1 && !File.Exists(file) && !File.Exists(file + ".partial"),
                    "HTTP or integrity failure was retried or cached"
                );
            }
        }
    }

    public static async Task Run()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "wpilib-download-test-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(directory);
        try
        {
            var bytes = Encoding.UTF8.GetBytes("verified package bytes");
            var record = new JsonObject
            {
                ["sha256"] = Storage.Hash(bytes),
                ["size"] = (long)bytes.Length,
            };
            var file = Path.Combine(directory, "object");
            var url = new Uri("https://example.invalid/object");
            await ResetChecks(file, url, record, bytes);
            const int cut = 7;
            int requests = 0;
            using (
                var client = new HttpClient(
                    new Handler(request =>
                    {
                        requests++;
                        if (requests == 1)
                        {
                            Require(
                                request.Headers.Range is null,
                                "First request unexpectedly resumed"
                            );
                            var response = Response(bytes[..cut]);
                            response.Content.Headers.ContentLength = bytes.Length;
                            return response;
                        }
                        Require(
                            request.Headers.Range?.ToString() == $"bytes={cut}-",
                            "Retry did not request the retained prefix boundary"
                        );
                        var resumed = Response(bytes[cut..], HttpStatusCode.PartialContent);
                        resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                            cut,
                            bytes.Length - 1,
                            bytes.Length
                        );
                        return resumed;
                    })
                )
            )
            {
                await Reject(() => VerifiedDownloads.Fetch(client, url, record, file));
                Require(
                    !File.Exists(file)
                        && File.ReadAllBytes(file + ".partial").SequenceEqual(bytes[..cut]),
                    "Partial bytes entered the verified cache"
                );
                long downloaded = 0;
                var positions = new List<long>();
                await VerifiedDownloads.Fetch(
                    client,
                    url,
                    record,
                    file,
                    downloaded: count => downloaded += count,
                    position: positions.Add
                );
                Require(
                    downloaded == bytes.Length - cut,
                    "Resumed progress counted cached prefix bytes as new traffic"
                );
                Require(
                    positions.First() == cut
                        && positions.Last() == bytes.Length
                        && positions.All(p => p >= cut && p <= bytes.Length),
                    "Resumed object positions omitted the retained prefix or exceeded signed size"
                );
                Require(
                    File.ReadAllBytes(file).SequenceEqual(bytes) && !File.Exists(file + ".partial"),
                    "Resumed object was not verified and promoted"
                );
            }
            File.Delete(file);
            File.WriteAllBytes(
                file + ".partial",
                bytes[..cut].Select(b => (byte)(b ^ 1)).ToArray()
            );
            using (
                var client = new HttpClient(
                    new Handler(_ =>
                    {
                        var response = Response(bytes[cut..], HttpStatusCode.PartialContent);
                        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                            cut,
                            bytes.Length - 1,
                            bytes.Length
                        );
                        return response;
                    })
                )
            )
            {
                await Reject(() => VerifiedDownloads.Fetch(client, url, record, file));
                Require(
                    !File.Exists(file) && !File.Exists(file + ".partial"),
                    "Resumed download trusted a corrupt prefix"
                );
            }
            File.WriteAllBytes(file + ".partial", bytes[..cut]);
            using (
                var client = new HttpClient(
                    new Handler(request =>
                    {
                        Require(
                            request.Headers.Range is not null,
                            "Existing prefix was not offered for resume"
                        );
                        return Response(bytes); // Server ignores Range: replace, never append.
                    })
                )
            )
            {
                long downloaded = 0;
                var positions = new List<long>();
                await VerifiedDownloads.Fetch(
                    client,
                    url,
                    record,
                    file,
                    downloaded: count => downloaded += count,
                    position: positions.Add
                );
                Require(
                    downloaded == bytes.Length,
                    "Restarted transfer did not count all incoming bytes"
                );
                Require(
                    positions.First() == 0 && positions.Last() == bytes.Length,
                    "Range-ignoring response did not restart absolute progress"
                );
                Require(
                    File.ReadAllBytes(file).SequenceEqual(bytes),
                    "Full response was appended to the prefix"
                );
            }
            File.Delete(file);
            File.WriteAllBytes(file + ".partial", bytes[..cut]);
            using (
                var client = new HttpClient(
                    new Handler(_ =>
                    {
                        var response = Response(bytes[cut..], HttpStatusCode.PartialContent);
                        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                            cut + 1,
                            bytes.Length - 1,
                            bytes.Length
                        );
                        return response;
                    })
                )
            )
            {
                await Reject(() => VerifiedDownloads.Fetch(client, url, record, file));
                Require(
                    !File.Exists(file) && !File.Exists(file + ".partial"),
                    "Invalid range entered the cache or retained an unsafe prefix"
                );
            }
            File.WriteAllBytes(file + ".partial", bytes.Select(b => (byte)(b ^ 1)).ToArray());
            using (
                var client = new HttpClient(
                    new Handler(_ =>
                        throw new Exception(
                            "A complete partial should be checked before networking"
                        )
                    )
                )
            )
            {
                await Reject(() => VerifiedDownloads.Fetch(client, url, record, file));
                Require(
                    !File.Exists(file) && !File.Exists(file + ".partial"),
                    "Bad completed prefix was retained"
                );
                File.WriteAllBytes(file + ".partial", bytes);
                await VerifiedDownloads.Fetch(client, url, record, file);
                Require(
                    File.ReadAllBytes(file).SequenceEqual(bytes),
                    "Complete valid prefix needed network access"
                );
            }
            File.Delete(file);
            using (
                var client = new HttpClient(
                    new Handler(_ => Response(bytes.Select(b => (byte)(b ^ 1)).ToArray()))
                )
            )
            {
                await Reject(() => VerifiedDownloads.Fetch(client, url, record, file));
                Require(
                    !File.Exists(file) && !File.Exists(file + ".partial"),
                    "Incorrect full hash was accepted"
                );
            }
            using (var client = new HttpClient(new Handler(_ => Response(bytes))))
            {
                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                File.WriteAllBytes(file + ".partial", bytes);
                bool observed = false;
                try
                {
                    await VerifiedDownloads.Fetch(client, url, record, file, canceled.Token);
                }
                catch (OperationCanceledException)
                {
                    observed = true;
                }
                Require(
                    observed && !File.Exists(file) && File.Exists(file + ".partial"),
                    "Canceled transfer entered the cache"
                );
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
        Console.WriteLine("Passed authenticated download resume and partial-cache checks");
    }
}
