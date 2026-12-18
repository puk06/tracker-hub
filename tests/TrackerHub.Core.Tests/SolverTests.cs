using System.Numerics;
using TrackerHub.Core.Calibration;
using Xunit;

namespace TrackerHub.Core.Tests;

public class SolverTests
{
    private static Transform Trajectory(int i)
    {
        var t = i * 0.05f;
        var rotation = QuatMath.FromEulerXyz(t * 0.9f, t * 0.4f, t * 0.2f);
        return new Transform(
            new Vector3(MathF.Sin(t * 0.6f) * 0.5f, 1.0f + t * 0.03f, MathF.Cos(t * 0.6f) * 0.5f),
            rotation);
    }

    private static Transform Truth()
    {
        var rotation = QuatMath.FromEulerXyz(0.4f, -0.2f, 0.3f);
        return new Transform(new Vector3(0.5f, 1.2f, -0.4f), rotation);
    }

    private static List<CalibrationSample> Samples(int count, Transform error) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var tracker = Trajectory(i);
            return new CalibrationSample(error.Compose(tracker), tracker, i * 10_000_000L);
        }).ToList();

    [Fact]
    public void RecoversKnownTransform()
    {
        var result = Solver.Solve(Samples(200, Truth()));
        var (positionError, angleError) = result.Transform.Deviation(Truth());

        Assert.True(positionError < 0.05f, $"position error {positionError}");
        Assert.True(angleError < 2.0f, $"angle error {angleError}");
        Assert.True(result.DeviationM < 0.05f);
        Assert.True(result.DeviationDeg < 2.0f);
    }

    [Fact]
    public void TranslationOnlyKeepsRotation()
    {
        var truth = Truth();
        var samples = Samples(200, truth);
        var stale = new Transform(new Vector3(1.0f, -2.0f, 3.0f), truth.Orientation);

        var result = Solver.SolveTranslation(samples, stale);
        Assert.Equal(truth.Orientation, result.Transform.Orientation);
        Assert.True(result.Transform.PositionDistance(truth) < 1e-4f);
        Assert.True(result.DeviationM < 1e-4f);
    }

    [Fact]
    public void AbsorbsMountRotation()
    {
        var truth = Truth();
        var axis = Vector3.Normalize(Vector3.One);
        var mountQuat = Quaternion.CreateFromAxisAngle(axis, 120.0f * MathF.PI / 180.0f);
        var mount = new Transform(Vector3.Zero, mountQuat);
        var samples = Enumerable.Range(0, 200).Select(i =>
        {
            var tracker = Trajectory(i);
            return new CalibrationSample(truth.Compose(tracker).Compose(mount), tracker, i * 10_000_000L);
        }).ToList();

        var result = Solver.Solve(samples);
        Assert.True(result.Transform.PositionDistance(truth) < 0.05f);
        Assert.True(result.Transform.AngleTo(truth) < 2.0f);
        Assert.True(result.MountOffsetDeg > 100.0f, $"mount offset {result.MountOffsetDeg}");
        Assert.True(result.DeviationDeg < 5.0f, $"residual {result.DeviationDeg}");
    }

    [Fact]
    public void RejectsDegenerateMotion()
    {
        var tracker = Trajectory(0);
        var samples = Enumerable.Range(0, 100)
            .Select(i => new CalibrationSample(Truth().Compose(tracker), tracker, i * 10_000_000L))
            .ToList();

        var error = Assert.Throws<SolverException>(() => Solver.Solve(samples));
        Assert.Equal(SolverErrorKind.Degenerate, error.Kind);
    }

    [Fact]
    public void RejectsTooFewSamples()
    {
        var error = Assert.Throws<SolverException>(() => Solver.Solve(Samples(5, Truth())));
        Assert.Equal(SolverErrorKind.NotEnoughSamples, error.Kind);
    }

    [Fact]
    public void RejectsMismatchedReference()
    {
        // Reference and tracker do not move together.
        var samples = Enumerable.Range(0, 100)
            .Select(i => new CalibrationSample(Trajectory(i * 3 + 17), Trajectory(i), i * 10_000_000L))
            .ToList();

        var error = Assert.Throws<SolverException>(() => Solver.Solve(samples));
        Assert.Equal(SolverErrorKind.LargeDeviation, error.Kind);
    }

    [Fact]
    public void ContinuousUpdateReducesError()
    {
        var truth = Truth();
        var current = truth.Compose(new Transform(
            new Vector3(0.2f, -0.1f, 0.15f),
            Quaternion.Normalize(new Quaternion(0.0f, 0.1f, 0.0f, 0.995f))));
        var tracker = Trajectory(10);
        var reference = truth.Compose(tracker);

        var (updated, _, _) = Solver.ContinuousUpdate(current, reference, tracker, 0.2f);
        Assert.True(updated.Deviation(truth).Position < current.Deviation(truth).Position, "continuous update did not reduce the error");
    }
}
