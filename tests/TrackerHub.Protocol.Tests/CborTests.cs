using System.Formats.Cbor;
using System.Numerics;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Protocol.Tests;

public class CborTests
{
    private sealed record AllMessages
    {
        public static IEnumerable<object[]> Values()
        {
            yield return
            [
                new Hello
                {
                    Protocol = ProtocolRange.Current,
                    Client = "wivrn",
                    ClientVersion = "26.12",
                    Slots = 8,
                    ReferenceSpace = "hmd_origin",
                    Clock = "monotonic",
                    Poses = true,
                    Features = ["battery"],
                },
                new Welcome
                {
                    Protocol = 1,
                    Server = "tracker-hub",
                    ServerVersion = "0.1.0",
                    SessionId = "abc-1",
                    Slots = 8,
                    TrackerCount = 3,
                    Features = ["battery", "calibration_status"],
                },
                new TrackerList
                {
                    Trackers =
                    [
                        new TrackerInfo
                        {
                            Index = 0,
                            Id = "vut:default/ABC123",
                            Source = "vut:default",
                            Name = "VIVE Ultimate Tracker ABC123",
                            Serial = "ABC123",
                            Model = "VIVE Ultimate Tracker",
                            Role = "left_foot",
                            Connected = true,
                            Enabled = true,
                            Battery = 96,
                            Capabilities = ["battery", "power"],
                            Group = "vut:default",
                        },
                    ],
                },
                new TrackerStateUpdate
                {
                    Index = 2,
                    Id = "fake:default/FAKE002",
                    Connected = false,
                    Enabled = true,
                    Battery = 80,
                    State = "disconnected",
                    Role = "waist",
                },
                new TrackerStateUpdate { Index = 1 },
                new TrackerRemoved { Index = 4, Id = "fake:default/FAKE004" },
                new SetEnabled { Id = "fake:default/FAKE000", Enabled = false },
                new SetPower { Id = "vut:default/ABC123", Power = "off" },
                new SetRole { Id = "vut:default/ABC123", Role = "left_foot" },
                new Calibrate
                {
                    Group = "vut:default",
                    Tracker = "vut:default/ABC123",
                    Reference = "left_controller",
                    Mode = "one_shot",
                    Samples = 200,
                    Reset = true,
                },
                new Calibrate { Group = "vut:default", Tracker = "vut:default/ABC123", Mode = "continuous" },
                new CancelCalibration { Group = "vut:default" },
                new CalibrationStatus
                {
                    Group = "vut:default",
                    State = "calibrating",
                    Progress = 0.25f,
                    Samples = 50,
                    Required = 200,
                    DeviationM = 0.0125f,
                    DeviationDeg = 1.5f,
                    Message = "Hold the calibration tracker and the reference device together and move slowly.",
                },
                new ErrorPayload { Code = "unknown_tracker", Message = "unknown tracker x", Fatal = false },
                new BackendHello
                {
                    Protocol = ProtocolRange.Current,
                    Backend = "tracker-hub-vut",
                    BackendVersion = "0.1.0",
                    Sources =
                    [
                        new SourceInfo
                        {
                            Id = "vut:default",
                            Kind = "vut",
                            DisplayName = "VIVE Ultimate Tracker",
                            Capabilities = ["battery", "power", "pair", "identify"],
                        },
                    ],
                },
                new BackendWelcome { Protocol = 1, SessionId = "abc-1" },
                new TrackerAdded
                {
                    Source = "vut:default",
                    BackendTrackerId = 3,
                    Serial = "ABC123",
                    Name = "VIVE Ultimate Tracker ABC123",
                    Model = "VIVE Ultimate Tracker",
                    Battery = null,
                    Capabilities = ["battery", "power", "pair", "identify"],
                },
                new BackendTrackerState
                {
                    Source = "vut:default",
                    BackendTrackerId = 3,
                    Connected = true,
                    Battery = 88,
                    State = "ready",
                },
                new BackendTrackerRemoved { Source = "vut:default", BackendTrackerId = 3 },
                new SourceInfo { Id = "vut:default", Kind = "vut", DisplayName = "VIVE Ultimate Tracker", SpaceFingerprint = "fp" },
                new BackendControl { Source = "vut:default", BackendTrackerId = 3, Enabled = false },
                new BackendControl { Source = "vut:default", BackendTrackerId = 3, Power = "off", Pair = true, Identify = 1500 },
            ];
        }

        public static T RoundTrip<T>(T value) where T : class => (T)(object)(value switch
        {
            Hello v => CborCodec.DecodeHello(CborCodec.Encode(v)),
            Welcome v => CborCodec.DecodeWelcome(CborCodec.Encode(v)),
            TrackerList v => CborCodec.DecodeTrackerList(CborCodec.Encode(v)),
            TrackerStateUpdate v => CborCodec.DecodeTrackerStateUpdate(CborCodec.Encode(v)),
            TrackerRemoved v => CborCodec.DecodeTrackerRemoved(CborCodec.Encode(v)),
            SetEnabled v => CborCodec.DecodeSetEnabled(CborCodec.Encode(v)),
            SetPower v => CborCodec.DecodeSetPower(CborCodec.Encode(v)),
            SetRole v => CborCodec.DecodeSetRole(CborCodec.Encode(v)),
            Calibrate v => CborCodec.DecodeCalibrate(CborCodec.Encode(v)),
            CancelCalibration v => CborCodec.DecodeCancelCalibration(CborCodec.Encode(v)),
            CalibrationStatus v => CborCodec.DecodeCalibrationStatus(CborCodec.Encode(v)),
            ErrorPayload v => CborCodec.DecodeErrorPayload(CborCodec.Encode(v)),
            SourceInfo v => CborCodec.DecodeSourceInfo(CborCodec.Encode(v)),
            BackendHello v => CborCodec.DecodeBackendHello(CborCodec.Encode(v)),
            BackendWelcome v => CborCodec.DecodeBackendWelcome(CborCodec.Encode(v)),
            TrackerAdded v => CborCodec.DecodeTrackerAdded(CborCodec.Encode(v)),
            BackendTrackerState v => CborCodec.DecodeBackendTrackerState(CborCodec.Encode(v)),
            BackendTrackerRemoved v => CborCodec.DecodeBackendTrackerRemoved(CborCodec.Encode(v)),
            BackendControl v => CborCodec.DecodeBackendControl(CborCodec.Encode(v)),
            _ => throw new InvalidOperationException(typeof(T).Name),
        });
    }

    public static TheoryData<int> Indices()
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < AllMessages.Values().Count(); i++)
            data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Indices))]
    public void RoundTripsAllMessages(int index)
    {
        var values = AllMessages.Values().ToList();
        var value = values[index][0];
        var decoded = typeof(AllMessages).GetMethod(nameof(AllMessages.RoundTrip))!.MakeGenericMethod(value.GetType()).Invoke(null, [value]);
        Assert.NotNull(decoded);

        // Compare through JSON to handle nested lists predictably.
        var expectedJson = System.Text.Json.JsonSerializer.Serialize(value);
        var actualJson = System.Text.Json.JsonSerializer.Serialize(decoded);
        Assert.Equal(expectedJson, actualJson);
    }

    [Fact]
    public void BackendControlOmitsAbsentFields()
    {
        var bytes = CborCodec.Encode(new BackendControl { Source = "vut:default", BackendTrackerId = 3, Enabled = false });
        var reader = new CborReader(bytes);
        Assert.Equal(3, reader.ReadStartMap());
        var keys = new List<string>();
        while (reader.PeekState() != CborReaderState.EndMap)
        {
            keys.Add(reader.ReadTextString()!);
            reader.SkipValue();
        }

        Assert.Equal(["source", "backend_tracker_id", "enabled"], keys);
    }

    [Fact]
    public void UnknownFieldsAreIgnoredAndDefaultsApplied()
    {
        var writer = new CborWriter();
        writer.WriteStartMap(3);
        writer.WriteTextString("min");
        writer.WriteInt32(1);
        writer.WriteTextString("max");
        writer.WriteInt32(1);
        writer.WriteTextString("a_field_from_the_future");
        writer.WriteTextString("ignored");
        writer.WriteEndMap();
        var rangeBytes = writer.Encode();

        // Nested in a hello, exercising defaults for every omitted field.
        var helloWriter = new CborWriter();
        helloWriter.WriteStartMap(6);
        helloWriter.WriteTextString("protocol");
        helloWriter.WriteEncodedValue(rangeBytes);
        helloWriter.WriteTextString("client");
        helloWriter.WriteTextString("future");
        helloWriter.WriteTextString("client_version");
        helloWriter.WriteTextString("9");
        helloWriter.WriteTextString("slots");
        helloWriter.WriteInt32(4);
        helloWriter.WriteTextString("unknown_map");
        helloWriter.WriteStartMap(1);
        helloWriter.WriteTextString("x");
        helloWriter.WriteInt32(5);
        helloWriter.WriteEndMap();
        helloWriter.WriteTextString("poses");
        helloWriter.WriteBoolean(false);
        helloWriter.WriteEndMap();

        var hello = CborCodec.DecodeHello(helloWriter.Encode());
        Assert.Equal(new ProtocolRange(1, 1), hello.Protocol);
        Assert.Equal("future", hello.Client);
        Assert.Equal("9", hello.ClientVersion);
        Assert.Equal((ushort)4, hello.Slots);
        Assert.Equal("hmd_origin", hello.ReferenceSpace);
        Assert.Equal("monotonic", hello.Clock);
        Assert.False(hello.Poses);
        Assert.Empty(hello.Features);
    }

    [Fact]
    public void TrackerInfoDefaultsMatchSerde()
    {
        var writer = new CborWriter();
        writer.WriteStartMap(6);
        writer.WriteTextString("index"); writer.WriteInt32(1);
        writer.WriteTextString("id"); writer.WriteTextString("a/b");
        writer.WriteTextString("source"); writer.WriteTextString("a");
        writer.WriteTextString("name"); writer.WriteTextString("B");
        writer.WriteTextString("connected"); writer.WriteBoolean(true);
        writer.WriteTextString("enabled"); writer.WriteBoolean(true);
        writer.WriteEndMap();

        var listWriter = new CborWriter();
        listWriter.WriteStartMap(1);
        listWriter.WriteTextString("trackers");
        listWriter.WriteStartArray(1);
        listWriter.WriteEncodedValue(writer.Encode());
        listWriter.WriteEndArray();
        listWriter.WriteEndMap();

        var list = CborCodec.DecodeTrackerList(listWriter.Encode());
        var tracker = Assert.Single(list.Trackers);
        Assert.Equal("none", tracker.Role);
        Assert.Equal("", tracker.Serial);
        Assert.Equal("", tracker.Model);
        Assert.Equal("", tracker.Group);
        Assert.Null(tracker.Battery);
        Assert.Empty(tracker.Capabilities);
    }

    [Fact]
    public void FloatDecodingAcceptsDoublePrecision()
    {
        var writer = new CborWriter();
        writer.WriteStartMap(8);
        writer.WriteTextString("group"); writer.WriteTextString("g");
        writer.WriteTextString("state"); writer.WriteTextString("calibrated");
        writer.WriteTextString("progress"); writer.WriteDouble(0.5);
        writer.WriteTextString("samples"); writer.WriteInt64(200);
        writer.WriteTextString("required"); writer.WriteInt64(200);
        writer.WriteTextString("deviation_m"); writer.WriteDouble(0.01);
        writer.WriteTextString("deviation_deg"); writer.WriteSingle(1.0f);
        writer.WriteTextString("message"); writer.WriteTextString("ok");
        writer.WriteEndMap();

        var status = CborCodec.DecodeCalibrationStatus(writer.Encode());
        Assert.Equal(0.5f, status.Progress);
        Assert.Equal(200u, status.Samples);
        Assert.Equal(0.01f, status.DeviationM);
    }

    [Fact]
    public void TrackerStateUpdateNullsStayNull()
    {
        var bytes = CborCodec.Encode(new TrackerStateUpdate { Index = 5, Connected = true });
        var update = CborCodec.DecodeTrackerStateUpdate(bytes);
        Assert.Equal((ushort)5, update.Index);
        Assert.True(update.Connected);
        Assert.Null(update.Enabled);
        Assert.Null(update.Battery);
        Assert.Null(update.State);
        Assert.Null(update.Id);
        Assert.Null(update.Role);
    }
}
