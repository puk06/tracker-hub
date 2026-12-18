using System.Numerics;
using TrackerHub.Client;
using TrackerHub.Core;
using TrackerHub.Core.Calibration;
using TrackerHub.FakeBackend;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Core.Tests;

public class HubTests
{
    private sealed class TestHub : IAsyncDisposable
    {
        public required Config Config { get; init; }
        public required Hub Hub { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Task RunTask { get; init; }
        public required string Directory { get; init; }

        public static async Task<TestHub> StartAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "tracker-hub-hubtests-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var config = new Config
            {
                RuntimeDir = directory,
                ConsumerSocket = Path.Combine(directory, "consumer.sock"),
                BackendSocket = Path.Combine(directory, "backend.sock"),
                StatePath = Path.Combine(directory, "state.json"),
                CalibrationsPath = Path.Combine(directory, "calibrations.json"),
                LogLevel = "info",
                Backends = [],
            };
            var hub = new Hub(config);
            var cts = new CancellationTokenSource();
            var runTask = hub.RunUntilAsync(cts.Token);
            await hub.Listening.WaitAsync(TimeSpan.FromSeconds(5));
            return new TestHub { Config = config, Hub = hub, Cts = cts, RunTask = runTask, Directory = directory };
        }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            try
            {
                await RunTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Best effort shutdown.
            }

            Cts.Dispose();
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static SourceInfo TestSource(string id = "test:default") => new()
    {
        Id = id,
        Kind = "test",
        DisplayName = "Test Source",
        Capabilities = ["battery"],
    };

    private static async Task<T> ReadMatchingAsync<T>(Func<CancellationToken, ValueTask<Frame>> read, Func<Frame, T?> select, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(3));
        while (DateTime.UtcNow < deadline)
        {
            var frame = await read(CancellationToken.None).AsTask().WaitAsync(deadline - DateTime.UtcNow);
            if (select(frame) is { } result)
                return result;
        }

        throw new TimeoutException("expected frame did not arrive");
    }

    private static async Task<Frame> ReadFrameAsync(System.Threading.Channels.ChannelReader<Frame> reader, TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        return await reader.ReadAsync(timeoutCts.Token);
    }

    [Fact]
    public async Task BackendToConsumerPoseFlow()
    {
        await using var test = await TestHub.StartAsync();

        await using var consumer = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "test-consumer", "0.0.0", poses: true);
        Assert.Equal(0UL, consumer.Welcome.TrackerCount);
        Assert.Equal((ushort)0, consumer.Welcome.Slots);
        Assert.Empty(consumer.InitialTrackers.Trackers);
        Assert.Equal("tracker-hub", consumer.Welcome.Server);
        Assert.Equal(1, consumer.Welcome.Protocol);
        Assert.Equal(["battery", "calibration_status"], consumer.Welcome.Features);

        await using var backend = await BackendConnection.ConnectAsync(test.Config.BackendSocket, new BackendHello
        {
            Protocol = ProtocolRange.Current,
            Backend = "test-backend",
            BackendVersion = "0.0.0",
            Sources = [TestSource()],
        });

        // Another consumer that does not want poses.
        await using var quiet = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "quiet", "0.0.0", poses: false);

        await backend.SendTrackerAddedAsync(new TrackerAdded
        {
            Source = "test:default",
            BackendTrackerId = 7,
            Serial = "TEST1",
            Name = "Test Tracker",
            Model = "Test Model",
            Battery = 77,
            Capabilities = ["battery"],
        });

        var list = await ReadMatchingAsync(consumer.ReadFrameAsync, frame =>
            frame.Type == MessageType.TrackerList ? CborCodec.DecodeTrackerList(frame.Payload) : null);
        var tracker = Assert.Single(list.Trackers);
        Assert.Equal("test:default/TEST1", tracker.Id);
        Assert.Equal((ushort)0, tracker.Index);
        Assert.True(tracker.Connected);
        Assert.Equal("none", tracker.Role);
        Assert.Equal("test:default", tracker.Group);

        var pose = new BackendTrackerPose(
            7,
            123_456_789,
            new Pose(
                new Vector3(1.0f, 2.0f, 3.0f),
                Quaternion.Identity,
                PoseFlags.OrientationValid | PoseFlags.PositionValid | PoseFlags.OrientationTracked |
                PoseFlags.PositionTracked | PoseFlags.LinearVelocityValid | PoseFlags.AngularVelocityValid),
            new Vector3(0.1f, 0.2f, 0.3f),
            new Vector3(0.4f, 0.5f, 0.6f),
            77,
            true,
            true);
        await backend.SendPoseAsync(pose);

        var received = await ReadMatchingAsync(consumer.ReadFrameAsync, frame =>
            frame.Type == MessageType.TrackerPose ? TrackerPose.Decode(frame.Payload) : (TrackerPose?)null);
        Assert.Equal((ushort)0, received!.Value.TrackerIndex);
        Assert.Equal(123_456_789L, received.Value.TimeNs);
        Assert.Equal(new Vector3(1.0f, 2.0f, 3.0f), received.Value.Pose.Position);
        Assert.True(received.Value.Pose.IsValid);
        Assert.Equal((byte)77, received.Value.Battery);

        // The quiet consumer gets the list but no poses.
        var quietList = await ReadMatchingAsync(quiet.ReadFrameAsync, frame =>
            frame.Type == MessageType.TrackerList ? CborCodec.DecodeTrackerList(frame.Payload) : null);
        Assert.Single(quietList.Trackers);
        await backend.SendPoseAsync(pose with { TimeNs = 222_000_000 });

        // Trigger a broadcast both consumers receive; the quiet one must not
        // have a pose queued in front of it.
        await backend.SendTrackerAddedAsync(new TrackerAdded { Source = "test:default", BackendTrackerId = 8, Serial = "TEST2", Name = "Test 2" });
        var nextQuiet = await quiet.ReadFrameAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(MessageType.TrackerList, nextQuiet.Type);
    }

    [Fact]
    public async Task CalibrationThroughHub()
    {
        await using var test = await TestHub.StartAsync();

        await using var backend = await BackendConnection.ConnectAsync(test.Config.BackendSocket, new BackendHello
        {
            Protocol = ProtocolRange.Current,
            Backend = "calibration-test",
            BackendVersion = "0.0.0",
            Sources = [TestSource("cal:default")],
        });

        await backend.SendTrackerAddedAsync(new TrackerAdded
        {
            Source = "cal:default",
            BackendTrackerId = 1,
            Serial = "T",
            Name = "Calibration Tracker",
            Model = "Test",
            Battery = 90,
            Capabilities = ["battery"],
        });

        await using var consumer = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "calibration-test", "0.0.0", poses: true, features: ["reference_frames"]);
        var tracker = Assert.Single(consumer.InitialTrackers.Trackers);
        Assert.Equal("cal:default/T", tracker.Id);

        // Reader task: collect frames so the socket never blocks while feeding samples.
        var frames = System.Threading.Channels.Channel.CreateUnbounded<Frame>();
        var readerCts = new CancellationTokenSource();
        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (!readerCts.IsCancellationRequested)
                {
                    var frame = await consumer.ReadFrameAsync(readerCts.Token);
                    frames.Writer.TryWrite(frame);
                }
            }
            catch (Exception)
            {
                // Consumer closed at the end of the test.
            }
        });

        await consumer.SendCalibrateAsync(new Calibrate
        {
            Group = "cal:default",
            Tracker = "cal:default/T",
            Reference = "hmd",
            Mode = "one_shot",
            Samples = 200,
            Reset = true,
        });

        var truth = new Transform(new Vector3(0.4f, 1.2f, -0.3f), QuatMath.FromEulerXyz(0.3f, -0.15f, 0.25f));
        Transform Trajectory(int i)
        {
            var t = i * 0.05f;
            return new Transform(
                new Vector3(MathF.Sin(t * 0.5f) * 0.4f, 1.0f + t * 0.02f, MathF.Cos(t * 0.5f) * 0.4f),
                QuatMath.FromEulerXyz(t * 0.8f, t * 0.3f, t * 0.2f));
        }

        static Pose ToPose(Transform transform) =>
            transform.ToPose(PoseFlags.OrientationValid | PoseFlags.PositionValid | PoseFlags.OrientationTracked | PoseFlags.PositionTracked);

        var baseNs = Native.MonotonicNs();

        // Feed samples from a background task so the reader below can observe
        // the result even if some samples are paired late on a busy machine.
        using var feedCts = new CancellationTokenSource();
        var feedTask = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < 1200 && !feedCts.IsCancellationRequested; i++)
                {
                    var timeNs = baseNs + i * 10_000_000L;
                    var trackerTransform = Trajectory(i);
                    var referenceTransform = truth.Compose(trackerTransform);

                    await consumer.SendReferenceFrameAsync(new ReferenceFrame(
                        timeNs,
                        ReferenceConstants.ReferenceSpaceHmdOrigin,
                        ReferenceConstants.ReferenceFlagHmd,
                        ToPose(referenceTransform),
                        default,
                        default), feedCts.Token);

                    // Give the hub's consumer task time to store the reference
                    // frame before the backend pose is paired with it.
                    await Task.Delay(10, feedCts.Token);

                    await backend.SendPoseAsync(new BackendTrackerPose(
                        1,
                        timeNs,
                        ToPose(trackerTransform),
                        Vector3.Zero,
                        Vector3.Zero,
                        90,
                        true,
                        true), feedCts.Token);
                    await Task.Delay(2, feedCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Calibration finished; stop feeding.
            }
        });

        CalibrationStatus? calibrated = null;
        while (calibrated is null)
        {
            var frame = await ReadFrameAsync(frames.Reader, TimeSpan.FromSeconds(20));
            if (frame.Type == MessageType.CalibrationStatus)
            {
                var status = CborCodec.DecodeCalibrationStatus(frame.Payload);
                if (status.State != "calibrating")
                    calibrated = status;
            }
        }

        feedCts.Cancel();
        await feedTask;
        Assert.Equal("calibrated", calibrated.State);
        Assert.True(calibrated.DeviationM < 0.05f, $"{calibrated}");

        // Send a final pose and verify that the hub applies the calibration.
        var finalTime = baseNs + 100_000 * 10_000_000L;
        var finalTracker = Trajectory(37);
        await backend.SendPoseAsync(new BackendTrackerPose(
            1, finalTime, ToPose(finalTracker), Vector3.Zero, Vector3.Zero, 90, true, true));

        var expected = truth.Compose(finalTracker);
        TrackerPose? received = null;
        var poseDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < poseDeadline && received is null)
        {
            var frame = await ReadFrameAsync(frames.Reader, poseDeadline - DateTime.UtcNow);
            if (frame.Type == MessageType.TrackerPose)
            {
                var pose = TrackerPose.Decode(frame.Payload);
                if (pose.TimeNs == finalTime)
                    received = pose;
            }
        }

        Assert.NotNull(received);
        var (positionError, angleError) = Transform.FromPose(received!.Value.Pose).Deviation(expected);
        Assert.True(positionError < 0.05f, $"position error {positionError}");
        Assert.True(angleError < 2.0f, $"angle error {angleError}");

        readerCts.Cancel();
        await readerTask;
        readerCts.Dispose();
    }

    [Fact]
    public async Task ReferenceFramesAreEchoedToRequestingConsumers()
    {
        await using var test = await TestHub.StartAsync();
        await using var consumer = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "test", "0.0.0", poses: false, features: ["reference_frames"]);
        var frame = new ReferenceFrame(
            42,
            ReferenceConstants.ReferenceSpaceHmdOrigin,
            ReferenceConstants.ReferenceFlagHmd | ReferenceConstants.ReferenceFlagLeft,
            new Pose(new Vector3(0, 1.5f, 0), Quaternion.Identity, PoseFlags.DefaultValid),
            new Pose(new Vector3(0.3f, 1.0f, -0.2f), Quaternion.Identity, PoseFlags.DefaultValid),
            default);
        await consumer.SendReferenceFrameAsync(frame);

        var echo = await ReadMatchingAsync(consumer.ReadFrameAsync, f =>
            f.Type == MessageType.ReferenceFrame ? ReferenceFrame.Decode(f.Payload) : (ReferenceFrame?)null);
        Assert.Equal(42, echo!.Value.TimeNs);
        Assert.Equal(frame.Flags, echo.Value.Flags);
        Assert.Equal(frame.Hmd, echo.Value.Hmd);
        Assert.Equal(frame.Left, echo.Value.Left);
    }

    [Fact]
    public async Task ConsumersWithoutReferenceFeatureDoNotGetFrames()
    {
        await using var test = await TestHub.StartAsync();
        await using var backend = await BackendConnection.ConnectAsync(test.Config.BackendSocket, new BackendHello
        {
            Protocol = ProtocolRange.Current,
            Backend = "test-backend",
            BackendVersion = "0.0.0",
            Sources = [TestSource()],
        });
        await using var sender = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "sender", "0.0.0", poses: false, features: ["reference_frames"]);
        await using var plain = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "plain", "0.0.0", poses: false);
        var frame = new ReferenceFrame(7, 0, ReferenceConstants.ReferenceFlagHmd, Pose.Identity, default, default);
        await sender.SendReferenceFrameAsync(frame);
        await ReadMatchingAsync(sender.ReadFrameAsync, f => f.Type == MessageType.ReferenceFrame ? f : null);

        // Trigger a broadcast both consumers receive; the plain one must not
        // have a reference frame queued in front of it.
        await backend.SendTrackerAddedAsync(new TrackerAdded { Source = "test:default", BackendTrackerId = 1, Serial = "A", Name = "A" });
        var next = await plain.ReadFrameAsync();
        Assert.Equal(MessageType.TrackerList, next.Type);
    }

    [Fact]
    public async Task SetEnabledSuppressesPosesAndControlsBackend()
    {
        await using var test = await TestHub.StartAsync();
        await using var backend = await BackendConnection.ConnectAsync(test.Config.BackendSocket, new BackendHello
        {
            Protocol = ProtocolRange.Current,
            Backend = "test-backend",
            BackendVersion = "0.0.0",
            Sources = [TestSource()],
        });
        await backend.SendTrackerAddedAsync(new TrackerAdded
        {
            Source = "test:default",
            BackendTrackerId = 3,
            Serial = "A",
            Name = "Tracker A",
            Capabilities = ["battery", "power"],
        });
        await using var consumer = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "test", "0.0.0", poses: true);
        var id = consumer.InitialTrackers.Trackers[0].Id;

        // Unknown tracker produces an error.
        await consumer.SendSetRoleAsync("does-not-exist", "waist");
        var error = await ReadMatchingAsync(consumer.ReadFrameAsync, frame =>
            frame.Type == MessageType.Error ? CborCodec.DecodeErrorPayload(frame.Payload) : null);
        Assert.Equal("unknown_tracker", error.Code);
        Assert.Equal("unknown tracker does-not-exist", error.Message);
        Assert.False(error.Fatal);

        // Disable: state update to consumer, control message to backend.
        await consumer.SendSetEnabledAsync(id, false);
        var state = await ReadMatchingAsync(consumer.ReadFrameAsync, frame =>
            frame.Type == MessageType.TrackerState && CborCodec.DecodeTrackerStateUpdate(frame.Payload).Enabled == false
                ? CborCodec.DecodeTrackerStateUpdate(frame.Payload)
                : null);
        Assert.Equal(id, state.Id);
        Assert.False(state.Enabled);
        Assert.Equal("connected", state.State);

        var control = await ReadMatchingAsync(backend.ReadFrameAsync, frame =>
            frame.Type == MessageType.BackendControl ? CborCodec.DecodeBackendControl(frame.Payload) : null);
        Assert.Equal("test:default", control.Source);
        Assert.Equal(3u, control.BackendTrackerId);
        Assert.False(control.Enabled);
        Assert.Null(control.Power);

        // A pose from a disabled tracker is not forwarded.
        var validPose = new Pose(new Vector3(1, 2, 3), Quaternion.Identity, PoseFlags.DefaultValid);
        await backend.SendPoseAsync(new BackendTrackerPose(3, 10, validPose, Vector3.Zero, Vector3.Zero, 50, true, true));
        await Task.Delay(200);
        await consumer.SendPingAsync();
        var frame = await ReadMatchingAsync(consumer.ReadFrameAsync, f => f.Type == MessageType.Pong ? f : null);
        Assert.Equal(MessageType.Pong, frame.Type);
        Assert.Empty(frame.Payload);

        // Enable again, change the role and request power off.
        await consumer.SendSetEnabledAsync(id, true);
        await ReadMatchingAsync(backend.ReadFrameAsync, f => f.Type == MessageType.BackendControl ? f : null);
        await consumer.SendSetRoleAsync(id, "left_foot");
        var roleState = await ReadMatchingAsync(consumer.ReadFrameAsync, f =>
            f.Type == MessageType.TrackerState && CborCodec.DecodeTrackerStateUpdate(f.Payload).Role == "left_foot"
                ? CborCodec.DecodeTrackerStateUpdate(f.Payload)
                : null);
        Assert.Equal("left_foot", roleState.Role);

        await consumer.SendSetPowerAsync(id, "off");
        var powerControl = await ReadMatchingAsync(backend.ReadFrameAsync, f =>
            f.Type == MessageType.BackendControl ? CborCodec.DecodeBackendControl(f.Payload) : null);
        Assert.Equal("off", powerControl.Power);

        // After enabling, poses flow again and the persisted state survives.
        await backend.SendPoseAsync(new BackendTrackerPose(3, 11, validPose, Vector3.Zero, Vector3.Zero, 50, true, true));
        var poseFrame = await ReadMatchingAsync(consumer.ReadFrameAsync, f => f.Type == MessageType.TrackerPose ? TrackerPose.Decode(f.Payload) : (TrackerPose?)null);
        Assert.Equal(11L, poseFrame!.Value.TimeNs);

        var reloaded = StateStore.Load(test.Config.StatePath);
        Assert.Equal(new TrackerPrefs(true, "left_foot"), reloaded.Prefs(id));
    }

    [Fact]
    public async Task PowerWithoutBackendReportsNotSupported()
    {
        await using var test = await TestHub.StartAsync();
        await using var consumer = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "test", "0.0.0", poses: false);
        await consumer.SendSetPowerAsync("missing", "off");
        var error = await ReadMatchingAsync(consumer.ReadFrameAsync, f =>
            f.Type == MessageType.Error ? CborCodec.DecodeErrorPayload(f.Payload) : null);
        Assert.Equal("unknown_tracker", error.Code);
    }

    [Fact]
    public async Task RejectsBadHandshakes()
    {
        await using var test = await TestHub.StartAsync();

        // First frame must be hello.
        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(test.Config.ConsumerSocket));
            await using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            await FrameCodec.WriteFrameAsync(stream, MessageType.Ping, 0, ReadOnlyMemory<byte>.Empty);
            var frame = await FrameCodec.ReadFrameAsync(stream);
            Assert.Equal(MessageType.Error, frame.Type);
            var error = CborCodec.DecodeErrorPayload(frame.Payload);
            Assert.Equal("bad_payload", error.Code);
            Assert.True(error.Fatal);
            Assert.Equal("expected hello as the first frame", error.Message);
        }

        // Unsupported protocol range.
        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(test.Config.ConsumerSocket));
            await using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            var hello = new Hello
            {
                Protocol = new ProtocolRange(2, 2),
                Client = "future",
                ClientVersion = "1",
                Slots = 0,
            };
            await FrameCodec.WriteFrameAsync(stream, MessageType.Hello, 0, CborCodec.Encode(hello));
            var frame = await FrameCodec.ReadFrameAsync(stream);
            Assert.Equal(MessageType.Error, frame.Type);
            var error = CborCodec.DecodeErrorPayload(frame.Payload);
            Assert.Equal("unsupported_version", error.Code);
            Assert.Equal("client does not support protocol 1", error.Message);
        }

        // Backend hello with unsupported version.
        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(test.Config.BackendSocket));
            await using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            var hello = new BackendHello
            {
                Protocol = new ProtocolRange(2, 2),
                Backend = "future",
                BackendVersion = "1",
                Sources = [],
            };
            await FrameCodec.WriteFrameAsync(stream, MessageType.BackendHello, 0, CborCodec.Encode(hello));
            var frame = await FrameCodec.ReadFrameAsync(stream);
            Assert.Equal(MessageType.BackendError, frame.Type);
            var error = CborCodec.DecodeErrorPayload(frame.Payload);
            Assert.Equal("unsupported_version", error.Code);
            Assert.Equal("backend does not support protocol 1", error.Message);
        }

        // Wrong first frame on the backend socket.
        using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            await socket.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(test.Config.BackendSocket));
            await using var stream = new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            await FrameCodec.WriteFrameAsync(stream, MessageType.TrackerAdded, 0, ReadOnlyMemory<byte>.Empty);
            var frame = await FrameCodec.ReadFrameAsync(stream);
            Assert.Equal(MessageType.BackendError, frame.Type);
            var error = CborCodec.DecodeErrorPayload(frame.Payload);
            Assert.Equal("bad_payload", error.Code);
            Assert.Equal("expected backend_hello as the first frame", error.Message);
        }
    }

    [Fact]
    public async Task BackendDisconnectMarksTrackersDisconnected()
    {
        await using var test = await TestHub.StartAsync();
        var backend = await BackendConnection.ConnectAsync(test.Config.BackendSocket, new BackendHello
        {
            Protocol = ProtocolRange.Current,
            Backend = "test-backend",
            BackendVersion = "0.0.0",
            Sources = [TestSource()],
        });
        await backend.SendTrackerAddedAsync(new TrackerAdded { Source = "test:default", BackendTrackerId = 1, Serial = "A", Name = "A" });

        await using var consumer = await ConsumerConnection.ConnectAsync(test.Config.ConsumerSocket, "test", "0.0.0", poses: false);
        Assert.Single(consumer.InitialTrackers.Trackers);

        await backend.DisposeAsync();

        var state = await ReadMatchingAsync(consumer.ReadFrameAsync, f =>
            f.Type == MessageType.TrackerState && CborCodec.DecodeTrackerStateUpdate(f.Payload).Connected == false
                ? CborCodec.DecodeTrackerStateUpdate(f.Payload)
                : null);
        Assert.Equal("disconnected", state.State);
        Assert.False(state.Connected);
    }

    [Fact]
    public async Task FakeBackendWithHubClientRoundTrip()
    {
        await using var test = await TestHub.StartAsync();
        await using var client = new HubClient(test.Config.ConsumerSocket, "test-client", "0.0.0", poses: true);
        using var cts = new CancellationTokenSource();
        var runTask = client.RunAsync(cts.Token);

        var fakeCts = new CancellationTokenSource();
        var fakeTask = FakeBackendApp.RunAsync(new FakeBackendOptions
        {
            SocketPath = test.Config.BackendSocket,
            Trackers = 2,
            Rate = 100,
            Source = "fake:default",
        }, fakeCts.Token);

        // Wait for both fake trackers to appear.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        HubSnapshot snapshot;
        do
        {
            await Task.Delay(50);
            snapshot = client.Snapshot();
        } while ((!snapshot.Connected || snapshot.Trackers.Count < 2 || snapshot.Poses.Count < 2) && DateTime.UtcNow < deadline);

        Assert.True(snapshot.Connected);
        Assert.Equal(2, snapshot.Trackers.Count);
        Assert.Equal("fake:default/FAKE000", snapshot.Trackers[0].Id);
        Assert.Equal("fake:default/FAKE001", snapshot.Trackers[1].Id);
        Assert.Equal((byte)90, snapshot.Trackers[0].Battery);
        Assert.Equal((byte)85, snapshot.Trackers[1].Battery);
        Assert.True(snapshot.Poses.ContainsKey(snapshot.Trackers[0].Index));
        Assert.True(snapshot.Poses.ContainsKey(snapshot.Trackers[1].Index));

        // Commands flow through the client to the hub and back.
        client.SetRole(snapshot.Trackers[0].Id, "left_foot");
        client.SetEnabled(snapshot.Trackers[1].Id, false);
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        do
        {
            await Task.Delay(50);
            snapshot = client.Snapshot();
        } while ((snapshot.Trackers[0].Role != "left_foot" || snapshot.Trackers[1].Enabled) && DateTime.UtcNow < deadline);

        Assert.Equal("left_foot", snapshot.Trackers[0].Role);
        Assert.False(snapshot.Trackers[1].Enabled);

        fakeCts.Cancel();
        cts.Cancel();
        await Task.WhenAll(fakeTask, runTask).WaitAsync(TimeSpan.FromSeconds(10));
        fakeCts.Dispose();
    }

    [Fact]
    public async Task SupervisorStopsChildOnShutdown()
    {
        var supervisor = new BackendSupervisor(new BackendConfig("test", "/bin/sleep", ["30"], Restart: false), "/tmp/tracker-hub-test.sock");
        using var cts = new CancellationTokenSource();
        var task = supervisor.RunAsync(cts.Token);
        await Task.Delay(300);
        Assert.False(task.IsCompleted);

        cts.Cancel();
        await task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(task.IsCompletedSuccessfully);
    }
}
