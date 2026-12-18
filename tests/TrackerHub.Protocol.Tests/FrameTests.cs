using System.Text;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Protocol.Tests;

public class FrameTests
{
    [Fact]
    public void HeaderRoundTrip()
    {
        var frame = Frame.Create(MessageType.Hello, 7, [1, 2, 3, 4]);
        var bytes = frame.Encode();

        Assert.Equal(Frame.HeaderSize + 4, bytes.Length);
        Assert.Equal("THUB"u8.ToArray(), bytes[..4]);

        var decoded = Frame.Decode(bytes);
        Assert.Equal(frame.Type, decoded.Type);
        Assert.Equal(frame.Sequence, decoded.Sequence);
        Assert.Equal(frame.Payload, decoded.Payload);
        Assert.Equal(1, decoded.VersionMajorValue);
        Assert.Equal(0, decoded.VersionMinorValue);
    }

    [Fact]
    public void RejectsBadMagic()
    {
        var bytes = Frame.Create(MessageType.Ping, 0, []).Encode();
        bytes[0] = (byte)'X';
        Assert.Throws<BadMagicException>(() => Frame.Decode(bytes));
    }

    [Fact]
    public void RejectsTruncatedFrame()
    {
        var bytes = Frame.Create(MessageType.Ping, 0, [1]).Encode();
        Assert.Throws<BadLengthException>(() => Frame.Decode(bytes.AsSpan(0, bytes.Length - 1)));
    }

    [Fact]
    public void RejectsOversizedPayload()
    {
        var header = new byte[Frame.HeaderSize];
        BitConverter.TryWriteBytes(header.AsSpan(0, 4), Frame.Magic);
        header[4] = 1;
        header[5] = 0;
        BitConverter.TryWriteBytes(header.AsSpan(8, 4), (uint)(Frame.MaxPayload + 1));
        Assert.Throws<PayloadTooLargeException>(() => Frame.Decode(header));
    }

    [Fact]
    public void KnownWireLayout()
    {
        var bytes = Frame.Create(MessageType.Hello, 0x0102030405060708, []).Encode();
        Assert.Equal(
            new byte[]
            {
                0x54, 0x48, 0x55, 0x42, 0x01, 0x00, 0x01, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x08, 0x07, 0x06, 0x05,
                0x04, 0x03, 0x02, 0x01,
            },
            bytes);
    }

    [Fact]
    public async Task StreamRoundTrip()
    {
        using var stream = new MemoryStream();
        await FrameCodec.WriteFrameAsync(stream, MessageType.Ping, 3, new byte[] { 9, 8 });
        await FrameCodec.WriteFrameAsync(stream, MessageType.Bye, 4, ReadOnlyMemory<byte>.Empty);
        stream.Position = 0;

        var first = await FrameCodec.ReadFrameAsync(stream);
        Assert.Equal(MessageType.Ping, first.Type);
        Assert.Equal(3UL, first.Sequence);
        Assert.Equal(new byte[] { 9, 8 }, first.Payload);

        var second = await FrameCodec.ReadFrameAsync(stream);
        Assert.Equal(MessageType.Bye, second.Type);
        Assert.Equal(4UL, second.Sequence);
        Assert.Empty(second.Payload);

        await Assert.ThrowsAsync<DisconnectedException>(async () => await FrameCodec.ReadFrameAsync(stream));
    }
}
