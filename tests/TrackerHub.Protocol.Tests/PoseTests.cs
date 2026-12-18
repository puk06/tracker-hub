using System.Numerics;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Protocol.Tests;

public class PoseTests
{
    private static Pose SamplePose() => new(
        new Vector3(1.0f, 2.0f, 3.0f),
        new Quaternion(0.0f, 0.70710677f, 0.0f, 0.70710677f),
        PoseFlags.OrientationValid | PoseFlags.PositionValid | PoseFlags.OrientationTracked | PoseFlags.PositionTracked |
        PoseFlags.LinearVelocityValid | PoseFlags.AngularVelocityValid);

    [Fact]
    public void TrackerPoseRoundTrip()
    {
        var pose = new TrackerPose(
            3,
            123_456_789,
            SamplePose(),
            new Vector3(0.1f, 0.2f, 0.3f),
            new Vector3(0.4f, 0.5f, 0.6f),
            96,
            true,
            false);
        var bytes = pose.Encode();
        Assert.Equal(76, bytes.Length);
        Assert.Equal(pose, TrackerPose.Decode(bytes));
    }

    [Fact]
    public void BackendPoseRoundTrip()
    {
        var pose = new BackendTrackerPose(
            42,
            987_654_321,
            SamplePose(),
            new Vector3(1.1f, 1.2f, 1.3f),
            new Vector3(1.4f, 1.5f, 1.6f),
            ReferenceConstants.BatteryUnknown,
            false,
            true);
        var bytes = pose.Encode();
        Assert.Equal(80, bytes.Length);
        Assert.Equal(pose, BackendTrackerPose.Decode(bytes));
    }

    [Fact]
    public void ReferenceFrameRoundTrip()
    {
        var frame = new ReferenceFrame(
            55,
            ReferenceConstants.ReferenceSpaceHmdOrigin,
            ReferenceConstants.ReferenceFlagHmd | ReferenceConstants.ReferenceFlagLeft | ReferenceConstants.ReferenceFlagRight,
            SamplePose(),
            SamplePose(),
            Pose.Identity);
        var bytes = frame.Encode();
        Assert.Equal(124, bytes.Length);
        Assert.Equal(frame, ReferenceFrame.Decode(bytes));
    }

    [Fact]
    public void RejectsShortPayload()
    {
        var bytes = new byte[75];
        Assert.Throws<BadLengthException>(() => TrackerPose.Decode(bytes));
    }

    [Fact]
    public void ValidityRequiresFlagsAndFiniteValues()
    {
        var pose = SamplePose();
        Assert.True(pose.IsValid);
        Assert.False((pose with { RelationFlags = 0 }).IsValid);
        Assert.False((pose with { Position = new Vector3(float.NaN, 0, 0), RelationFlags = PoseFlags.OrientationValid | PoseFlags.PositionValid }).IsValid);
        Assert.True((pose with { RelationFlags = PoseFlags.OrientationValid | PoseFlags.PositionValid }).IsValid);
    }

    [Fact]
    public void PoseLayoutMatchesSpecification()
    {
        var pose = new Pose(new Vector3(1, 2, 3), new Quaternion(0, 0, 0, 1), 0x0F);
        var bytes = new byte[36];
        pose.WriteTo(bytes);

        Assert.Equal(1.0f, BitConverter.ToSingle(bytes, 0));
        Assert.Equal(2.0f, BitConverter.ToSingle(bytes, 4));
        Assert.Equal(3.0f, BitConverter.ToSingle(bytes, 8));
        Assert.Equal(1.0f, BitConverter.ToSingle(bytes, 24));
        Assert.Equal(0x0Fu, BitConverter.ToUInt32(bytes, 28));
        Assert.Equal(0u, BitConverter.ToUInt32(bytes, 32));
        Assert.Equal(pose, Pose.ReadFrom(bytes));
    }
}
