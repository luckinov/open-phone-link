using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.Protocol;

public readonly record struct BridgeFrame(FrameType Type, byte Flags, byte[] Payload);

public static class BridgeFrameCodec
{
    private const byte Magic0 = (byte)'P';
    private const byte Magic1 = (byte)'B';
    private const int HeaderSize = 8;
    private const int MaxPayloadSize = 1024 * 1024; // 1 MB safety guard

    public static async Task WriteFrameAsync(
        Stream stream,
        FrameType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct,
        byte flags = 0)
    {
        var header = new byte[HeaderSize];
        header[0] = Magic0;
        header[1] = Magic1;
        header[2] = (byte)type;
        header[3] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)payload.Length);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteJsonAsync<T>(
        Stream stream,
        FrameType type,
        T value,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value, JsonDefaults.Options);
        var bytes = Encoding.UTF8.GetBytes(json);
        return WriteFrameAsync(stream, type, bytes, ct);
    }

    public static async Task<BridgeFrame?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        if (header[0] != Magic0 || header[1] != Magic1)
        {
            throw new InvalidDataException($"Invalid PhoneBridge frame magic: 0x{header[0]:X2} 0x{header[1]:X2}");
        }

        var type = (FrameType)header[2];
        var flags = header[3];
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
        if (length > MaxPayloadSize)
        {
            throw new InvalidDataException($"Frame payload too large: {length} bytes");
        }

        var payload = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0 && !await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
        {
            return null;
        }

        return new BridgeFrame(type, flags, payload);
    }

    public static T? DeserializeJson<T>(byte[] payload)
    {
        if (payload.Length == 0) return default;
        var json = Encoding.UTF8.GetString(payload);
        return JsonSerializer.Deserialize<T>(json, JsonDefaults.Options);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }
}
