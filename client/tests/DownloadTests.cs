using System.Net;
using System.Net.Http.Headers;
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
                await VerifiedDownloads.Fetch(client, url, record, file);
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
                await VerifiedDownloads.Fetch(client, url, record, file);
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
