using System.Globalization;
using System.Numerics;
using MathNet.Numerics.LinearAlgebra;
using DVector = MathNet.Numerics.LinearAlgebra.Vector<double>;

namespace TrackerHub.Core.Calibration;

/// <summary>One paired sample: the reference device pose and the calibration tracker pose.</summary>
public sealed record CalibrationSample(Transform Reference, Transform Tracker, long TimeNs);

public readonly record struct SolveResult(Transform Transform, float DeviationM, float DeviationDeg, float MountOffsetDeg);

public enum SolverErrorKind
{
    NotEnoughSamples,
    Degenerate,
    InvalidTranslation,
    LargeDeviation,
}

public sealed class SolverException : Exception
{
    public SolverErrorKind Kind { get; }
    public float DeviationM { get; }
    public float DeviationDeg { get; }

    private SolverException(SolverErrorKind kind, string message, float deviationM = 0, float deviationDeg = 0)
        : base(message)
    {
        Kind = kind;
        DeviationM = deviationM;
        DeviationDeg = deviationDeg;
    }

    public static SolverException NotEnoughSamples() => new(SolverErrorKind.NotEnoughSamples, "not enough usable samples");

    public static SolverException Degenerate() => new(SolverErrorKind.Degenerate, "degenerate motion; move and rotate more");

    public static SolverException InvalidTranslation()
        => new(SolverErrorKind.InvalidTranslation, "calibration result is invalid: implausible translation");

    public static SolverException LargeDeviation(float deviationM, float deviationDeg) => new(
        SolverErrorKind.LargeDeviation,
        string.Create(CultureInfo.InvariantCulture,
            $"calibration result is invalid: RMS deviation {deviationM:F2} m / {deviationDeg:F1} deg; the reference device and tracker must move together"),
        deviationM,
        deviationDeg);
}

/// <summary>
/// One-shot calibration solver using the OpenVR-SpaceCalibrator / MoToC
/// sampled method. This is a double-precision port of the Rust solver.
/// </summary>
public static class Solver
{
    private sealed record PoseD(Matrix<double> Basis, DVector Origin);

    private sealed record DeltaRotSample(DVector A, DVector B);

    private static PoseD ToPoseD(Transform value)
    {
        var q = new QuatD(value.Orientation.X, value.Orientation.Y, value.Orientation.Z, value.Orientation.W);
        var rotation = q.Normalized();
        return new PoseD(rotation.ToBasis(), DVector.Build.DenseOfArray([value.Position.X, value.Position.Y, value.Position.Z]));
    }

    private static DeltaRotSample? CreateDelta((PoseD A, PoseD B) current, (PoseD A, PoseD B) previous)
    {
        var deltaA = current.A.Basis * previous.A.Basis.Transpose();
        var deltaB = current.B.Basis * previous.B.Basis.Transpose();
        var angleA = AngleFromMatrix(deltaA);
        var angleB = AngleFromMatrix(deltaB);
        var axisA = AxisFromMatrix(deltaA);
        var axisB = AxisFromMatrix(deltaB);

        if (angleA < 0.4 || angleB < 0.4 || axisA.L2Norm() < Math.Sqrt(0.1) || axisB.L2Norm() < Math.Sqrt(0.1))
            return null;

        return new DeltaRotSample(axisA.Normalize(2), axisB.Normalize(2));
    }

    private static DVector AxisFromMatrix(Matrix<double> m) => DVector.Build.DenseOfArray([
        m[2, 1] - m[1, 2],
        m[0, 2] - m[2, 0],
        m[1, 0] - m[0, 1],
    ]);

    private static double AngleFromMatrix(Matrix<double> m)
        => Math.Acos(Math.Clamp((m[0, 0] + m[1, 1] + m[2, 2] - 1.0) / 2.0, -1.0, 1.0));

    private static Matrix<double> CalibrateRotation(IReadOnlyList<(PoseD A, PoseD B)> samples)
    {
        var deltas = new List<DeltaRotSample>();
        for (var i = 0; i < samples.Count; i++)
        {
            for (var j = 0; j < i; j++)
            {
                var delta = CreateDelta(samples[i], samples[j]);
                if (delta is not null)
                    deltas.Add(delta);
            }
        }

        if (deltas.Count < 10)
            throw SolverException.Degenerate();

        var aCentroid = DVector.Build.Dense(3);
        var bCentroid = DVector.Build.Dense(3);
        foreach (var delta in deltas)
        {
            aCentroid += delta.A;
            bCentroid += delta.B;
        }

        var inverseLength = 1.0 / deltas.Count;
        aCentroid *= inverseLength;
        bCentroid *= inverseLength;

        var aPoints = Matrix<double>.Build.Dense(deltas.Count, 3);
        var bPoints = Matrix<double>.Build.Dense(deltas.Count, 3);
        for (var i = 0; i < deltas.Count; i++)
        {
            for (var axis = 0; axis < 3; axis++)
            {
                aPoints[i, axis] = deltas[i].A[axis] - aCentroid[axis];
                bPoints[i, axis] = deltas[i].B[axis] - bCentroid[axis];
            }
        }

        var crossCovariance = aPoints.Transpose() * bPoints;
        var svd = crossCovariance.Svd(computeVectors: true);
        var u = svd.U ?? throw SolverException.Degenerate();
        var vt = svd.VT ?? throw SolverException.Degenerate();
        var v = vt.Transpose();

        var correction = Matrix<double>.Build.DenseIdentity(3);
        if ((u * v.Transpose()).Determinant() < 0.0)
            correction[2, 2] = -1.0;

        // The Rust code returns (v * correction * u^T)^T.
        var rotation = (v * correction * u.Transpose()).Transpose();
        return rotation;
    }

    private static DVector CalibrateTranslation(IReadOnlyList<(PoseD A, PoseD B)> samples, Matrix<double> rotation)
    {
        var constantsList = new List<DVector>();
        var coefficientRows = new List<DVector>();

        var rotated = samples.Select(sample => (
            sample.A,
            B: new PoseD(rotation * sample.B.Basis, rotation * sample.B.Origin))).ToList();

        for (var i = 0; i < rotated.Count; i++)
        {
            var current = rotated[i];
            var rotAi = current.A.Basis.Transpose();
            var rotBi = current.B.Basis.Transpose();

            for (var j = 0; j < i; j++)
            {
                var previous = rotated[j];

                var rotAj = previous.A.Basis.Transpose();
                var deltaRotA = rotAj - rotAi;
                var constantA = rotAj * (previous.A.Origin - previous.B.Origin) - rotAi * (current.A.Origin - current.B.Origin);
                AddRows(constantsList, coefficientRows, constantA, deltaRotA);

                var rotBj = previous.B.Basis.Transpose();
                var deltaRotB = rotBj - rotBi;
                var constantB = rotBj * (previous.A.Origin - previous.B.Origin) - rotBi * (current.A.Origin - current.B.Origin);
                AddRows(constantsList, coefficientRows, constantB, deltaRotB);
            }
        }

        if (constantsList.Count == 0)
            throw SolverException.Degenerate();

        var constants = DVector.Build.DenseOfEnumerable(constantsList.Select(v => v[0]));
        var coefficients = Matrix<double>.Build.DenseOfRows(coefficientRows);

        // The Rust solver calls nalgebra's thin SVD least-squares solve on this
        // tall matrix. MathNet's SVD allocates a full m x m U matrix, which is
        // impractical here (about 60k rows), so solve the normal equations
        // with a 3x3 SVD pseudo-inverse instead.
        var normal = coefficients.Transpose() * coefficients;
        var rhs = coefficients.Transpose() * constants;
        var svd = normal.Svd(computeVectors: true);
        var singular = svd.S;
        var maxSingular = singular[0];
        if (!(maxSingular > 0.0) || !double.IsFinite(maxSingular))
            throw SolverException.Degenerate();

        var u = svd.U!;
        var v = svd.VT!.Transpose();
        var projected = u.Transpose() * rhs;
        var scaled = DVector.Build.Dense(3, 0.0);
        for (var i = 0; i < 3; i++)
        {
            if (singular[i] <= 1e-12 * maxSingular)
                throw SolverException.Degenerate();
            scaled[i] = projected[i] / singular[i];
        }

        var solution = v * scaled;
        if (solution.Enumerate().Any(value => !double.IsFinite(value)))
            throw SolverException.Degenerate();
        return DVector.Build.DenseOfArray([solution[0], solution[1], solution[2]]);
    }

    private static void AddRows(List<DVector> constants, List<DVector> coefficients, DVector constant, Matrix<double> deltaRotation)
    {
        for (var axis = 0; axis < 3; axis++)
        {
            constants.Add(DVector.Build.DenseOfArray([constant[axis]]));
            coefficients.Add(DVector.Build.DenseOfArray([deltaRotation[axis, 0], deltaRotation[axis, 1], deltaRotation[axis, 2]]));
        }
    }

    /// <summary>Solve a one-shot calibration.</summary>
    public static SolveResult Solve(IReadOnlyList<CalibrationSample> samples)
    {
        var usable = samples
            .Where(sample => sample.Reference.IsFinite && sample.Tracker.IsFinite)
            .Select(sample => (A: ToPoseD(sample.Reference), B: ToPoseD(sample.Tracker)))
            .ToList();

        if (usable.Count < 20)
            throw SolverException.NotEnoughSamples();

        var rotation = CalibrateRotation(usable);
        var translation = CalibrateTranslation(usable, rotation);

        if (!translation.Enumerate().All(double.IsFinite) || translation.L2Norm() > 100.0)
            throw SolverException.InvalidTranslation();

        var quaternion = QuatD.FromRotationMatrix(rotation);
        var transform = new Transform(
            new Vector3((float)translation[0], (float)translation[1], (float)translation[2]),
            new Quaternion((float)quaternion.X, (float)quaternion.Y, (float)quaternion.Z, (float)quaternion.W));

        var (deviationM, _) = Deviation(samples, transform);
        var (mountOffsetDeg, residualDeg) = OrientationFit(samples, rotation);
        if (deviationM > 1.0 || residualDeg > 60.0)
            throw SolverException.LargeDeviation(deviationM, residualDeg);

        return new SolveResult(transform, deviationM, residualDeg, mountOffsetDeg);
    }

    /// <summary>Update only the translation of an existing calibration, keeping its rotation.</summary>
    public static SolveResult SolveTranslation(IReadOnlyList<CalibrationSample> samples, Transform calibration)
    {
        var usable = samples.Where(sample => sample.Reference.IsFinite && sample.Tracker.IsFinite).ToList();
        if (usable.Count < 20)
            throw SolverException.NotEnoughSamples();

        var rotation = ToPoseD(calibration);
        var sum = DVector.Build.Dense(3);
        foreach (var sample in usable)
        {
            var trackerPosition = DVector.Build.DenseOfArray([sample.Tracker.Position.X, sample.Tracker.Position.Y, sample.Tracker.Position.Z]);
            var referencePosition = DVector.Build.DenseOfArray([sample.Reference.Position.X, sample.Reference.Position.Y, sample.Reference.Position.Z]);
            sum += referencePosition - rotation.Basis * trackerPosition;
        }

        var translation = sum / usable.Count;
        if (!translation.Enumerate().All(double.IsFinite) || translation.L2Norm() > 100.0)
            throw SolverException.InvalidTranslation();

        var transform = new Transform(
            new Vector3((float)translation[0], (float)translation[1], (float)translation[2]),
            calibration.Orientation);

        var (deviationM, _) = Deviation(samples, transform);
        if (deviationM > 0.25)
            throw SolverException.LargeDeviation(deviationM, 0.0f);

        return new SolveResult(transform, deviationM, 0.0f, 0.0f);
    }

    /// <summary>RMS position and orientation deviation of a transform against the samples.</summary>
    public static (float DeviationM, float DeviationDeg) Deviation(IReadOnlyList<CalibrationSample> samples, Transform transform)
    {
        if (samples.Count == 0)
            return (0.0f, 0.0f);

        var sumM = 0.0;
        var sumDeg = 0.0;
        foreach (var sample in samples)
        {
            var predicted = transform.Compose(sample.Tracker);
            var (positionError, angleError) = predicted.Deviation(sample.Reference);
            sumM += (double)positionError * positionError;
            sumDeg += (double)angleError * angleError;
        }

        var count = (double)samples.Count;
        return ((float)Math.Sqrt(sumM / count), (float)Math.Sqrt(sumDeg / count));
    }

    /// <summary>
    /// Estimate the constant body-frame rotation between the calibration tracker
    /// and the reference device, and the residual orientation error after
    /// removing it.
    /// </summary>
    private static (float MountOffsetDeg, float ResidualDeg) OrientationFit(IReadOnlyList<CalibrationSample> samples, Matrix<double> rotationMatrix)
    {
        var rotation = QuatD.FromRotationMatrix(rotationMatrix);
        var offsets = new List<QuatD>();
        foreach (var sample in samples)
        {
            if (!sample.Reference.IsFinite || !sample.Tracker.IsFinite)
                continue;
            var predicted = rotation * QuatD.FromOrientation(sample.Tracker.Orientation).Normalized();
            var observed = QuatD.FromOrientation(sample.Reference.Orientation).Normalized();
            offsets.Add(predicted.Conjugate() * observed);
        }

        if (offsets.Count == 0)
            return (0.0f, 0.0f);

        var first = offsets[0];
        var sum = new QuatD(0, 0, 0, 0);
        foreach (var offset in offsets)
        {
            var sign = (offset.X * first.X + offset.Y * first.Y + offset.Z * first.Z + offset.W * first.W) < 0.0 ? -1.0 : 1.0;
            sum += offset * sign;
        }

        var norm = Math.Sqrt(sum.X * sum.X + sum.Y * sum.Y + sum.Z * sum.Z + sum.W * sum.W);
        var mount = norm > 1e-9 && double.IsFinite(norm) ? sum * (1.0 / norm) : QuatD.Identity;

        var sumSquared = 0.0;
        var count = 0;
        foreach (var sample in samples)
        {
            if (!sample.Reference.IsFinite || !sample.Tracker.IsFinite)
                continue;
            var predicted = rotation * QuatD.FromOrientation(sample.Tracker.Orientation).Normalized() * mount;
            var observed = QuatD.FromOrientation(sample.Reference.Orientation).Normalized();
            var angle = observed.AngleTo(predicted);
            sumSquared += angle * angle;
            count++;
        }

        var residual = Math.Sqrt(sumSquared / Math.Max(count, 1));
        return ((float)(mount.AngleTo(QuatD.Identity) * 180.0 / Math.PI), (float)(residual * 180.0 / Math.PI));
    }

    /// <summary>Blend a continuous correction into the current transform.</summary>
    public static (Transform Transform, float DeviationM, float DeviationDeg) ContinuousUpdate(
        Transform current, Transform reference, Transform tracker, float alpha)
    {
        var predicted = current.Compose(tracker);
        var correction = reference.Compose(predicted.Inverse());
        var (deviationM, deviationDeg) = correction.Deviation(Transform.Identity);

        if (deviationM > 2.0f || deviationDeg > 90.0f)
            return (current, deviationM, deviationDeg);

        var small = correction.Slerp(Transform.Identity, 1.0f - Math.Clamp(alpha, 0.0f, 1.0f));
        return (small.Compose(current), deviationM, deviationDeg);
    }
}

/// <summary>Double-precision quaternion in (x, y, z, w) order.</summary>
internal readonly record struct QuatD(double X, double Y, double Z, double W)
{
    public static QuatD Identity => new(0, 0, 0, 1);

    public static QuatD FromOrientation(Quaternion q) => new(q.X, q.Y, q.Z, q.W);

    public QuatD Normalized()
    {
        var norm = Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
        return norm > 1e-9 && double.IsFinite(norm) ? this * (1.0 / norm) : Identity;
    }

    public QuatD Conjugate() => new(-X, -Y, -Z, W);

    public static QuatD operator *(QuatD a, QuatD b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    public static QuatD operator *(QuatD a, double scale) => new(a.X * scale, a.Y * scale, a.Z * scale, a.W * scale);

    public static QuatD operator +(QuatD a, QuatD b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W);

    public Matrix<double> ToBasis()
    {
        var xx = X * X;
        var yy = Y * Y;
        var zz = Z * Z;
        var xy = X * Y;
        var xz = X * Z;
        var yz = Y * Z;
        var wx = W * X;
        var wy = W * Y;
        var wz = W * Z;
        return Matrix<double>.Build.DenseOfArray(new[,]
        {
            { 1 - 2 * (yy + zz), 2 * (xy - wz), 2 * (xz + wy) },
            { 2 * (xy + wz), 1 - 2 * (xx + zz), 2 * (yz - wx) },
            { 2 * (xz - wy), 2 * (yz + wx), 1 - 2 * (xx + yy) },
        });
    }

    public static QuatD FromRotationMatrix(Matrix<double> m)
    {
        var m00 = m[0, 0];
        var m11 = m[1, 1];
        var m22 = m[2, 2];
        var trace = m00 + m11 + m22;
        QuatD q;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            q = new QuatD((m[2, 1] - m[1, 2]) / s, (m[0, 2] - m[2, 0]) / s, (m[1, 0] - m[0, 1]) / s, 0.25 * s);
        }
        else if (m00 > m11 && m00 > m22)
        {
            var s = Math.Sqrt(1.0 + m00 - m11 - m22) * 2.0;
            q = new QuatD(0.25 * s, (m[0, 1] + m[1, 0]) / s, (m[0, 2] + m[2, 0]) / s, (m[2, 1] - m[1, 2]) / s);
        }
        else if (m11 > m22)
        {
            var s = Math.Sqrt(1.0 + m11 - m00 - m22) * 2.0;
            q = new QuatD((m[0, 1] + m[1, 0]) / s, 0.25 * s, (m[1, 2] + m[2, 1]) / s, (m[0, 2] - m[2, 0]) / s);
        }
        else
        {
            var s = Math.Sqrt(1.0 + m22 - m00 - m11) * 2.0;
            q = new QuatD((m[0, 2] + m[2, 0]) / s, (m[1, 2] + m[2, 1]) / s, 0.25 * s, (m[1, 0] - m[0, 1]) / s);
        }

        return q.Normalized();
    }

    /// <summary>Rotation angle in radians of (predicted^-1 * observed) or similar relative rotation.</summary>
    public double AngleTo(QuatD other)
    {
        var dot = Math.Abs(X * other.X + Y * other.Y + Z * other.Z + W * other.W);
        return 2.0 * Math.Acos(Math.Clamp(dot, 0.0, 1.0));
    }
}
