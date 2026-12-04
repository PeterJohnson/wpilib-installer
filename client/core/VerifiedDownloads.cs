using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>
/// Resumable transport for an already authenticated file record. Partial bytes
/// are never trusted cache entries: only the complete signed hash can promote them.
/// </summary>
public static class VerifiedDownloads
{
    // Metadata and payloads share proxy/TLS policy, with separate timeout pools.
    internal static HttpClient Client => NetworkTransport.Payloads;

    public static async Task Fetch(
        HttpClient client,
        Uri url,
        JsonNode record,
        string destination,
        CancellationToken cancellationToken = default,
        Action<int>? downloaded = null,
        Action<long>? position = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var size = record["size"]!.GetValue<long>();
        Archive.Require(size is >= 0 and <= 32L * 1024 * 1024 * 1024, "Invalid payload size");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = destination + ".partial";
        // The caller serializes the installation's cache. Reject predictable-path
        // links, including dangling ones, before opening a retained partial file.
        Archive.Require(
            new FileInfo(partial).LinkTarget is null,
            "Partial download is a symbolic link"
        );
        bool exists = File.Exists(partial);
        if (exists)
        {
            Files.RejectLink(partial);
        }
        long offset = exists ? new FileInfo(partial).Length : 0;
        if (offset > size)
        {
            File.Delete(partial);
            throw new InvalidDataException("Partial download exceeds the signed file length");
        }
        if (exists && offset == size)
        {
            Promote(partial, destination, record);
            position?.Invoke(size);
            return;
        }

        using var response = await Send(client, url, offset, cancellationToken);
        response.EnsureSuccessStatusCode();
        try
        {
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (
                    range is null
                    || range.Unit != "bytes"
                    || range.From != offset
                    || range.To != size - 1
                    || range.Length != size
                )
                {
                    throw new InvalidDataException("Server returned an unexpected payload range");
                }
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                // Artifactory/R2 endpoints may ignore Range. Restart the same
                // authenticated object rather than append a second full response.
                offset = 0;
            }
            else
            {
                throw new InvalidDataException("Unexpected payload response status");
            }
            if (response.Content.Headers.ContentLength is long length && length != size - offset)
            {
                throw new InvalidDataException(
                    "Payload response length differs from the signed file"
                );
            }
            if (response.Content.Headers.ContentEncoding.Count != 0)
            {
                throw new InvalidDataException(
                    "Encoded payload responses cannot be resumed safely"
                );
            }
            position?.Invoke(offset);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (
                var output = new FileStream(
                    partial,
                    exists ? FileMode.Open : FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None
                )
            )
            {
                output.SetLength(offset);
                var buffer = new byte[65536];
                // Authenticate the retained prefix and incoming suffix as one stream.
                // Hashing only the suffix would let a corrupt prefix enter the cache.
                int count;
                while ((count = await output.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, count);
                }
                output.Position = offset;
                long written = offset;
                while ((count = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    written = checked(written + count);
                    if (written > size)
                    {
                        throw new InvalidDataException("Oversized package download");
                    }
                    output.Write(buffer, 0, count);
                    hash.AppendData(buffer, 0, count);
                    downloaded?.Invoke(count);
                    position?.Invoke(written);
                }
                output.Flush(true);
                if (written != size)
                {
                    // Preserve the bounded prefix for the user's next attempt.
                    throw new HttpIOException(
                        HttpRequestError.ResponseEnded,
                        "Package download interrupted; retry to resume it"
                    );
                }
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != Files.Text(record["sha256"]))
            {
                throw new InvalidDataException("Corrupt downloaded payload");
            }
            File.Move(partial, destination, true);
        }
        catch (InvalidDataException)
        {
            File.Delete(partial);
            throw;
        }
    }

    static async Task<HttpResponseMessage> Send(
        HttpClient client,
        Uri url,
        long offset,
        CancellationToken cancellationToken
    )
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
            }
            try
            {
                return await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken
                );
            }
            catch (HttpRequestException error) when (attempt < 2 && ConnectionReset(error))
            {
                // A peer can reset a connection before sending headers. Retry
                // only this idempotent GET; status, body and integrity failures
                // remain visible, and the retained prefix is unchanged.
                await Task.Delay(100 * (attempt + 1), cancellationToken);
            }
        }
    }

    static bool ConnectionReset(Exception error) =>
        error
            is SocketException
            {
                SocketErrorCode: SocketError.ConnectionReset
                    or SocketError.ConnectionAborted
                    or SocketError.NetworkReset
            }
        || (error.InnerException is not null && ConnectionReset(error.InnerException));

    static void Promote(string partial, string destination, JsonNode record)
    {
        try
        {
            Files.Verify(partial, record);
        }
        catch (IOException)
        {
            // A complete but incorrect object is not a useful resume prefix.
            File.Delete(partial);
            throw;
        }
        File.Move(partial, destination, true);
    }
}
