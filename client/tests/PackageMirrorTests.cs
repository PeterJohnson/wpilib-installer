using System.Net;
using System.Text.Json.Nodes;
using Wpilib.Installer;

internal static class PackageMirrorTests
{
    static readonly Uri Primary = new("https://packages.wpilib.org/installer/2027/test/object.bin");
    static readonly Uri Backup = new("https://frcmaven.wpi.edu/installer/2027/test/object.bin");

    static JsonObject Source() =>
        new()
        {
            ["transport_mirrors"] = new JsonArray(
                new JsonObject
                {
                    ["primary"] = "https://packages.wpilib.org/installer/",
                    ["backup"] = "https://frcmaven.wpi.edu/installer/",
                }
            ),
        };

    static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    static async Task MustFail(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error)
            when (error
                    is IOException
                        or InvalidDataException
                        or HttpRequestException
                        or OperationCanceledException
            )
        {
            return;
        }
        throw new Exception("Invalid mirror operation was accepted");
    }

    public static async Task Run()
    {
        var log = new List<string>();
        var requests = new List<Uri>();
        var timeout = TimeSpan.FromSeconds(2);
        int[] availabilityStatuses = [404, 408, 429, 500, 502, 503, 504, 520, 521, 522, 523, 524];
        foreach (var status in availabilityStatuses)
        {
            using var scope = PackageMirrors.Begin(Source(), log.Add);
            requests.Clear();
            var bytes = await PackageMirrors.Fetch(
                Primary,
                (uri, _) =>
                {
                    requests.Add(uri);
                    return uri == Primary
                        ? Task.FromException<byte[]>(
                            new HttpRequestException("Unavailable", null, (HttpStatusCode)status)
                        )
                        : Task.FromResult(new byte[] { 1, 2, 3 });
                },
                timeout,
                default
            );
            Require(
                requests.SequenceEqual([Primary, Backup])
                    && bytes.SequenceEqual(new byte[] { 1, 2, 3 }),
                "Mirror changed object path or bytes"
            );
            requests.Clear();
            await PackageMirrors.Fetch(
                Primary,
                (uri, _) =>
                {
                    requests.Add(uri);
                    return Task.FromResult(true);
                },
                timeout,
                default
            );
            Require(requests.SequenceEqual([Backup]), "Operation retried an unavailable primary");
        }
        Require(
            log.Count == availabilityStatuses.Length,
            "Fallback diagnostics were repeated or missing"
        );
        using (PackageMirrors.Begin(Source(), _ => { }))
        {
            requests.Clear();
            await PackageMirrors.Fetch(
                Primary,
                (uri, _) =>
                {
                    requests.Add(uri);
                    return Task.FromResult(true);
                },
                timeout,
                default
            );
            Require(
                requests.SequenceEqual([Primary]),
                "A later operation did not prefer the primary"
            );
            // Missing next-root metadata is represented as null by the TUF adapter.
            int count = 0;
            var missing = await PackageMirrors.Fetch<byte[]?>(
                Primary,
                (_, _) =>
                {
                    count++;
                    return Task.FromResult<byte[]?>(null);
                },
                timeout,
                default
            );
            Require(missing is null && count == 1, "Expected protocol absence triggered fallback");
        }
        foreach (
            var error in new Exception[]
            {
                new HttpRequestException("Denied", null, HttpStatusCode.Unauthorized),
                new HttpRequestException("Denied", null, HttpStatusCode.Forbidden),
                new HttpRequestException("Unsupported", null, HttpStatusCode.NotImplemented),
                new HttpRequestException("Origin TLS handshake failed", null, (HttpStatusCode)525),
                new HttpRequestException("Origin certificate invalid", null, (HttpStatusCode)526),
                new HttpRequestException(
                    HttpRequestError.SecureConnectionError,
                    "Invalid certificate"
                ),
                new InvalidDataException("Signature, hash or metadata verification failed"),
                new IOException("Expired or rollback metadata"),
                new OperationCanceledException(),
            }
        )
        {
            using var scope = PackageMirrors.Begin(Source(), _ =>
                throw new Exception("Forbidden fallback was logged")
            );
            int count = 0;
            await MustFail(() =>
                PackageMirrors.Fetch<bool>(
                    Primary,
                    (_, _) =>
                    {
                        count++;
                        return Task.FromException<bool>(error);
                    },
                    timeout,
                    default
                )
            );
            Require(
                count == 1,
                "Verification, authorization or certificate failure triggered fallback"
            );
        }
        foreach (
            var error in new Exception[]
            {
                new HttpRequestException(HttpRequestError.NameResolutionError, "DNS unavailable"),
                new HttpRequestException(
                    HttpRequestError.ConnectionError,
                    "Connection unavailable"
                ),
                new HttpIOException(HttpRequestError.ResponseEnded, "Interrupted body"),
            }
        )
        {
            using var scope = PackageMirrors.Begin(Source(), _ => { });
            int count = 0;
            await MustFail(() =>
                PackageMirrors.Fetch<bool>(
                    Primary,
                    (_, _) =>
                    {
                        count++;
                        return Task.FromException<bool>(error);
                    },
                    timeout,
                    default
                )
            );
            Require(count == 2, "Both-endpoint failure did not stop after one fallback");
        }
        using (PackageMirrors.Begin(Source(), _ => { }))
        {
            var missing = new HttpRequestException(
                "Required object missing",
                null,
                HttpStatusCode.NotFound
            );
            try
            {
                await PackageMirrors.Fetch<bool>(
                    Primary,
                    (uri, _) =>
                        Task.FromException<bool>(
                            uri == Primary
                                ? missing
                                : new HttpRequestException(
                                    HttpRequestError.ConnectionError,
                                    "Backup unavailable"
                                )
                        ),
                    timeout,
                    default
                );
                throw new IOException("Missing object unexpectedly succeeded");
            }
            catch (HttpRequestException error)
            {
                Require(
                    ReferenceEquals(error, missing),
                    "Unavailable backup changed required 404 into cache-fallback permission"
                );
            }
        }
        foreach (
            var unrelated in new[]
            {
                "https://update.code.visualstudio.com/archive.zip",
                "https://packages.wpilib.org/installer-other/object.bin",
            }
        )
        {
            using var scope = PackageMirrors.Begin(Source(), _ =>
                throw new Exception("Unrelated source used a replica")
            );
            int count = 0;
            await MustFail(() =>
                PackageMirrors.Fetch<bool>(
                    new Uri(unrelated),
                    (_, _) =>
                    {
                        count++;
                        return Task.FromException<bool>(
                            new HttpRequestException(
                                "Unavailable",
                                null,
                                HttpStatusCode.ServiceUnavailable
                            )
                        );
                    },
                    timeout,
                    default
                )
            );
            Require(count == 1, "External archive was redirected to the package mirror");
        }
        using (PackageMirrors.Begin(Source(), _ => { }))
        {
            var value = await PackageMirrors.Fetch(
                Primary,
                async (uri, token) =>
                {
                    if (uri == Primary)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    return uri;
                },
                TimeSpan.FromMilliseconds(20),
                default
            );
            Require(value == Backup, "Primary timeout did not use a fresh backup deadline");
        }
        using (
            PackageMirrors.Begin(Source(), _ => throw new Exception("Cancellation used a replica"))
        )
        using (var cancel = new CancellationTokenSource())
        {
            int count = 0;
            await MustFail(() =>
                PackageMirrors.Fetch<bool>(
                    Primary,
                    async (_, token) =>
                    {
                        count++;
                        cancel.Cancel();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        return true;
                    },
                    timeout,
                    cancel.Token
                )
            );
            Require(count == 1, "User cancellation sent a backup request");
        }
        foreach (
            var primary in new[]
            {
                "http://packages.wpilib.org/installer/",
                "https://packages.wpilib.org/installer",
                "https://user:password@packages.wpilib.org/installer/",
                "https://packages.wpilib.org/installer/?query",
            }
        )
        {
            var source = Source();
            source["transport_mirrors"]![0]!["primary"] = primary;
            await MustFail(() =>
            {
                using var scope = PackageMirrors.Begin(source, _ => { });
                return Task.CompletedTask;
            });
        }
        foreach (
            var value in new JsonNode?[]
            {
                null,
                JsonValue.Create(false),
                new JsonObject(),
                new JsonArray(1),
            }
        )
        {
            var source = new JsonObject { ["transport_mirrors"] = value };
            await MustFail(() =>
            {
                using var scope = PackageMirrors.Begin(source, _ => { });
                return Task.CompletedTask;
            });
        }
        Console.WriteLine(
            "Passed mirror availability, bounded retries, sticky operation, cancellation and verification boundaries"
        );
    }
}
