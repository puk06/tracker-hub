using System.Threading.Channels;
using TrackerHub.Protocol;

namespace TrackerHub.Client;

public static class MonotonicClock
{
    private static readonly long Start = System.Diagnostics.Stopwatch.GetTimestamp();
    private static readonly double TicksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Milliseconds since the process started (monotonic, for UI ages and timeouts).</summary>
    public static long NowMs() => (long)((System.Diagnostics.Stopwatch.GetTimestamp() - Start) * TicksToMs);

    /// <summary>Nanoseconds from a monotonic clock (equivalent to CLOCK_MONOTONIC for intervals).</summary>
    public static long NowNs() => (long)((System.Diagnostics.Stopwatch.GetTimestamp() - Start) * (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
}

public sealed record PoseSample(TrackerPose Pose, long ReceivedMs);

/// <summary>An immutable copy of the client's view of the Hub.</summary>
public sealed record HubSnapshot(
    bool Connected,
    Welcome? Welcome,
    string Message,
    IReadOnlyList<TrackerInfo> Trackers,
    IReadOnlyDictionary<ushort, PoseSample> Poses,
    IReadOnlyDictionary<string, CalibrationStatus> Calibrations,
    ReferenceFrame? Reference);

/// <summary>
/// Consumer client with automatic reconnection. Commands issued while
/// disconnected are dropped, mirroring the Rust GUI client.
/// </summary>
public sealed class HubClient : IAsyncDisposable
{
    private readonly string _socketPath;
    private readonly string _clientName;
    private readonly string _clientVersion;
    private readonly bool _poses;
    private readonly IReadOnlyList<string> _features;

    private readonly object _lock = new();
    private readonly Channel<(MessageType Type, byte[] Payload)> _commands = Channel.CreateUnbounded<(MessageType, byte[])>();

    private bool _connected;
    private Welcome? _welcome;
    private string _message;
    private List<TrackerInfo> _trackers = [];
    private Dictionary<ushort, PoseSample> _posesByIndex = [];
    private Dictionary<string, CalibrationStatus> _calibrations = [];
    private ReferenceFrame? _reference;

    public HubClient(string socketPath, string clientName, string clientVersion, bool poses = true, IReadOnlyList<string>? features = null)
    {
        _socketPath = socketPath;
        _clientName = clientName;
        _clientVersion = clientVersion;
        _poses = poses;
        _features = features ?? [];
        _message = $"connecting to {socketPath}";
    }

    public HubSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new HubSnapshot(
                _connected,
                _welcome,
                _message,
                _trackers.ToArray(),
                new Dictionary<ushort, PoseSample>(_posesByIndex),
                new Dictionary<string, CalibrationStatus>(_calibrations),
                _reference);
        }
    }

    public void SetEnabled(string id, bool enabled)
        => Enqueue(MessageType.SetEnabled, CborCodec.Encode(new SetEnabled { Id = id, Enabled = enabled }));

    public void SetRole(string id, string role)
        => Enqueue(MessageType.SetRole, CborCodec.Encode(new SetRole { Id = id, Role = role }));

    public void SetPower(string id, string power)
        => Enqueue(MessageType.SetPower, CborCodec.Encode(new SetPower { Id = id, Power = power }));

    public void Calibrate(Calibrate request)
        => Enqueue(MessageType.Calibrate, CborCodec.Encode(request));

    public void CancelCalibration(string group)
        => Enqueue(MessageType.CancelCalibration, CborCodec.Encode(new CancelCalibration { Group = group }));

    private void Enqueue(MessageType type, byte[] payload)
    {
        lock (_lock)
        {
            if (!_connected)
                return;
            _commands.Writer.TryWrite((type, payload));
        }
    }

    /// <summary>Runs the reconnect loop until cancelled.</summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await ConsumerConnection.ConnectAsync(
                    _socketPath, _clientName, _clientVersion, _poses, _features, ct).ConfigureAwait(false);

                lock (_lock)
                {
                    _connected = true;
                    _welcome = connection.Welcome;
                    _trackers = connection.InitialTrackers.Trackers.ToList();
                    _posesByIndex = [];
                    _calibrations = [];
                    _reference = null;
                    _message = "connected";
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var writerTask = WriteLoopAsync(connection, linked.Token);
                try
                {
                    await ReadLoopAsync(connection, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The writer failed and cancelled the read loop.
                }
                catch (OperationCanceledException)
                {
                    linked.Cancel();
                    await IgnoreCancellation(writerTask).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    linked.Cancel();
                    await IgnoreCancellation(writerTask).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    _connected = false;
                    _posesByIndex = [];
                    _reference = null;
                    _message = $"cannot connect: {ex.Message}";
                }
            }

            // Commands issued while disconnected should not fire later.
            while (_commands.Reader.TryRead(out _)) { }

            lock (_lock)
            {
                _connected = false;
                _posesByIndex = [];
                _reference = null;
                if (string.IsNullOrEmpty(_message) || _message == "connected")
                    _message = "disconnected; retrying";
            }

            try
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task IgnoreCancellation(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The connection is going away; failures are expected here.
        }
    }

    private async Task WriteLoopAsync(ConsumerConnection connection, CancellationToken ct)
    {
        try
        {
            await foreach (var (type, payload) in _commands.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await connection.SendPayloadAsync(type, payload, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (_lock)
                    {
                        _message = $"send failed: {ex.Message}";
                    }

                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Connection closed.
        }
        catch (Exception)
        {
            // Write failure: go back to the reconnect loop.
        }
    }

    private async Task ReadLoopAsync(ConsumerConnection connection, CancellationToken ct)
    {
        while (true)
        {
            Frame frame;
            try
            {
                frame = await connection.ReadFrameAsync(ct).ConfigureAwait(false);
            }
            catch (DisconnectedException)
            {
                return;
            }
            catch (ProtocolException ex)
            {
                lock (_lock)
                {
                    _connected = false;
                    _message = $"protocol error: {ex.Message}";
                }

                return;
            }

            Apply(frame);
        }
    }

    private void Apply(Frame frame)
    {
        try
        {
            if (frame.Type == MessageType.Welcome)
            {
                var welcome = CborCodec.DecodeWelcome(frame.Payload);
                lock (_lock) _welcome = welcome;
            }
            else if (frame.Type == MessageType.TrackerList)
            {
                var list = CborCodec.DecodeTrackerList(frame.Payload);
                lock (_lock)
                {
                    var indices = list.Trackers.Select(t => t.Index).ToHashSet();
                    foreach (var index in _posesByIndex.Keys.Where(i => !indices.Contains(i)).ToList())
                        _posesByIndex.Remove(index);
                    _trackers = list.Trackers.ToList();
                }
            }
            else if (frame.Type == MessageType.TrackerState)
            {
                var update = CborCodec.DecodeTrackerStateUpdate(frame.Payload);
                lock (_lock)
                {
                    var position = _trackers.FindIndex(t => t.Index == update.Index);
                    if (position >= 0)
                    {
                        var tracker = _trackers[position];
                        if (update.Id is not null) tracker = tracker with { Id = update.Id };
                        if (update.Connected is not null) tracker = tracker with { Connected = update.Connected.Value };
                        if (update.Enabled is not null) tracker = tracker with { Enabled = update.Enabled.Value };
                        if (update.Battery is not null) tracker = tracker with { Battery = update.Battery };
                        if (update.Role is not null) tracker = tracker with { Role = update.Role };
                        _trackers[position] = tracker;
                    }
                }
            }
            else if (frame.Type == MessageType.TrackerRemoved)
            {
                var removed = CborCodec.DecodeTrackerRemoved(frame.Payload);
                lock (_lock)
                {
                    _trackers.RemoveAll(t => t.Index == removed.Index);
                    _posesByIndex.Remove(removed.Index);
                }
            }
            else if (frame.Type == MessageType.TrackerPose)
            {
                var pose = TrackerPose.Decode(frame.Payload);
                lock (_lock)
                {
                    _posesByIndex[pose.TrackerIndex] = new PoseSample(pose, MonotonicClock.NowMs());
                }
            }
            else if (frame.Type == MessageType.ReferenceFrame)
            {
                var reference = ReferenceFrame.Decode(frame.Payload);
                lock (_lock) _reference = reference;
            }
            else if (frame.Type == MessageType.CalibrationStatus)
            {
                var status = CborCodec.DecodeCalibrationStatus(frame.Payload);
                lock (_lock) _calibrations[status.Group] = status;
            }
            else if (frame.Type == MessageType.Error)
            {
                var error = CborCodec.DecodeErrorPayload(frame.Payload);
                lock (_lock) _message = $"{error.Code}: {error.Message}";
            }
        }
        catch (Exception ex) when (ex is ProtocolException or System.Formats.Cbor.CborContentException or InvalidOperationException)
        {
            // Ignore malformed frames, as the Rust GUI does.
        }
    }

    public ValueTask DisposeAsync()
    {
        _commands.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
