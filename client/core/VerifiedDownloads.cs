using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

/// <summary>
/// Resumable transport for an already authenticated file record. Partial bytes
/// are never trusted cache entries: only the complete signed hash can promote them.
/// </summary>
public static class VerifiedDownloads
{
    public static async Task Fetch(
        HttpClient client,
        Uri url,
        JsonNode record,
        string destination,
        CancellationToken cancellationToken = default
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
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
        }
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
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
            await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
            using (
                var output = new FileStream(
                    partial,
                    exists ? FileMode.Open : FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None
                )
            )
            {
                output.SetLength(offset);
                output.Position = offset;
                var buffer = new byte[65536];
                long written = offset;
                int count;
                while ((count = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    written = checked(written + count);
                    if (written > size)
                    {
                        throw new InvalidDataException("Oversized package download");
                    }
                    output.Write(buffer, 0, count);
                }
                output.Flush(true);
                if (written != size)
                {
                    // Preserve the bounded prefix for the user's next attempt.
                    throw new IOException("Package download interrupted; retry to resume it");
                }
            }
            Promote(partial, destination, record);
        }
        catch (InvalidDataException)
        {
            File.Delete(partial);
            throw;
        }
    }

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
