using System.Buffers.Binary;

namespace TrackerHub.Protocol;

/// <summary>A single protocol frame: a 20-byte header and a payload.</summary>
public sealed record Frame(MessageType Type, ulong Sequence, byte[] Payload)
{
    public const int HeaderSize = 20;
    public const int MaxPayload = 65_536;
    public const byte VersionMajor = 1;
    public const byte VersionMinor = 0;

    /// <summary>"THUB" as a little-endian u32.</summary>
    public const uint Magic = 0x4255_4854;

    public byte VersionMajorValue { get; init; } = VersionMajor;
    public byte VersionMinorValue { get; init; } = VersionMinor;

    public static Frame Create(MessageType type, ulong sequence, ReadOnlySpan<byte> payload)
        => new(type, sequence, payload.ToArray());

    public byte[] Encode()
    {
        if (Payload.Length > MaxPayload)
            throw new PayloadTooLargeException(Payload.Length);

        var bytes = new byte[HeaderSize + Payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), Magic);
        bytes[4] = VersionMajorValue;
        bytes[5] = VersionMinorValue;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), Type.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), (uint)Payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(12, 8), Sequence);
        Payload.CopyTo(bytes, HeaderSize);
        return bytes;
    }

    public static Frame Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderSize)
            throw new BadLengthException(HeaderSize, bytes.Length);

        var (major, minor, type, length, sequence) = DecodeHeader(bytes[..HeaderSize]);
        var expected = HeaderSize + length;
        if (bytes.Length != expected)
            throw new BadLengthException(expected, bytes.Length);

        return new Frame(type, sequence, bytes[HeaderSize..].ToArray())
        {
            VersionMajorValue = major,
            VersionMinorValue = minor,
        };
    }

    internal static (byte Major, byte Minor, MessageType Type, int Length, ulong Sequence) DecodeHeader(ReadOnlySpan<byte> header)
    {
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
        if (magic != Magic)
            throw new BadMagicException(magic);

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        if (length > MaxPayload)
            throw new PayloadTooLargeException((int)length);

        return (
            header[4],
            header[5],
            new MessageType(BinaryPrimitives.ReadUInt16LittleEndian(header[6..8])),
            (int)length,
            BinaryPrimitives.ReadUInt64LittleEndian(header[12..20]));
    }
}

/// <summary>Async frame I/O over any stream (Unix socket stream in practice).</summary>
public static class FrameCodec
{
    public static async ValueTask WriteFrameAsync(Stream stream, Frame frame, CancellationToken ct = default)
    {
        var bytes = frame.Encode();
        try
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new DisconnectedException("connection closed", ex);
        }
    }

    public static async ValueTask WriteFrameAsync(Stream stream, MessageType type, ulong sequence, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        var header = new byte[Frame.HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), Frame.Magic);
        header[4] = Frame.VersionMajor;
        header[5] = Frame.VersionMinor;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), type.Value);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(12, 8), sequence);

        try
        {
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new DisconnectedException("connection closed", ex);
        }
    }

    public static async ValueTask<Frame> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        var header = new byte[Frame.HeaderSize];
        await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        var (major, minor, type, length, sequence) = Frame.DecodeHeader(header);

        var payload = new byte[length];
        if (length > 0)
            await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);

        return new Frame(type, sequence, payload)
        {
            VersionMajorValue = major,
            VersionMinorValue = minor,
        };
    }

    private static async ValueTask ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        try
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
                if (n == 0)
                    throw new DisconnectedException();
                read += n;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ObjectDisposedException)
        {
            throw new DisconnectedException("connection closed", ex);
        }
    }
}
