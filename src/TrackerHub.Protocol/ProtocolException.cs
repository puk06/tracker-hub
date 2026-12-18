namespace TrackerHub.Protocol;

/// <summary>Errors produced by the protocol codec.</summary>
public class ProtocolException : Exception
{
    public ProtocolException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>The peer closed the connection in the middle of a frame.</summary>
public sealed class DisconnectedException : ProtocolException
{
    public DisconnectedException(string message = "connection closed", Exception? inner = null) : base(message, inner) { }
}

public sealed class BadMagicException : ProtocolException
{
    public uint Magic { get; }

    public BadMagicException(uint magic) : base($"bad magic: 0x{magic:x8}") => Magic = magic;
}

public sealed class PayloadTooLargeException : ProtocolException
{
    public int Length { get; }

    public PayloadTooLargeException(int length) : base($"payload too large: {length} bytes") => Length = length;
}

public sealed class BadLengthException : ProtocolException
{
    public int Expected { get; }
    public int Got { get; }

    public BadLengthException(int expected, int got) : base($"bad payload length: expected {expected}, got {got}")
    {
        Expected = expected;
        Got = got;
    }
}

public sealed class UnsupportedVersionException : ProtocolException
{
    public byte Major { get; }
    public byte Minor { get; }

    public UnsupportedVersionException(byte major, byte minor) : base($"unsupported protocol version {major}.{minor}")
    {
        Major = major;
        Minor = minor;
    }
}

public sealed class CborProtocolException : ProtocolException
{
    public CborProtocolException(string message, Exception? inner = null) : base($"CBOR error: {message}", inner) { }
}
