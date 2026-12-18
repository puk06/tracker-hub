using System.Numerics;
using TrackerHub.Core.Calibration;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Core.Tests;

public class TransformTests
{
    private static Pose SamplePose() => new(
        new Vector3(1.0f, 2.0f, 3.0f),
        Quaternion.Identity,
        PoseFlags.OrientationValid | PoseFlags.PositionValid);

    [Fact]
    public void IdentityIsNoop()
    {
        var pose = SamplePose();
        Assert.Equal(pose, Transform.Identity.ApplyPose(pose));
    }

    [Fact]
    public void TranslationIsApplied()
    {
        var transform = new Transform(new Vector3(1.0f, 0.0f, -1.0f), Quaternion.Identity);
        var result = transform.ApplyPose(SamplePose());
        Assert.Equal(new Vector3(2.0f, 2.0f, 2.0f), result.Position);
    }

    [Fact]
    public void RotationIsApplied()
    {
        var half = 1.0f / MathF.Sqrt(2.0f);
        var transform = new Transform(Vector3.Zero, new Quaternion(0.0f, half, 0.0f, half));
        var result = transform.ApplyPose(SamplePose());
        Assert.Equal(3.0f, result.Position.X, 4);
        Assert.Equal(2.0f, result.Position.Y, 4);
        Assert.Equal(-1.0f, result.Position.Z, 4);
    }

    [Fact]
    public void ComposeAndInverseRoundTrip()
    {
        var transform = new Transform(
            new Vector3(1.0f, -2.0f, 3.0f),
            new Quaternion(0.0f, 0.70710677f, 0.0f, 0.70710677f));
        var identity = transform.Compose(transform.Inverse());
        Assert.True(identity.PositionDistance(Transform.Identity) < 1e-5f);
        Assert.True(identity.AngleTo(Transform.Identity) < 1e-5f);
    }

    [Fact]
    public void SlerpReachesEndpoints()
    {
        var a = Transform.Identity;
        var b = new Transform(
            new Vector3(1.0f, 2.0f, 3.0f),
            new Quaternion(0.0f, 0.70710677f, 0.0f, 0.70710677f));
        Assert.True(a.Slerp(b, 0.0f).Deviation(a).Position < 1e-5f);
        Assert.True(a.Slerp(b, 1.0f).Deviation(b).Position < 1e-5f);
        var mid = a.Slerp(b, 0.5f);
        Assert.True(mid.Deviation(a).AngleDegrees > 5.0f);
        Assert.True(mid.Deviation(b).AngleDegrees > 5.0f);
    }

    [Fact]
    public void AngleToIsSymmetricAndIgnoresSign()
    {
        var q = Quaternion.Normalize(new Quaternion(0.2f, -0.3f, 0.4f, 0.8f));
        var a = new Transform(Vector3.Zero, q);
        var negated = new Transform(Vector3.Zero, new Quaternion(-q.X, -q.Y, -q.Z, -q.W));
        Assert.True(a.AngleTo(negated) < 1e-4f);
        Assert.True(Transform.Identity.AngleTo(a) > 0.5f);
    }
}
