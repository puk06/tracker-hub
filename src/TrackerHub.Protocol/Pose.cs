using System.Buffers.Binary;
using System.Numerics;

namespace TrackerHub.Protocol;

/// <summary>OpenXR / Monado space-relation flag bits.</summary>
public static class PoseFlags
{
    public const uint OrientationValid = 0x0000_0001;
    public const uint PositionValid = 0x0000_0002;
    public const uint OrientationTracked = 0x0000_0004;
    public const uint PositionTracked = 0x0000_0008;
    public const uint LinearVelocityValid = 0x0000_0010;
    public const uint AngularVelocityValid = 0x0000_0020;
    public const uint DefaultValid = OrientationValid | PositionValid | OrientationTracked | PositionTracked;
}

public static class ReferenceConstants
{
    public const byte BatteryUnknown = 0xFF;

    public const uint ReferenceSpaceHmdOrigin = 0;
    public const uint ReferenceSpaceStage = 1;

    public const uint ReferenceFlagHmd = 1 << 0;
    public const uint ReferenceFlagLeft = 1 << 1;
    public const uint ReferenceFlagRight = 1 << 2;
}

/// <summary>A rigid pose in OpenXR conventions (right-handed, +Y up, -Z forward, metres).</summary>
public readonly record struct Pose(Vector3 Position, Quaternion Orientation, uint RelationFlags)
{
    public static Pose Identity => new(Vector3.Zero, Quaternion.Identity, PoseFlags.DefaultValid);

    public bool IsFinite =>
        float.IsFinite(Position.X) && float.IsFinite(Position.Y) && float.IsFinite(Position.Z) &&
        float.IsFinite(Orientation.X) && float.IsFinite(Orientation.Y) &&
        float.IsFinite(Orientation.Z) && float.IsFinite(Orientation.W);

    public float QuaternionNormSquared =>
        Orientation.X * Orientation.X + Orientation.Y * Orientation.Y +
        Orientation.Z * Orientation.Z + Orientation.W * Orientation.W;

    public bool IsValid => RelationFlags != 0 && IsFinite && QuaternionNormSquared >= 0.1f;

    public bool HasPosition => (RelationFlags & PoseFlags.PositionValid) != 0;

    public bool HasOrientation => (RelationFlags & PoseFlags.OrientationValid) != 0;

    /// <summary>Serializes the 36-byte wire layout.</summary>
    public void WriteTo(Span<byte> destination)
    {
        PoseBinary.Write(destination, this);
    }

    public static Pose ReadFrom(ReadOnlySpan<byte> source) => PoseBinary.Read(source);
}

internal static class PoseBinary
{
    public const int PoseSize = 36;
    public const int TrackerPoseSize = 76;
    public const int BackendTrackerPoseSize = 80;
    public const int ReferenceFrameSize = 124;

    public static void Write(Span<byte> outBytes, Pose pose)
    {
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[0..], pose.Position.X);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[4..], pose.Position.Y);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[8..], pose.Position.Z);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[12..], pose.Orientation.X);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[16..], pose.Orientation.Y);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[20..], pose.Orientation.Z);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[24..], pose.Orientation.W);
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes[28..], pose.RelationFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes[32..], 0);
    }

    public static Pose Read(ReadOnlySpan<byte> bytes)
    {
        ExpectLength(bytes.Length, PoseSize);
        return ReadAt(bytes, 0);
    }

    public static Pose ReadAt(ReadOnlySpan<byte> bytes, int offset)
    {
        var s = bytes[offset..];
        var position = new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(s[0..]),
            BinaryPrimitives.ReadSingleLittleEndian(s[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(s[8..]));
        var orientation = new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(s[12..]),
            BinaryPrimitives.ReadSingleLittleEndian(s[16..]),
            BinaryPrimitives.ReadSingleLittleEndian(s[20..]),
            BinaryPrimitives.ReadSingleLittleEndian(s[24..]));
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(s[28..]);
        return new Pose(position, orientation, flags);
    }

    public static void WriteVec3(Span<byte> outBytes, Vector3 value)
    {
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[0..], value.X);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[4..], value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(outBytes[8..], value.Z);
    }

    public static Vector3 ReadVec3(ReadOnlySpan<byte> bytes)
    {
        return new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(bytes[0..]),
            BinaryPrimitives.ReadSingleLittleEndian(bytes[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(bytes[8..]));
    }

    public static void ExpectLength(int actual, int expected)
    {
        if (actual != expected)
            throw new BadLengthException(expected, actual);
    }
}

/// <summary>A tracker pose after calibration, using a session-local tracker index.</summary>
public readonly record struct TrackerPose(
    ushort TrackerIndex,
    long TimeNs,
    Pose Pose,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    byte Battery,
    bool Connected,
    bool Enabled)
{
    public byte[] Encode()
    {
        var bytes = new byte[PoseBinary.TrackerPoseSize];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(0), TrackerIndex);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), TimeNs);
        PoseBinary.Write(bytes.AsSpan(12), Pose);
        PoseBinary.WriteVec3(bytes.AsSpan(48), LinearVelocity);
        PoseBinary.WriteVec3(bytes.AsSpan(60), AngularVelocity);
        bytes[72] = Battery;
        bytes[73] = Connected ? (byte)1 : (byte)0;
        bytes[74] = Enabled ? (byte)1 : (byte)0;
        return bytes;
    }

    public static TrackerPose Decode(ReadOnlySpan<byte> bytes)
    {
        PoseBinary.ExpectLength(bytes.Length, PoseBinary.TrackerPoseSize);
        return new TrackerPose(
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[0..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[4..]),
            PoseBinary.ReadAt(bytes, 12),
            PoseBinary.ReadVec3(bytes[48..]),
            PoseBinary.ReadVec3(bytes[60..]),
            bytes[72],
            bytes[73] != 0,
            bytes[74] != 0);
    }
}

/// <summary>A tracker pose in the backend's native frame.</summary>
public readonly record struct BackendTrackerPose(
    uint BackendTrackerId,
    long TimeNs,
    Pose Pose,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    byte Battery,
    bool Connected,
    bool Enabled)
{
    public byte[] Encode()
    {
        var bytes = new byte[PoseBinary.BackendTrackerPoseSize];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), BackendTrackerId);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), TimeNs);
        PoseBinary.Write(bytes.AsSpan(16), Pose);
        PoseBinary.WriteVec3(bytes.AsSpan(52), LinearVelocity);
        PoseBinary.WriteVec3(bytes.AsSpan(64), AngularVelocity);
        bytes[76] = Battery;
        bytes[77] = Connected ? (byte)1 : (byte)0;
        bytes[78] = Enabled ? (byte)1 : (byte)0;
        return bytes;
    }

    public static BackendTrackerPose Decode(ReadOnlySpan<byte> bytes)
    {
        PoseBinary.ExpectLength(bytes.Length, PoseBinary.BackendTrackerPoseSize);
        return new BackendTrackerPose(
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[0..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]),
            PoseBinary.ReadAt(bytes, 16),
            PoseBinary.ReadVec3(bytes[52..]),
            PoseBinary.ReadVec3(bytes[64..]),
            bytes[76],
            bytes[77] != 0,
            bytes[78] != 0);
    }
}

/// <summary>HMD and controller poses used for calibration.</summary>
public readonly record struct ReferenceFrame(
    long TimeNs,
    uint ReferenceSpace,
    uint Flags,
    Pose Hmd,
    Pose Left,
    Pose Right)
{
    public byte[] Encode()
    {
        var bytes = new byte[PoseBinary.ReferenceFrameSize];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0), TimeNs);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), ReferenceSpace);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12), Flags);
        PoseBinary.Write(bytes.AsSpan(16), Hmd);
        PoseBinary.Write(bytes.AsSpan(52), Left);
        PoseBinary.Write(bytes.AsSpan(88), Right);
        return bytes;
    }

    public static ReferenceFrame Decode(ReadOnlySpan<byte> bytes)
    {
        PoseBinary.ExpectLength(bytes.Length, PoseBinary.ReferenceFrameSize);
        return new ReferenceFrame(
            BinaryPrimitives.ReadInt64LittleEndian(bytes[0..]),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]),
            PoseBinary.ReadAt(bytes, 16),
            PoseBinary.ReadAt(bytes, 52),
            PoseBinary.ReadAt(bytes, 88));
    }
}
