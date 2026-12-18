using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.Vut;

/// <summary>
/// Translates VIVE Ultimate Tracker SDK callbacks into Tracker Hub backend
/// messages. This is a port of the C++ vut_source.
/// </summary>
internal sealed class VutSource
{
    private const int ClockMonotonic = 1;
    private const long TenSecondsNs = 10_000_000_000L;
    private const byte StateReady = 8;
    private const uint FlagRotationOnly = 1u << 5;

    // Maps the SDK Isaac Sim axes (+X forward, +Y left, +Z up) to OpenXR
    // (+X right, +Y up, -Z forward).
    private static readonly (float X, float Y, float Z, float W) Basis = (-0.5f, 0.5f, 0.5f, 0.5f);

    private static readonly string[] StateNames =
    [
        "unpaired", "pairing", "paired", "connecting", "connected",
        "initialized", "syncing", "build_map", "ready",
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clockId, out Timespec time);

    private static long MonotonicNs()
    {
        ClockGetTime(ClockMonotonic, out var time);
        return time.Seconds * 1_000_000_000L + time.Nanoseconds;
    }

    private sealed class Slot
    {
        public string Serial = "";
        public string Name = "";
        public bool Added;
        public bool Connected;
        public byte LastState = 0xFF;
        public byte LastBattery = 0xFF;
        public byte LastFlags = 0xFF;
    }

    private readonly string _sourceId;
    private readonly Slot[] _trackers;
    private readonly object _lock = new();
    private VutBackendClient? _client;
    private int _stopRequested;
    private long _clockOffsetNs;
    private int _clockOffsetReady;
    private long _lastClockRefreshMs;

    public VutSource(string sourceId)
    {
        _sourceId = sourceId;
        _trackers = new Slot[VutNative.GetNumTrackers()];
        for (var i = 0; i < _trackers.Length; i++)
            _trackers[i] = new Slot();
    }

    public bool StopRequested => Volatile.Read(ref _stopRequested) != 0;

    public void SetClient(VutBackendClient client) => _client = client;

    public VutCallbacks CreateCallbacks() => new()
    {
        ServerStart = ServerStart,
        ServerStop = ServerStop,
        Add = Add,
        Update = Update,
        Click = Click,
        Remove = Remove,
        CommandResponse = CommandResponse,
    };

    // ------------------------------------------------------------ SDK events

    private void ServerStart()
    {
        VutLog.Info("VUT tracker server started");
    }

    private void ServerStop()
    {
        VutLog.Info("VUT tracker server stopped");
        Interlocked.Exchange(ref _stopRequested, 1);
    }

    private void Add(uint trackerId, string name)
    {
        if (trackerId >= _trackers.Length)
        {
            VutLog.Warn($"SDK added tracker with invalid id {trackerId}");
            return;
        }

        var serial = !string.IsNullOrEmpty(name) ? name : string.Create(CultureInfo.InvariantCulture, $"id-{trackerId}");
        lock (_lock)
        {
            var tracker = _trackers[trackerId];
            tracker.Serial = serial;
            tracker.Name = $"VIVE Ultimate Tracker {serial}";
            tracker.Added = true;
            tracker.Connected = true;
            tracker.LastState = 0xFF;
            tracker.LastBattery = 0xFF;
        }

        VutLog.Info($"tracker {trackerId} added: {serial}");
        SendAdded(trackerId);
    }

    private void Update(VutTrackerData data)
    {
        if (data.Id >= _trackers.Length)
            return;

        if (Volatile.Read(ref _clockOffsetReady) == 0 || MonotonicClock.NowMs() - _lastClockRefreshMs > 10_000)
            RefreshClockOffset();

        var addedNow = false;
        var stateChanged = false;
        bool connected;

        lock (_lock)
        {
            var tracker = _trackers[data.Id];
            if (!tracker.Added)
            {
                tracker.Serial = string.Create(CultureInfo.InvariantCulture, $"id-{data.Id}");
                tracker.Name = $"VIVE Ultimate Tracker {tracker.Serial}";
                tracker.Added = true;
                tracker.Connected = true;
                addedNow = true;
            }

            connected = data.State >= 4;
            if (connected != tracker.Connected || data.State != tracker.LastState || data.Battery != tracker.LastBattery)
            {
                tracker.Connected = connected;
                tracker.LastState = data.State;
                tracker.LastBattery = data.Battery;
                stateChanged = true;
            }

            tracker.LastFlags = (byte)data.Flags;
        }

        if (addedNow)
            SendAdded(data.Id);
        if (stateChanged)
            SendState(data.Id);

        SendPose(data);
    }

    private void Click(uint trackerId, int buttonId, int clicks)
    {
        VutLog.Info($"tracker {trackerId} button {buttonId} clicks {clicks}");
    }

    private void Remove(uint trackerId)
    {
        if (trackerId >= _trackers.Length)
            return;

        lock (_lock)
        {
            var tracker = _trackers[trackerId];
            tracker.Connected = false;
            tracker.Added = false;
            tracker.LastState = 0xFF;
        }

        _client?.SendTrackerRemoved(new BackendTrackerRemoved { Source = _sourceId, BackendTrackerId = trackerId });
        VutLog.Info($"tracker {trackerId} removed");
    }

    private void CommandResponse(string command, string result, byte[] trackerStates, uint numTrackers)
    {
        VutLog.Info($"SDK command '{command}' -> '{result}'");

        var count = (int)Math.Min(numTrackers, (uint)_trackers.Length);
        for (var i = 0; i < count; i++)
        {
            var state = trackerStates[i];
            var changed = false;
            lock (_lock)
            {
                var tracker = _trackers[i];
                if (!tracker.Added)
                    continue;

                var connected = state >= 4;
                if (state != tracker.LastState || connected != tracker.Connected)
                {
                    tracker.LastState = state;
                    tracker.Connected = connected;
                    changed = true;
                }
            }

            if (changed)
                SendState((uint)i);
        }
    }

    // ------------------------------------------------------------ backend events

    public void BackendConnected()
    {
        VutLog.Info("Tracker Hub connected; resending tracker metadata");

        var added = new List<uint>();
        lock (_lock)
        {
            for (var i = 0; i < _trackers.Length; i++)
            {
                if (_trackers[i].Added)
                    added.Add((uint)i);
            }
        }

        foreach (var trackerId in added)
        {
            SendAdded(trackerId);
            SendState(trackerId);
        }
    }

    public void BackendDisconnected()
    {
        VutLog.Warn("Tracker Hub disconnected; keeping the SDK server running");
    }

    public void BackendControl(BackendControl control)
    {
        if (control.Source != _sourceId)
            return;

        if (control.BackendTrackerId >= (uint)_trackers.Length)
            return;

        var trackerId = control.BackendTrackerId;

        if (control.Enabled is { } enabled)
            VutLog.Info($"tracker {trackerId} logical enabled={enabled.ToString().ToLowerInvariant()}");

        if (control.Power is { } power)
        {
            if (power == "off")
                SendCommand($"PowerOff {trackerId}");
            else
                VutLog.Warn($"power '{power}' is not supported by the VUT SDK");
        }

        if (control.Pair == true)
            SendCommand($"Pairing {trackerId}");

        if (control.Identify is not null)
            SendCommand($"Echo {trackerId}");
    }

    // ------------------------------------------------------------ clock

    private void RefreshClockOffset()
    {
        var sdkUs = VutNative.GetTimestamp();
        if (sdkUs <= 0)
            return;

        Interlocked.Exchange(ref _clockOffsetNs, MonotonicNs() - sdkUs * 1_000);
        Volatile.Write(ref _clockOffsetReady, 1);
        _lastClockRefreshMs = MonotonicClock.NowMs();
    }

    private long ToMonotonicNs(long timestampUs)
    {
        var now = MonotonicNs();
        if (Volatile.Read(ref _clockOffsetReady) == 0)
            RefreshClockOffset();

        if (timestampUs < 0 || timestampUs > 9_000_000_000_000_000L)
            return now;

        var result = unchecked(timestampUs * 1_000 + Interlocked.Read(ref _clockOffsetNs));
        if (result < now - TenSecondsNs || result > now + 1_000_000_000L)
            return now;

        return result;
    }

    // ------------------------------------------------------------ sending

    private void SendAdded(uint trackerId)
    {
        Slot copy;
        lock (_lock)
        {
            if (trackerId >= _trackers.Length || !_trackers[trackerId].Added)
                return;
            var tracker = _trackers[trackerId];
            copy = new Slot { Serial = tracker.Serial, Name = tracker.Name };
        }

        _client?.SendTrackerAdded(new TrackerAdded
        {
            Source = _sourceId,
            BackendTrackerId = trackerId,
            Serial = copy.Serial,
            Name = copy.Name,
            Model = "VIVE Ultimate Tracker",
            Battery = null,
            Capabilities = ["battery", "power", "pair", "identify"],
        });
    }

    private void SendState(uint trackerId)
    {
        bool connected;
        byte lastState;
        byte lastBattery;
        lock (_lock)
        {
            if (trackerId >= _trackers.Length || !_trackers[trackerId].Added)
                return;
            var tracker = _trackers[trackerId];
            connected = tracker.Connected;
            lastState = tracker.LastState;
            lastBattery = tracker.LastBattery;
        }

        _client?.SendTrackerState(new BackendTrackerState
        {
            Source = _sourceId,
            BackendTrackerId = trackerId,
            Connected = connected,
            Battery = lastBattery == 0xFF ? null : lastBattery,
            State = lastState < StateNames.Length ? StateNames[lastState] : "unknown",
        });
    }

    private void SendPose(VutTrackerData data)
    {
        var client = _client;
        if (client is null)
            return;

        var sdkOrientation = Normalize((data.RotX, data.RotY, data.RotZ, data.RotW));
        var openXrOrientation = Normalize(Multiply(Multiply(Basis, sdkOrientation), Conjugate(Basis)));

        var rotationOnly = (data.Flags & FlagRotationOnly) != 0;
        var flags = PoseFlags.OrientationValid;
        if (!rotationOnly)
            flags |= PoseFlags.PositionValid | PoseFlags.LinearVelocityValid | PoseFlags.AngularVelocityValid;
        if (data.State == StateReady)
        {
            flags |= PoseFlags.OrientationTracked;
            if (!rotationOnly)
                flags |= PoseFlags.PositionTracked;
        }

        var pose = new Pose(
            new Vector3(-data.LocY, data.LocZ, -data.LocX),
            new Quaternion(openXrOrientation.X, openXrOrientation.Y, openXrOrientation.Z, openXrOrientation.W),
            flags);

        client.SendTrackerPose(new BackendTrackerPose(
            data.Id,
            ToMonotonicNs(data.TimestampUs),
            pose,
            new Vector3(-data.VelY, data.VelZ, -data.VelX),
            new Vector3(-data.AngVelY, data.AngVelZ, -data.AngVelX),
            data.Battery,
            Connected: true,
            Enabled: true));
    }

    private void SendCommand(string command)
    {
        VutLog.Info($"sending SDK command: {command}");
        if (!VutNative.SendCommand(command))
            VutLog.Warn($"SDK rejected command: {command}");
    }

    // ------------------------------------------------------------ quaternion helpers

    private static (float X, float Y, float Z, float W) Multiply((float X, float Y, float Z, float W) a, (float X, float Y, float Z, float W) b) => (
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    private static (float X, float Y, float Z, float W) Conjugate((float X, float Y, float Z, float W) value) => (-value.X, -value.Y, -value.Z, value.W);

    private static (float X, float Y, float Z, float W) Normalize((float X, float Y, float Z, float W) value)
    {
        var norm = MathF.Sqrt(value.X * value.X + value.Y * value.Y + value.Z * value.Z + value.W * value.W);
        if (!float.IsFinite(norm) || norm < 1e-6f)
            return (0.0f, 0.0f, 0.0f, 1.0f);
        return (value.X / norm, value.Y / norm, value.Z / norm, value.W / norm);
    }
}
