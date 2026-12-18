using System.Numerics;
using System.Text.Json;
using TrackerHub.Core.Calibration;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Core.Tests;

public class CalibrationManagerTests : IDisposable
{
    private readonly string _dir;

    public CalibrationManagerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "tracker-hub-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    private string PathFor(string name) => Path.Combine(_dir, name);

    private static Transform Truth()
    {
        var rotation = QuatMath.FromEulerXyz(0.3f, -0.2f, 0.25f);
        return new Transform(new Vector3(0.4f, 1.1f, -0.3f), rotation);
    }

    private static Transform TrackerPoseTransform(int i)
    {
        var t = i * 0.05f;
        var rotation = QuatMath.FromEulerXyz(t * 0.8f, t * 0.3f, t * 0.2f);
        return new Transform(
            new Vector3(MathF.Sin(t * 0.5f) * 0.4f, 1.0f + t * 0.02f, MathF.Cos(t * 0.5f) * 0.4f),
            rotation);
    }

    private static Pose ToPose(Transform transform) =>
        transform.ToPose(PoseFlags.OrientationValid | PoseFlags.PositionValid | PoseFlags.OrientationTracked | PoseFlags.PositionTracked);

    private static async Task FeedAsync(CalibrationManager manager, int count, Transform truth, long timeOffset, ReferenceDevice referenceDevice = ReferenceDevice.Hmd)
    {
        for (var i = 0; i < count; i++)
        {
            var tracker = TrackerPoseTransform(i);
            var reference = truth.Compose(tracker);
            var timeNs = timeOffset + i * 10_000_000L;

            var frame = new ReferenceFrame(timeNs, 0, 0, default, default, default);
            if (referenceDevice == ReferenceDevice.Hmd)
                frame = frame with { Flags = ReferenceConstants.ReferenceFlagHmd, Hmd = ToPose(reference) };
            else if (referenceDevice == ReferenceDevice.LeftController)
                frame = frame with { Flags = ReferenceConstants.ReferenceFlagLeft, Left = ToPose(reference) };
            else
                frame = frame with { Flags = ReferenceConstants.ReferenceFlagRight, Right = ToPose(reference) };

            manager.OnReferenceFrame(frame);
            await manager.OnTrackerPoseAsync("test:default", "test:default/T", ToPose(tracker), timeNs);
        }
    }

    private static Calibrate Request(string mode = "one_shot", uint? samples = 200, bool reset = true, string reference = "hmd") => new()
    {
        Group = "test:default",
        Tracker = "test:default/T",
        Reference = reference,
        Mode = mode,
        Samples = samples,
        Reset = reset,
    };

    [Fact]
    public async Task OneShotCalibration()
    {
        var path = PathFor("calibrations.json");
        var manager = CalibrationManager.Load(path);

        var start = manager.Start(Request());
        Assert.Equal("calibrating", start.State);

        await FeedAsync(manager, 200, Truth(), 0);

        var status = manager.Status("test:default")!;
        Assert.Equal("calibrated", status.State);
        Assert.True(status.DeviationM < 0.05f, $"{status}");
        Assert.Equal(200u, status.Samples);
        Assert.Equal(200u, status.Required);
        Assert.Equal(1.0f, status.Progress);

        var applied = manager.ApplyPose("test:default", ToPose(TrackerPoseTransform(10)));
        var expected = Truth().Compose(TrackerPoseTransform(10));
        Assert.True(Transform.FromPose(applied).Deviation(expected).Position < 0.05f);

        // Persisted transform survives a reload.
        var reloaded = CalibrationManager.Load(path);
        var reloadedStatus = reloaded.Status("test:default")!;
        Assert.Equal("calibrated", reloadedStatus.State);
        Assert.True(reloadedStatus.DeviationM < 0.05f);

        var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1u, json.RootElement.GetProperty("version").GetUInt32());
        var group = json.RootElement.GetProperty("groups").GetProperty("test:default");
        Assert.Equal("one_shot", group.GetProperty("mode").GetString());
        Assert.Equal("calibrated", group.GetProperty("state").GetString());
        Assert.Equal("hmd", group.GetProperty("reference").GetString());
        Assert.Equal("test:default/T", group.GetProperty("calibration_tracker").GetString());
        Assert.Equal(3, group.GetProperty("transform").GetProperty("position").GetArrayLength());
        Assert.Equal(4, group.GetProperty("transform").GetProperty("orientation").GetArrayLength());
    }

    [Fact]
    public async Task OneShotWithLeftController()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));
        var start = manager.Start(Request(reference: "left_controller"));
        Assert.Equal("calibrating", start.State);

        await FeedAsync(manager, 200, Truth(), 0, ReferenceDevice.LeftController);

        var status = manager.Status("test:default")!;
        Assert.Equal("calibrated", status.State);
        Assert.True(status.DeviationM < 0.05f, $"{status}");

        var applied = manager.ApplyPose("test:default", ToPose(TrackerPoseTransform(10)));
        var expected = Truth().Compose(TrackerPoseTransform(10));
        Assert.True(Transform.FromPose(applied).Deviation(expected).Position < 0.05f);

        var json = JsonDocument.Parse(File.ReadAllText(PathFor("calibrations.json")));
        Assert.Equal("left_controller", json.RootElement.GetProperty("groups").GetProperty("test:default").GetProperty("reference").GetString());
    }

    [Fact]
    public async Task TranslationOnlyKeepsRotation()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));
        manager.Start(Request());
        await FeedAsync(manager, 200, Truth(), 0);

        // Move the reference point and refine only the offset.
        var moved = new Transform(new Vector3(0.6f, 1.0f, -0.2f), Truth().Orientation);
        var start = manager.Start(Request(mode: "translation_only", reset: false));
        Assert.Equal("calibrating", start.State);

        await FeedAsync(manager, 200, moved, 3_000_000_000L);

        var status = manager.Status("test:default")!;
        Assert.Equal("calibrated", status.State);
        Assert.Contains("rotation kept", status.Message);

        var transform = manager.GetTransform("test:default")!.Value;
        Assert.True(transform.PositionDistance(moved) < 0.01f);
        Assert.True(transform.AngleTo(moved) < 0.5f);
    }

    [Fact]
    public void DefaultSampleCountIs1500()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));
        var status = manager.Start(Request(samples: null));
        Assert.Equal("calibrating", status.State);
        Assert.Equal(1500u, status.Required);
    }

    [Fact]
    public async Task CancelPersistsStoppedMode()
    {
        var path = PathFor("calibrations.json");
        var manager = CalibrationManager.Load(path);
        manager.Start(Request());
        await FeedAsync(manager, 200, Truth(), 0);

        manager.Start(Request(mode: "continuous", samples: null, reset: false));
        var status = manager.Cancel("test:default");
        Assert.Equal("calibrated", status.State);
        Assert.Contains("cancelled", status.Message);

        var file = JsonDocument.Parse(File.ReadAllText(path));
        var group = file.RootElement.GetProperty("groups").GetProperty("test:default");
        Assert.Equal("none", group.GetProperty("mode").GetString());
        Assert.Equal("calibrated", group.GetProperty("state").GetString());
    }

    [Fact]
    public async Task ContinuousConvergesToReference()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));

        // Calibrate to a deliberately wrong transform first.
        var error = new Transform(
            new Vector3(0.2f, -0.1f, 0.15f),
            new Vector4(0.0f, 0.1f, 0.0f, 0.995f).ToQuaternion());
        var wrong = Truth().Compose(error);
        manager.Start(Request());
        await FeedAsync(manager, 200, wrong, 0);

        var initial = manager.GetTransform("test:default")!.Value;
        var initialError = initial.Deviation(Truth()).Position;

        var status = manager.Start(Request(mode: "continuous", samples: null, reset: false));
        Assert.Equal("calibrating", status.State);

        await FeedAsync(manager, 500, Truth(), 10_000_000_000L);

        var updated = manager.GetTransform("test:default")!.Value;
        Assert.True(updated.Deviation(Truth()).Position < initialError * 0.25f,
            $"continuous calibration did not converge: {initialError} -> {updated.Deviation(Truth()).Position}");
        var finalStatus = manager.Status("test:default")!;
        Assert.Contains("continuous calibration active", finalStatus.Message);
    }

    [Fact]
    public void ContinuousRequiresOneShot()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));
        var status = manager.Start(Request(mode: "continuous", samples: null, reset: false));
        Assert.Equal("failed", status.State);
    }

    [Fact]
    public void UnknownModeFails()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));
        var status = manager.Start(Request(mode: "warp", samples: null, reset: false));
        Assert.Equal("failed", status.State);
        Assert.Contains("unknown calibration mode 'warp'", status.Message);
    }

    [Fact]
    public async Task ReferenceDiscontinuityMarksCalibratedGroupsDegraded()
    {
        var manager = CalibrationManager.Load(PathFor("calibrations.json"));
        manager.Start(Request());
        await FeedAsync(manager, 200, Truth(), 0);

        // A large HMD jump shortly after the last frame.
        var lastTime = 199 * 10_000_000L;
        var jumped = Truth().Compose(new Transform(new Vector3(8.0f, 0.0f, 0.0f), Quaternion.Identity));
        var frame = new ReferenceFrame(lastTime + 10_000_000L, 0, ReferenceConstants.ReferenceFlagHmd, ToPose(jumped), default, default);
        var changed = manager.OnReferenceFrame(frame);

        var status = Assert.Single(changed);
        Assert.Equal("degraded", status.State);
        Assert.Contains("reference discontinuity", status.Message);
        Assert.Equal("degraded", manager.Status("test:default")!.State);
    }

    [Fact]
    public async Task ReloadConvertsInterruptedStates()
    {
        var path = PathFor("calibrations.json");
        await File.WriteAllTextAsync(path, """
            {
              "version": 1,
              "groups": {
                "a": {
                  "mode": "one_shot",
                  "state": "calibrating",
                  "reference": "hmd",
                  "calibration_tracker": "a/T",
                  "transform": { "position": [0.0, 0.0, 0.0], "orientation": [0.0, 0.0, 0.0, 1.0] },
                  "deviation_m": 0.0,
                  "deviation_deg": 0.0
                },
                "b": {
                  "mode": "one_shot",
                  "state": "failed",
                  "reference": "right_controller",
                  "calibration_tracker": "b/T",
                  "transform": { "position": [0.1, 0.2, 0.3], "orientation": [0.0, 0.0, 0.0, 1.0] },
                  "deviation_m": 0.0,
                  "deviation_deg": 0.0
                },
                "c": {
                  "mode": "one_shot",
                  "state": "failed",
                  "reference": "hmd",
                  "calibration_tracker": "c/T",
                  "transform": { "position": [0.0, 0.0, 0.0], "orientation": [0.0, 0.0, 0.0, 1.0] },
                  "deviation_m": 0.0,
                  "deviation_deg": 0.0
                }
              }
            }
            """);

        var manager = CalibrationManager.Load(path);
        Assert.Equal("uncalibrated", manager.Status("a")!.State);
        Assert.Equal("degraded", manager.Status("b")!.State);
        Assert.Equal("previous calibration loaded; last recalibration failed", manager.Status("b")!.Message);
        Assert.Equal("uncalibrated", manager.Status("c")!.State);
        Assert.Equal("", manager.Status("c")!.Message);
    }
}

internal static class QuaternionTestExtensions
{
    public static Quaternion ToQuaternion(this Vector4 value) => new(value.X, value.Y, value.Z, value.W);
}
