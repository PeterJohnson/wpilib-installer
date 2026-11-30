using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wpilib.Installer;

// A private local protocol, not a package authority or an on-disk state format.
// Different frame limits let the receiver reject oversized requests/control
// messages before allocating a response-sized buffer.
internal static class CoordinatorWire
{
    public const int RequestLimit = 2 * 1024 * 1024;
    public const int ControlLimit = 1024;
    public const int ResponseLimit = 2 * InstallationState.Limit;

    public static async Task<JsonObject> Read(
        Stream stream,
        int limit,
        CancellationToken token = default
    )
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size <= 0 || size > limit)
        {
            throw new IOException("Invalid private coordinator frame length");
        }
        var bytes = new byte[size];
        await stream.ReadExactlyAsync(bytes, token);
        try
        {
            return JsonNode.Parse(bytes, documentOptions: new JsonDocumentOptions { MaxDepth = 64 })
                    as JsonObject
                ?? throw new IOException("Invalid private coordinator message");
        }
        catch (JsonException error)
        {
            // Do not include request contents: the first frame can contain credentials.
            throw new IOException("Invalid private coordinator message", error);
        }
    }

    public static async Task Write(
        Stream stream,
        JsonObject message,
        int limit,
        CancellationToken token = default
    )
    {
        using var bytes = new LimitedBuffer(limit);
        using (var writer = new Utf8JsonWriter(bytes))
        {
            message.WriteTo(writer);
        }
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, checked((int)bytes.Length));
        await stream.WriteAsync(header, token);
        bytes.Position = 0;
        await bytes.CopyToAsync(stream, token);
        await stream.FlushAsync(token);
    }

    sealed class LimitedBuffer(int limit) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position + buffer.Length > limit)
            {
                throw new IOException("Private coordinator message exceeds its size limit");
            }
            var bytes = buffer.ToArray();
            base.Write(bytes, 0, bytes.Length);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count > limit)
            {
                throw new IOException("Private coordinator message exceeds its size limit");
            }
            base.Write(buffer, offset, count);
        }
    }
}
