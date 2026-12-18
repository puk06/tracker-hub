using System.Numerics;
using TrackerHub.Protocol;

namespace TrackerHub.Core.Calibration;

/// <summary>Quaternion helpers using the (x, y, z, w) convention shared by the protocol.</summary>
public static class QuatMath
{
    public static Quaternion Multiply(Quaternion a, Quaternion b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    public static Quaternion Conjugate(Quaternion q) => new(-q.X, -q.Y, -q.Z, q.W);

    public static Vector3 Rotate(Quaternion q, Vector3 v)
    {
        var u = new Vector3(q.X, q.Y, q.Z);
        var t = 2.0f * Vector3.Cross(u, v);
        return v + q.W * t + Vector3.Cross(u, t);
    }

    public static float Dot(Quaternion a, Quaternion b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

    public static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    public static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static Quaternion NormalizeOrIdentity(Quaternion q)
    {
        var lengthSquared = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (lengthSquared > 1e-6f && float.IsFinite(lengthSquared) && IsFinite(q))
            return Quaternion.Normalize(q);
        return Quaternion.Identity;
    }

    /// <summary>Angle between two orientations in radians, ignoring quaternion sign.</summary>
    public static float AngleBetween(Quaternion a, Quaternion b)
    {
        var dot = MathF.Abs(Dot(a, b));
        return 2.0f * MathF.Acos(Math.Clamp(dot, 0.0f, 1.0f));
    }

    /// <summary>Spherical interpolation along the shortest arc.</summary>
    public static Quaternion Slerp(Quaternion a, Quaternion b, float t)
    {
        t = Math.Clamp(t, 0.0f, 1.0f);
        var dot = Dot(a, b);
        if (dot < 0.0f)
        {
            b = new Quaternion(-b.X, -b.Y, -b.Z, -b.W);
            dot = -dot;
        }

        if (dot > 0.9995f)
        {
            var lerped = new Quaternion(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t,
                a.W + (b.W - a.W) * t);
            return NormalizeOrIdentity(lerped);
        }

        var theta = MathF.Acos(Math.Clamp(dot, -1.0f, 1.0f));
        var sinTheta = MathF.Sin(theta);
        var scaleA = MathF.Sin((1.0f - t) * theta) / sinTheta;
        var scaleB = MathF.Sin(t * theta) / sinTheta;
        return new Quaternion(
            a.X * scaleA + b.X * scaleB,
            a.Y * scaleA + b.Y * scaleB,
            a.Z * scaleA + b.Z * scaleB,
            a.W * scaleA + b.W * scaleB);
    }

    /// <summary>Rotation from XYZ Euler angles (used by synthetic tests).</summary>
    public static Quaternion FromEulerXyz(float x, float y, float z)
    {
        var qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, x);
        var qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, y);
        var qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, z);
        return Multiply(Multiply(qx, qy), qz);
    }
}

/// <summary>A rigid transform from a tracker group's native frame to the reference frame.</summary>
public readonly record struct Transform(Vector3 Position, Quaternion Orientation)
{
    public static Transform Identity => new(Vector3.Zero, Quaternion.Identity);

    public static Transform FromPose(Pose pose) => new(pose.Position, pose.Orientation);

    public Pose ToPose(uint relationFlags) => new(Position, Orientation, relationFlags);

    public Quaternion Quat() => QuatMath.NormalizeOrIdentity(Orientation);

    public Transform Compose(Transform other)
    {
        var q = QuatMath.Multiply(Quat(), other.Quat());
        var p = QuatMath.Rotate(Quat(), other.Position) + Position;
        return new Transform(p, q);
    }

    public Transform Inverse()
    {
        var q = QuatMath.Conjugate(Quat());
        var p = QuatMath.Rotate(q, -Position);
        return new Transform(p, q);
    }

    public Pose ApplyPose(Pose pose)
    {
        var q = Quat();
        var outQ = QuatMath.Multiply(q, pose.Orientation);
        var outP = QuatMath.Rotate(q, pose.Position) + Position;
        return new Pose(outP, outQ, pose.RelationFlags);
    }

    public Vector3 RotateVector(Vector3 value) => QuatMath.Rotate(Quat(), value);

    public Transform Slerp(Transform other, float t)
    {
        var clamped = Math.Clamp(t, 0.0f, 1.0f);
        var q = QuatMath.Slerp(Quat(), other.Quat(), clamped);
        var p = Vector3.Lerp(Position, other.Position, clamped);
        return new Transform(p, q);
    }

    public float AngleTo(Transform other) => MathF.Abs(QuatMath.AngleBetween(Quat(), other.Quat()));

    public float PositionDistance(Transform other) => Vector3.Distance(Position, other.Position);

    public (float Position, float AngleDegrees) Deviation(Transform other)
        => (PositionDistance(other), AngleTo(other) * (180.0f / MathF.PI));

    public bool IsFinite => QuatMath.IsFinite(Position) && QuatMath.IsFinite(Orientation);
}
