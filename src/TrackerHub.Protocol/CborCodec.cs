using System.Formats.Cbor;

namespace TrackerHub.Protocol;

/// <summary>
/// CBOR control messages. Field names are the wire names (snake_case).
/// Decoders ignore unknown fields and apply the same defaults as the Rust
/// implementation for absent fields.
/// </summary>
public static class CborCodec
{
    // ---------------------------------------------------------------- encode

    public static byte[] Encode(Hello value) => CborWrite.Map(
        ("protocol", w => WriteProtocolRange(w, value.Protocol)),
        ("client", w => w.WriteTextString(value.Client)),
        ("client_version", w => w.WriteTextString(value.ClientVersion)),
        ("slots", w => w.WriteInt64(value.Slots)),
        ("reference_space", w => w.WriteTextString(value.ReferenceSpace)),
        ("clock", w => w.WriteTextString(value.Clock)),
        ("poses", w => w.WriteBoolean(value.Poses)),
        ("features", w => WriteStringList(w, value.Features)));

    public static byte[] Encode(Welcome value) => CborWrite.Map(
        ("protocol", w => w.WriteInt64(value.Protocol)),
        ("server", w => w.WriteTextString(value.Server)),
        ("server_version", w => w.WriteTextString(value.ServerVersion)),
        ("session_id", w => w.WriteTextString(value.SessionId)),
        ("slots", w => w.WriteInt64(value.Slots)),
        ("tracker_count", w => w.WriteInt64((long)value.TrackerCount)),
        ("features", w => WriteStringList(w, value.Features)));

    public static byte[] Encode(TrackerInfo value) => CborWrite.Map(
        ("index", w => w.WriteInt64(value.Index)),
        ("id", w => w.WriteTextString(value.Id)),
        ("source", w => w.WriteTextString(value.Source)),
        ("name", w => w.WriteTextString(value.Name)),
        ("serial", w => w.WriteTextString(value.Serial)),
        ("model", w => w.WriteTextString(value.Model)),
        ("role", w => w.WriteTextString(value.Role)),
        ("connected", w => w.WriteBoolean(value.Connected)),
        ("enabled", w => w.WriteBoolean(value.Enabled)),
        ("battery", w => WriteNullableU8(w, value.Battery)),
        ("capabilities", w => WriteStringList(w, value.Capabilities)),
        ("group", w => w.WriteTextString(value.Group)));

    public static byte[] Encode(TrackerList value) => CborWrite.Map(
        ("trackers", w => WriteList(w, value.Trackers, Encode)));

    public static byte[] Encode(TrackerStateUpdate value) => CborWrite.Map(
        ("index", w => w.WriteInt64(value.Index)),
        ("id", w => WriteNullableString(w, value.Id)),
        ("connected", w => WriteNullableBool(w, value.Connected)),
        ("enabled", w => WriteNullableBool(w, value.Enabled)),
        ("battery", w => WriteNullableU8(w, value.Battery)),
        ("state", w => WriteNullableString(w, value.State)),
        ("role", w => WriteNullableString(w, value.Role)));

    public static byte[] Encode(TrackerRemoved value) => CborWrite.Map(
        ("index", w => w.WriteInt64(value.Index)),
        ("id", w => w.WriteTextString(value.Id)));

    public static byte[] Encode(SetEnabled value) => CborWrite.Map(
        ("id", w => w.WriteTextString(value.Id)),
        ("enabled", w => w.WriteBoolean(value.Enabled)));

    public static byte[] Encode(SetPower value) => CborWrite.Map(
        ("id", w => w.WriteTextString(value.Id)),
        ("power", w => w.WriteTextString(value.Power)));

    public static byte[] Encode(SetRole value) => CborWrite.Map(
        ("id", w => w.WriteTextString(value.Id)),
        ("role", w => w.WriteTextString(value.Role)));

    public static byte[] Encode(Calibrate value) => CborWrite.Map(
        ("group", w => w.WriteTextString(value.Group)),
        ("tracker", w => w.WriteTextString(value.Tracker)),
        ("reference", w => w.WriteTextString(value.Reference)),
        ("mode", w => w.WriteTextString(value.Mode)),
        ("samples", w => WriteNullableU32(w, value.Samples)),
        ("reset", w => w.WriteBoolean(value.Reset)));

    public static byte[] Encode(CancelCalibration value) => CborWrite.Map(
        ("group", w => w.WriteTextString(value.Group)));

    public static byte[] Encode(CalibrationStatus value) => CborWrite.Map(
        ("group", w => w.WriteTextString(value.Group)),
        ("state", w => w.WriteTextString(value.State)),
        ("progress", w => w.WriteSingle(value.Progress)),
        ("samples", w => w.WriteInt64(value.Samples)),
        ("required", w => w.WriteInt64(value.Required)),
        ("deviation_m", w => w.WriteSingle(value.DeviationM)),
        ("deviation_deg", w => w.WriteSingle(value.DeviationDeg)),
        ("message", w => w.WriteTextString(value.Message)));

    public static byte[] Encode(ErrorPayload value) => CborWrite.Map(
        ("code", w => w.WriteTextString(value.Code)),
        ("message", w => w.WriteTextString(value.Message)),
        ("fatal", w => w.WriteBoolean(value.Fatal)));

    public static byte[] Encode(SourceInfo value) => CborWrite.Map(
        ("id", w => w.WriteTextString(value.Id)),
        ("kind", w => w.WriteTextString(value.Kind)),
        ("display_name", w => w.WriteTextString(value.DisplayName)),
        ("space_fingerprint", w => WriteNullableString(w, value.SpaceFingerprint)),
        ("capabilities", w => WriteStringList(w, value.Capabilities)));

    public static byte[] Encode(BackendHello value) => CborWrite.Map(
        ("protocol", w => WriteProtocolRange(w, value.Protocol)),
        ("backend", w => w.WriteTextString(value.Backend)),
        ("backend_version", w => w.WriteTextString(value.BackendVersion)),
        ("sources", w => WriteList(w, value.Sources, Encode)));

    public static byte[] Encode(BackendWelcome value) => CborWrite.Map(
        ("protocol", w => w.WriteInt64(value.Protocol)),
        ("session_id", w => w.WriteTextString(value.SessionId)));

    public static byte[] Encode(TrackerAdded value) => CborWrite.Map(
        ("source", w => w.WriteTextString(value.Source)),
        ("backend_tracker_id", w => w.WriteInt64(value.BackendTrackerId)),
        ("serial", w => WriteNullableString(w, value.Serial)),
        ("name", w => w.WriteTextString(value.Name)),
        ("model", w => WriteNullableString(w, value.Model)),
        ("battery", w => WriteNullableU8(w, value.Battery)),
        ("capabilities", w => WriteStringList(w, value.Capabilities)));

    public static byte[] Encode(BackendTrackerState value) => CborWrite.Map(
        ("source", w => w.WriteTextString(value.Source)),
        ("backend_tracker_id", w => w.WriteInt64(value.BackendTrackerId)),
        ("connected", w => w.WriteBoolean(value.Connected)),
        ("battery", w => WriteNullableU8(w, value.Battery)),
        ("state", w => WriteNullableString(w, value.State)));

    public static byte[] Encode(BackendTrackerRemoved value) => CborWrite.Map(
        ("source", w => w.WriteTextString(value.Source)),
        ("backend_tracker_id", w => w.WriteInt64(value.BackendTrackerId)));

    public static byte[] Encode(BackendControl value)
    {
        // Option fields are skipped when absent, matching serde(skip_serializing_if).
        var fields = new List<(string, Action<CborWriter>)>
        {
            ("source", w => w.WriteTextString(value.Source)),
            ("backend_tracker_id", w => w.WriteInt64(value.BackendTrackerId)),
        };
        if (value.Enabled is { } enabled)
            fields.Add(("enabled", w => w.WriteBoolean(enabled)));
        if (value.Power is { } power)
            fields.Add(("power", w => w.WriteTextString(power)));
        if (value.Pair is { } pair)
            fields.Add(("pair", w => w.WriteBoolean(pair)));
        if (value.Identify is { } identify)
            fields.Add(("identify", w => w.WriteInt64(identify)));
        return CborWrite.Map(fields.ToArray());
    }

    // ---------------------------------------------------------------- decode

    public static Hello DecodeHello(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var protocol = ProtocolRange.Current;
        var hasProtocol = false;
        var client = "";
        var hasClient = false;
        var clientVersion = "";
        var hasClientVersion = false;
        ushort slots = 0;
        var hasSlots = false;
        var referenceSpace = "hmd_origin";
        var clock = "monotonic";
        var poses = true;
        IReadOnlyList<string> features = [];

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "protocol": protocol = ReadProtocolRange(r); hasProtocol = true; break;
                case "client": client = r.ReadString(); hasClient = true; break;
                case "client_version": clientVersion = r.ReadString(); hasClientVersion = true; break;
                case "slots": slots = r.ReadUInt16(); hasSlots = true; break;
                case "reference_space": referenceSpace = r.ReadString(); break;
                case "clock": clock = r.ReadString(); break;
                case "poses": poses = r.ReadBool(); break;
                case "features": features = r.ReadStringList(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        Require(hasProtocol, "hello", "protocol");
        Require(hasClient, "hello", "client");
        Require(hasClientVersion, "hello", "client_version");
        Require(hasSlots, "hello", "slots");

        return new Hello
        {
            Protocol = protocol,
            Client = client,
            ClientVersion = clientVersion,
            Slots = slots,
            ReferenceSpace = referenceSpace,
            Clock = clock,
            Poses = poses,
            Features = features,
        };
    }

    public static Welcome DecodeWelcome(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var protocol = 0;
        var server = "";
        var serverVersion = "";
        var sessionId = "";
        ulong trackerCount = 0;
        ushort slots = 0;
        IReadOnlyList<string> features = [];
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "protocol": protocol = r.ReadInt32(); seen |= 1; break;
                case "server": server = r.ReadString(); seen |= 2; break;
                case "server_version": serverVersion = r.ReadString(); seen |= 4; break;
                case "session_id": sessionId = r.ReadString(); seen |= 8; break;
                case "slots": slots = r.ReadUInt16(); seen |= 16; break;
                case "tracker_count": trackerCount = r.ReadUInt64(); seen |= 32; break;
                case "features": features = r.ReadStringList(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 63)
            throw new CborProtocolException("welcome is missing required fields");

        return new Welcome
        {
            Protocol = protocol,
            Server = server,
            ServerVersion = serverVersion,
            SessionId = sessionId,
            Slots = slots,
            TrackerCount = trackerCount,
            Features = features,
        };
    }

    internal static TrackerInfo DecodeTrackerInfoValue(MapReader r)
    {
        ushort index = 0;
        var id = "";
        var source = "";
        var name = "";
        var serial = "";
        var model = "";
        var role = "none";
        var connected = false;
        var enabled = false;
        byte? battery = null;
        IReadOnlyList<string> capabilities = [];
        var group = "";
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "index": index = r.ReadUInt16(); seen |= 1; break;
                case "id": id = r.ReadString(); seen |= 2; break;
                case "source": source = r.ReadString(); seen |= 4; break;
                case "name": name = r.ReadString(); seen |= 8; break;
                case "serial": serial = r.ReadString(); break;
                case "model": model = r.ReadString(); break;
                case "role": role = r.ReadString(); break;
                case "connected": connected = r.ReadBool(); seen |= 16; break;
                case "enabled": enabled = r.ReadBool(); seen |= 32; break;
                case "battery": battery = r.ReadNullableU8(); break;
                case "capabilities": capabilities = r.ReadStringList(); break;
                case "group": group = r.ReadString(); break;
                default: r.Skip(); break;
            }
        }

        if (seen != 63)
            throw new CborProtocolException("tracker info is missing required fields");

        return new TrackerInfo
        {
            Index = index,
            Id = id,
            Source = source,
            Name = name,
            Serial = serial,
            Model = model,
            Role = role,
            Connected = connected,
            Enabled = enabled,
            Battery = battery,
            Capabilities = capabilities,
            Group = group,
        };
    }

    public static TrackerList DecodeTrackerList(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        IReadOnlyList<TrackerInfo> trackers = [];
        var hasTrackers = false;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "trackers": trackers = r.ReadList(DecodeTrackerInfoValue); hasTrackers = true; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        Require(hasTrackers, "tracker_list", "trackers");
        return new TrackerList { Trackers = trackers };
    }

    public static TrackerStateUpdate DecodeTrackerStateUpdate(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        ushort index = 0;
        var hasIndex = false;
        string? id = null;
        bool? connected = null;
        bool? enabled = null;
        byte? battery = null;
        string? state = null;
        string? role = null;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "index": index = r.ReadUInt16(); hasIndex = true; break;
                case "id": id = r.ReadNullableString(); break;
                case "connected": connected = r.ReadNullableBool(); break;
                case "enabled": enabled = r.ReadNullableBool(); break;
                case "battery": battery = r.ReadNullableU8(); break;
                case "state": state = r.ReadNullableString(); break;
                case "role": role = r.ReadNullableString(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        Require(hasIndex, "tracker_state", "index");
        return new TrackerStateUpdate
        {
            Index = index,
            Id = id,
            Connected = connected,
            Enabled = enabled,
            Battery = battery,
            State = state,
            Role = role,
        };
    }

    public static TrackerRemoved DecodeTrackerRemoved(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        ushort index = 0;
        var id = "";
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "index": index = r.ReadUInt16(); seen |= 1; break;
                case "id": id = r.ReadString(); seen |= 2; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("tracker_removed is missing required fields");
        return new TrackerRemoved { Index = index, Id = id };
    }

    public static SetEnabled DecodeSetEnabled(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var id = "";
        var enabled = false;
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "id": id = r.ReadString(); seen |= 1; break;
                case "enabled": enabled = r.ReadBool(); seen |= 2; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("set_enabled is missing required fields");
        return new SetEnabled { Id = id, Enabled = enabled };
    }

    public static SetPower DecodeSetPower(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var id = "";
        var power = "";
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "id": id = r.ReadString(); seen |= 1; break;
                case "power": power = r.ReadString(); seen |= 2; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("set_power is missing required fields");
        return new SetPower { Id = id, Power = power };
    }

    public static SetRole DecodeSetRole(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var id = "";
        var role = "";
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "id": id = r.ReadString(); seen |= 1; break;
                case "role": role = r.ReadString(); seen |= 2; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("set_role is missing required fields");
        return new SetRole { Id = id, Role = role };
    }

    public static Calibrate DecodeCalibrate(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var group = "";
        var tracker = "";
        var reference = "hmd";
        var mode = "";
        uint? samples = null;
        var reset = false;
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "group": group = r.ReadString(); seen |= 1; break;
                case "tracker": tracker = r.ReadString(); seen |= 2; break;
                case "reference": reference = r.ReadString(); break;
                case "mode": mode = r.ReadString(); seen |= 4; break;
                case "samples": samples = r.ReadNullableU32(); break;
                case "reset": reset = r.ReadBool(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 7)
            throw new CborProtocolException("calibrate is missing required fields");
        return new Calibrate
        {
            Group = group,
            Tracker = tracker,
            Reference = reference,
            Mode = mode,
            Samples = samples,
            Reset = reset,
        };
    }

    public static CancelCalibration DecodeCancelCalibration(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var group = "";
        var hasGroup = false;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "group": group = r.ReadString(); hasGroup = true; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        Require(hasGroup, "cancel_calibration", "group");
        return new CancelCalibration { Group = group };
    }

    public static CalibrationStatus DecodeCalibrationStatus(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var group = "";
        var state = "";
        var progress = 0f;
        uint samples = 0;
        uint required = 0;
        var deviationM = 0f;
        var deviationDeg = 0f;
        var message = "";

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "group": group = r.ReadString(); break;
                case "state": state = r.ReadString(); break;
                case "progress": progress = r.ReadFloat(); break;
                case "samples": samples = r.ReadUInt32(); break;
                case "required": required = r.ReadUInt32(); break;
                case "deviation_m": deviationM = r.ReadFloat(); break;
                case "deviation_deg": deviationDeg = r.ReadFloat(); break;
                case "message": message = r.ReadString(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        return new CalibrationStatus
        {
            Group = group,
            State = state,
            Progress = progress,
            Samples = samples,
            Required = required,
            DeviationM = deviationM,
            DeviationDeg = deviationDeg,
            Message = message,
        };
    }

    public static ErrorPayload DecodeErrorPayload(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var code = "";
        var message = "";
        var fatal = false;
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "code": code = r.ReadString(); seen |= 1; break;
                case "message": message = r.ReadString(); seen |= 2; break;
                case "fatal": fatal = r.ReadBool(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("error is missing required fields");
        return new ErrorPayload { Code = code, Message = message, Fatal = fatal };
    }

    internal static SourceInfo DecodeSourceInfoValue(MapReader r)
    {
        var id = "";
        var kind = "";
        var displayName = "";
        string? spaceFingerprint = null;
        IReadOnlyList<string> capabilities = [];
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "id": id = r.ReadString(); seen |= 1; break;
                case "kind": kind = r.ReadString(); seen |= 2; break;
                case "display_name": displayName = r.ReadString(); seen |= 4; break;
                case "space_fingerprint": spaceFingerprint = r.ReadNullableString(); break;
                case "capabilities": capabilities = r.ReadStringList(); break;
                default: r.Skip(); break;
            }
        }

        if (seen != 7)
            throw new CborProtocolException("source_info is missing required fields");
        return new SourceInfo
        {
            Id = id,
            Kind = kind,
            DisplayName = displayName,
            SpaceFingerprint = spaceFingerprint,
            Capabilities = capabilities,
        };
    }

    public static SourceInfo DecodeSourceInfo(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var info = DecodeSourceInfoValue(r);
        r.EndMap();
        return info;
    }

    public static BackendHello DecodeBackendHello(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var protocol = ProtocolRange.Current;
        IReadOnlyList<SourceInfo> sources = [];
        var backend = "";
        var backendVersion = "";
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "protocol": protocol = ReadProtocolRange(r); seen |= 1; break;
                case "backend": backend = r.ReadString(); seen |= 2; break;
                case "backend_version": backendVersion = r.ReadString(); seen |= 4; break;
                case "sources": sources = r.ReadList(DecodeSourceInfoValue); seen |= 8; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 15)
            throw new CborProtocolException("backend_hello is missing required fields");
        return new BackendHello
        {
            Protocol = protocol,
            Backend = backend,
            BackendVersion = backendVersion,
            Sources = sources,
        };
    }

    public static BackendWelcome DecodeBackendWelcome(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var protocol = 0;
        var sessionId = "";
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "protocol": protocol = r.ReadInt32(); seen |= 1; break;
                case "session_id": sessionId = r.ReadString(); seen |= 2; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("backend_welcome is missing required fields");
        return new BackendWelcome { Protocol = protocol, SessionId = sessionId };
    }

    public static TrackerAdded DecodeTrackerAdded(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var source = "";
        uint backendTrackerId = 0;
        string? serial = null;
        var name = "";
        string? model = null;
        byte? battery = null;
        IReadOnlyList<string> capabilities = [];
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "source": source = r.ReadString(); seen |= 1; break;
                case "backend_tracker_id": backendTrackerId = r.ReadUInt32(); seen |= 2; break;
                case "serial": serial = r.ReadNullableString(); break;
                case "name": name = r.ReadString(); seen |= 4; break;
                case "model": model = r.ReadNullableString(); break;
                case "battery": battery = r.ReadNullableU8(); break;
                case "capabilities": capabilities = r.ReadStringList(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 7)
            throw new CborProtocolException("tracker_added is missing required fields");
        return new TrackerAdded
        {
            Source = source,
            BackendTrackerId = backendTrackerId,
            Serial = serial,
            Name = name,
            Model = model,
            Battery = battery,
            Capabilities = capabilities,
        };
    }

    public static BackendTrackerState DecodeBackendTrackerState(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var source = "";
        uint backendTrackerId = 0;
        var connected = false;
        byte? battery = null;
        string? state = null;
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "source": source = r.ReadString(); seen |= 1; break;
                case "backend_tracker_id": backendTrackerId = r.ReadUInt32(); seen |= 2; break;
                case "connected": connected = r.ReadBool(); seen |= 4; break;
                case "battery": battery = r.ReadNullableU8(); break;
                case "state": state = r.ReadNullableString(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 7)
            throw new CborProtocolException("backend tracker_state is missing required fields");
        return new BackendTrackerState
        {
            Source = source,
            BackendTrackerId = backendTrackerId,
            Connected = connected,
            Battery = battery,
            State = state,
        };
    }

    public static BackendTrackerRemoved DecodeBackendTrackerRemoved(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var source = "";
        uint backendTrackerId = 0;
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "source": source = r.ReadString(); seen |= 1; break;
                case "backend_tracker_id": backendTrackerId = r.ReadUInt32(); seen |= 2; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("backend tracker_removed is missing required fields");
        return new BackendTrackerRemoved { Source = source, BackendTrackerId = backendTrackerId };
    }

    public static BackendControl DecodeBackendControl(ReadOnlySpan<byte> payload)
    {
        var r = new MapReader(payload);
        var source = "";
        uint backendTrackerId = 0;
        bool? enabled = null;
        string? power = null;
        bool? pair = null;
        uint? identify = null;
        var seen = 0;

        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "source": source = r.ReadString(); seen |= 1; break;
                case "backend_tracker_id": backendTrackerId = r.ReadUInt32(); seen |= 2; break;
                case "enabled": enabled = r.ReadNullableBool(); break;
                case "power": power = r.ReadNullableString(); break;
                case "pair": pair = r.ReadNullableBool(); break;
                case "identify": identify = r.ReadNullableU32(); break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (seen != 3)
            throw new CborProtocolException("backend control is missing required fields");
        return new BackendControl
        {
            Source = source,
            BackendTrackerId = backendTrackerId,
            Enabled = enabled,
            Power = power,
            Pair = pair,
            Identify = identify,
        };
    }

    // --------------------------------------------------------------- helpers

    private static void WriteProtocolRange(CborWriter w, ProtocolRange value)
    {
        w.WriteStartMap(2);
        w.WriteTextString("min");
        w.WriteInt64(value.Min);
        w.WriteTextString("max");
        w.WriteInt64(value.Max);
        w.WriteEndMap();
    }

    private static ProtocolRange ReadProtocolRange(MapReader r)
    {
        var min = 0;
        var max = 0;
        var hasMin = false;
        var hasMax = false;
        r.ReadStartMap();
        while (r.TryReadKey(out var key))
        {
            switch (key)
            {
                case "min": min = r.ReadInt32(); hasMin = true; break;
                case "max": max = r.ReadInt32(); hasMax = true; break;
                default: r.Skip(); break;
            }
        }

        r.EndMap();
        if (!hasMin || !hasMax)
            throw new CborProtocolException("protocol range is missing required fields");
        return new ProtocolRange(min, max);
    }

    private static void WriteStringList(CborWriter w, IReadOnlyList<string> values)
    {
        w.WriteStartArray(values.Count);
        foreach (var value in values)
            w.WriteTextString(value);
        w.WriteEndArray();
    }

    private static void WriteList<T>(CborWriter w, IReadOnlyList<T> values, Func<T, byte[]> encode)
    {
        w.WriteStartArray(values.Count);
        foreach (var value in values)
            w.WriteEncodedValue(encode(value));
        w.WriteEndArray();
    }

    private static void WriteNullableString(CborWriter w, string? value)
    {
        if (value is null)
            w.WriteNull();
        else
            w.WriteTextString(value);
    }

    private static void WriteNullableBool(CborWriter w, bool? value)
    {
        if (value is null)
            w.WriteNull();
        else
            w.WriteBoolean(value.Value);
    }

    private static void WriteNullableU8(CborWriter w, byte? value)
    {
        if (value is null)
            w.WriteNull();
        else
            w.WriteInt64(value.Value);
    }

    private static void WriteNullableU32(CborWriter w, uint? value)
    {
        if (value is null)
            w.WriteNull();
        else
            w.WriteInt64(value.Value);
    }

    private static void Require(bool present, string message, string field)
    {
        if (!present)
            throw new CborProtocolException($"{message} is missing required field '{field}'");
    }
}

/// <summary>Small helper for writing CBOR maps from an ordered field list.</summary>
internal static class CborWrite
{
    public static byte[] Map(params (string Key, Action<CborWriter> WriteValue)[] fields)
    {
        var writer = new CborWriter(CborConformanceMode.Lax, convertIndefiniteLengthEncodings: true);
        writer.WriteStartMap(fields.Length);
        foreach (var (key, writeValue) in fields)
        {
            writer.WriteTextString(key);
            writeValue(writer);
        }

        writer.WriteEndMap();
        return writer.Encode();
    }
}

/// <summary>Reader over a CBOR map that tolerates unknown keys and any order.</summary>
internal sealed class MapReader
{
    private readonly CborReader _reader;

    public MapReader(ReadOnlySpan<byte> payload)
    {
        _reader = new CborReader(payload.ToArray(), CborConformanceMode.Lax);
        _reader.ReadStartMap();
    }

    public void ReadStartMap() => _reader.ReadStartMap();

    public bool TryReadKey(out string key)
    {
        var state = _reader.PeekState();
        if (state == CborReaderState.EndMap)
        {
            key = "";
            return false;
        }

        key = _reader.ReadTextString() ?? throw new CborProtocolException("expected a text map key");
        return true;
    }

    public void EndMap() => _reader.ReadEndMap();

    public void Skip() => _reader.SkipValue();

    public string ReadString() => _reader.ReadTextString() ?? "";

    public string? ReadNullableString()
    {
        if (_reader.PeekState() == CborReaderState.Null)
        {
            _reader.ReadNull();
            return null;
        }

        return ReadString();
    }

    public bool ReadBool() => _reader.ReadBoolean();

    public bool? ReadNullableBool()
    {
        if (_reader.PeekState() == CborReaderState.Null)
        {
            _reader.ReadNull();
            return null;
        }

        return ReadBool();
    }

    public int ReadInt32() => checked((int)_reader.ReadInt64());

    public uint ReadUInt32() => checked((uint)_reader.ReadInt64());

    public ulong ReadUInt64() => checked((ulong)_reader.ReadInt64());

    public ushort ReadUInt16() => checked((ushort)_reader.ReadInt64());

    public byte? ReadNullableU8()
    {
        if (_reader.PeekState() == CborReaderState.Null)
        {
            _reader.ReadNull();
            return null;
        }

        return checked((byte)_reader.ReadInt64());
    }

    public uint? ReadNullableU32()
    {
        if (_reader.PeekState() == CborReaderState.Null)
        {
            _reader.ReadNull();
            return null;
        }

        return checked((uint)_reader.ReadInt64());
    }

    public float ReadFloat() => (float)_reader.ReadDouble();

    public IReadOnlyList<string> ReadStringList()
    {
        _reader.ReadStartArray();
        var list = new List<string>();
        while (TryNextArrayItem())
            list.Add(ReadString());
        _reader.ReadEndArray();
        return list;
    }

    public IReadOnlyList<T> ReadList<T>(Func<MapReader, T> readItem)
    {
        _reader.ReadStartArray();
        var list = new List<T>();
        while (TryNextArrayItem())
        {
            _reader.ReadStartMap();
            list.Add(readItem(this));
            _reader.ReadEndMap();
        }

        _reader.ReadEndArray();
        return list;
    }

    private bool TryNextArrayItem()
    {
        var state = _reader.PeekState();
        return state != CborReaderState.EndArray;
    }
}
