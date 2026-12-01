using System.Net;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>
/// Changes only transport locations, never signed records, repository identities
/// or cache paths. A scope belongs to one operation and is shared by its transfers.
/// </summary>
internal static class PackageMirrors
{
    static readonly AsyncLocal<Scope?> Current = new();

    sealed class Replica(Uri primary, Uri backup)
    {
        public Uri Primary { get; } = primary;
        public Uri Backup { get; } = backup;
        public int Failed;
    }

    sealed class Scope(Replica[] replicas, Action<string> log, Scope? previous) : IDisposable
    {
        public Replica[] Replicas { get; } = replicas;
        public Action<string> Log { get; } = log;

        public void Dispose() => Current.Value = previous;
    }

    public static IDisposable Begin(JsonObject source, Action<string> log)
    {
        var entries = source.ContainsKey("transport_mirrors")
            ? source["transport_mirrors"] as JsonArray
                ?? throw new IOException("Invalid package transport mirrors")
            : new JsonArray();
        Archive.Require(entries.Count <= 8, "Too many package transport mirrors");
        var replicas = new List<Replica>();
        foreach (var item in entries)
        {
            var entry =
                item as JsonObject ?? throw new IOException("Invalid package transport mirror");
            Archive.Require(entry.Count == 2, "Invalid package transport mirror fields");
            var primary = CatalogStore.Url(Files.Text(entry["primary"]), false);
            var backup = CatalogStore.Url(Files.Text(entry["backup"]), false);
            Archive.Require(
                primary.AbsolutePath.EndsWith('/')
                    && backup.AbsolutePath.EndsWith('/')
                    && primary != backup
                    && !replicas.Any(r =>
                        r.Primary.IsBaseOf(primary) || primary.IsBaseOf(r.Primary)
                    ),
                "Mirror bases must be distinct, non-overlapping HTTPS directories"
            );
            replicas.Add(new Replica(primary, backup));
        }
        var scope = new Scope(replicas.ToArray(), log, Current.Value);
        Current.Value = scope;
        return scope;
    }

    public static async Task<T> Fetch<T>(
        Uri original,
        Func<Uri, CancellationToken, Task<T>> fetch,
        TimeSpan attemptTimeout,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var scope = Current.Value;
        var replica =
            original.UserInfo.Length == 0
            && original.Query.Length == 0
            && original.Fragment.Length == 0
                ? scope?.Replicas.FirstOrDefault(r => r.Primary.IsBaseOf(original))
                : null;
        var backup = replica is null
            ? null
            : new Uri(replica.Backup, replica.Primary.MakeRelativeUri(original));
        bool primary = replica is null || Volatile.Read(ref replica.Failed) == 0;
        HttpRequestException? requiredMissing = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(attemptTimeout);
        try
        {
            return await fetch(primary ? original : backup!, deadline.Token);
        }
        catch (Exception error)
            when (replica is not null
                && primary
                && AvailableElsewhere(error, cancellationToken, deadline.Token)
            )
        {
            if (error is HttpRequestException { StatusCode: HttpStatusCode.NotFound } missing)
                requiredMissing = missing;
            if (Interlocked.Exchange(ref replica.Failed, 1) == 0)
            {
                scope!.Log("Primary package server unavailable. Using the backup package server.");
            }
        }
        // A fresh deadline gives the backup its own bounded attempt. User
        // cancellation remains linked and never selects an alternate endpoint.
        using var fallbackDeadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken
        );
        fallbackDeadline.CancelAfter(attemptTimeout);
        try
        {
            return await fetch(backup!, fallbackDeadline.Token);
        }
        catch (Exception error)
            when (requiredMissing is not null
                && AvailableElsewhere(error, cancellationToken, fallbackDeadline.Token)
            )
        {
            // A required object was explicitly absent. An unavailable replica
            // must not turn that response into permission to use cached metadata.
            throw requiredMissing;
        }
    }

    public static bool Covers(Uri location) =>
        Current.Value?.Replicas.Any(r => r.Primary.IsBaseOf(location)) == true;

    static bool AvailableElsewhere(
        Exception error,
        CancellationToken user,
        CancellationToken attempt
    )
    {
        if (user.IsCancellationRequested)
        {
            return false;
        }
        return error switch
        {
            OperationCanceledException when attempt.IsCancellationRequested => true,
            TaskCanceledException { InnerException: TimeoutException } => true,
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
                false,
            HttpRequestException
            {
                StatusCode: HttpStatusCode.NotFound
                    or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout
            } => true,
            // Cloudflare's retryable origin-availability responses. Its TLS
            // handshake/certificate responses (525/526) are deliberately absent.
            HttpRequestException { StatusCode: { } status } when (int)status is >= 520 and <= 524 =>
                true,
            HttpRequestException
            {
                StatusCode: null,
                HttpRequestError: HttpRequestError.NameResolutionError
                    or HttpRequestError.ConnectionError
                    or HttpRequestError.ResponseEnded
            } => true,
            HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => true,
            _ => false,
        };
    }
}
