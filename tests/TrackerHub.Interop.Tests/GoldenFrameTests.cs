using System.Text.Json;
using TrackerHub.Core;
using TrackerHub.Core.Calibration;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Interop.Tests;

/// <summary>
/// Frames captured from the Rust tracker-hub 0.1.0 daemon (see golden/rust_frames.json).
/// These tests make sure the C# codec reads exactly what ciborium writes and
/// produces the same bytes back.
/// </summary>
public class GoldenFrameTests
{
    private sealed record GoldenFrame(string Label, string Socket, int Type, string TypeName, ulong Seq, string PayloadHex, JsonElement? Decoded);

    private static readonly Lazy<List<GoldenFrame>> Frames = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "golden", "rust_frames.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateArray().Select(element => new GoldenFrame(
            element.GetProperty("label").GetString()!,
            element.GetProperty("socket").GetString()!,
            element.GetProperty("type").GetInt32(),
            element.GetProperty("type_name").GetString()!,
            element.GetProperty("seq").GetUInt64(),
            element.GetProperty("payload_hex").GetString()!,
            element.TryGetProperty("decoded", out var decoded) ? decoded : null)).ToList();
    });

    public static TheoryData<string> CborLabels()
    {
        var data = new TheoryData<string>();
        foreach (var frame in Frames.Value.Where(frame => frame.Decoded is not null))
            data.Add(frame.Label);
        return data;
    }

    public static TheoryData<string> BinaryLabels()
    {
        var data = new TheoryData<string>();
        foreach (var frame in Frames.Value.Where(frame => frame.Decoded is null && frame.PayloadHex.Length > 0))
            data.Add(frame.Label);
        return data;
    }

    private static object DecodeCbor(string typeName, byte[] payload) => typeName switch
    {
        "hello" => CborCodec.DecodeHello(payload),
        "welcome" => CborCodec.DecodeWelcome(payload),
        "error" or "backend_error" => CborCodec.DecodeErrorPayload(payload),
        "tracker_list" => CborCodec.DecodeTrackerList(payload),
        "tracker_state" => CborCodec.DecodeTrackerStateUpdate(payload),
        "tracker_removed" => CborCodec.DecodeTrackerRemoved(payload),
        "set_enabled" => CborCodec.DecodeSetEnabled(payload),
        "set_power" => CborCodec.DecodeSetPower(payload),
        "set_role" => CborCodec.DecodeSetRole(payload),
        "calibrate" => CborCodec.DecodeCalibrate(payload),
        "cancel_calibration" => CborCodec.DecodeCancelCalibration(payload),
        "calibration_status" => CborCodec.DecodeCalibrationStatus(payload),
        "backend_hello" => CborCodec.DecodeBackendHello(payload),
        "backend_welcome" => CborCodec.DecodeBackendWelcome(payload),
        "source_info" => CborCodec.DecodeSourceInfo(payload),
        "tracker_added" => CborCodec.DecodeTrackerAdded(payload),
        "backend_tracker_state" => CborCodec.DecodeBackendTrackerState(payload),
        "backend_tracker_removed" => CborCodec.DecodeBackendTrackerRemoved(payload),
        "backend_control" => CborCodec.DecodeBackendControl(payload),
        _ => throw new InvalidOperationException($"no CBOR decoder for {typeName}"),
    };

    private static byte[] EncodeCbor(object value) => value switch
    {
        Hello v => CborCodec.Encode(v),
        Welcome v => CborCodec.Encode(v),
        ErrorPayload v => CborCodec.Encode(v),
        TrackerList v => CborCodec.Encode(v),
        TrackerStateUpdate v => CborCodec.Encode(v),
        TrackerRemoved v => CborCodec.Encode(v),
        SetEnabled v => CborCodec.Encode(v),
        SetPower v => CborCodec.Encode(v),
        SetRole v => CborCodec.Encode(v),
        Calibrate v => CborCodec.Encode(v),
        CancelCalibration v => CborCodec.Encode(v),
        CalibrationStatus v => CborCodec.Encode(v),
        BackendHello v => CborCodec.Encode(v),
        BackendWelcome v => CborCodec.Encode(v),
        SourceInfo v => CborCodec.Encode(v),
        TrackerAdded v => CborCodec.Encode(v),
        BackendTrackerState v => CborCodec.Encode(v),
        BackendTrackerRemoved v => CborCodec.Encode(v),
        BackendControl v => CborCodec.Encode(v),
        _ => throw new InvalidOperationException($"no CBOR encoder for {value.GetType().Name}"),
    };

    [Theory]
    [MemberData(nameof(CborLabels))]
    public void DecodesRustCborFramesAndEncodesIdentically(string label)
    {
        var frame = Frames.Value.Single(f => f.Label == label);
        var payload = Convert.FromHexString(frame.PayloadHex);

        var first = DecodeCbor(frame.TypeName, payload);
        var reencoded = EncodeCbor(first);
        var second = DecodeCbor(frame.TypeName, reencoded);

        var firstJson = JsonSerializer.Serialize(first);
        var secondJson = JsonSerializer.Serialize(second);
        Assert.Equal(firstJson, secondJson);

        // ciborium and CborWriter agree on field order and preferred encodings,
        // so the C# encoder should reproduce the Rust bytes exactly.
        Assert.Equal(frame.PayloadHex, Convert.ToHexString(reencoded).ToLowerInvariant());
    }

    [Fact]
    public void DecodesRustBinaryPoses()
    {
        var poseFrame = Frames.Value.Single(f => f.Label == "tracker_pose");
        var pose = TrackerPose.Decode(Convert.FromHexString(poseFrame.PayloadHex));
        Assert.Equal((ushort)0, pose.TrackerIndex);
        Assert.Equal(123_456_789L, pose.TimeNs);
        Assert.Equal(1.0f, pose.Pose.Position.X);
        Assert.Equal(2.0f, pose.Pose.Position.Y);
        Assert.Equal(3.0f, pose.Pose.Position.Z);
        Assert.Equal(1.0f, pose.Pose.Orientation.W);
        Assert.Equal(77, pose.Battery);
        Assert.True(pose.Connected);
        Assert.True(pose.Enabled);
        Assert.Equal(poseFrame.PayloadHex, Convert.ToHexString(pose.Encode()).ToLowerInvariant());

        var referenceFrame = Frames.Value.Single(f => f.Label == "reference_frame echoed");
        var reference = ReferenceFrame.Decode(Convert.FromHexString(referenceFrame.PayloadHex));
        Assert.Equal(1_000_000_000L, reference.TimeNs);
        Assert.Equal(7u, reference.Flags);
        Assert.Equal(0.5f, reference.Left.Position.X);
        Assert.Equal(-0.5f, reference.Right.Position.X);
        Assert.Equal(referenceFrame.PayloadHex, Convert.ToHexString(reference.Encode()).ToLowerInvariant());
    }

    [Fact]
    public void ReadsRustStateFile()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "golden", "rust_state.json");
        var store = StateStore.Load(path);
        var prefs = store.Prefs("test:default/TEST1");
        Assert.False(prefs.Enabled);
        Assert.Equal("left_foot", prefs.Role);
        Assert.Equal(TrackerPrefs.Default, store.Prefs("unknown"));
    }

    [Fact]
    public void ReadsRustCalibrationsFile()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "golden", "rust_calibrations.json");
        var manager = CalibrationManager.Load(path);
        var status = manager.Status("test:default");
        Assert.NotNull(status);
        Assert.Equal("uncalibrated", status!.State);
        Assert.Equal("", status.Message);
        Assert.Equal("test:default", manager.Status("test:default")!.Group);
        Assert.Equal(Transform.Identity, manager.GetTransform("test:default"));
    }
}
