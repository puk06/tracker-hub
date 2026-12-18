namespace TrackerHub.Protocol;

public static class ProtocolVersion
{
    /// <summary>Protocol version advertised in handshakes.</summary>
    public const ushort Value = 1;
}

public readonly record struct ProtocolRange(int Min, int Max)
{
    public static ProtocolRange Current => new(ProtocolVersion.Value, ProtocolVersion.Value);

    public bool Supports(int version) => Min <= version && version <= Max;
}

public sealed record Hello
{
    public required ProtocolRange Protocol { get; init; }
    public required string Client { get; init; }
    public required string ClientVersion { get; init; }
    public ushort Slots { get; init; }
    public string ReferenceSpace { get; init; } = "hmd_origin";
    public string Clock { get; init; } = "monotonic";
    public bool Poses { get; init; } = true;
    public IReadOnlyList<string> Features { get; init; } = [];
}

public sealed record Welcome
{
    public required int Protocol { get; init; }
    public required string Server { get; init; }
    public required string ServerVersion { get; init; }
    public required string SessionId { get; init; }
    public ushort Slots { get; init; }
    public ulong TrackerCount { get; init; }
    public IReadOnlyList<string> Features { get; init; } = [];
}

public sealed record TrackerInfo
{
    public ushort Index { get; init; }
    public required string Id { get; init; }
    public required string Source { get; init; }
    public required string Name { get; init; }
    public string Serial { get; init; } = "";
    public string Model { get; init; } = "";
    public string Role { get; init; } = "none";
    public bool Connected { get; init; }
    public bool Enabled { get; init; }
    public byte? Battery { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    public string Group { get; init; } = "";
}

public sealed record TrackerList
{
    public IReadOnlyList<TrackerInfo> Trackers { get; init; } = [];
}

public sealed record TrackerStateUpdate
{
    public ushort Index { get; init; }
    public string? Id { get; init; }
    public bool? Connected { get; init; }
    public bool? Enabled { get; init; }
    public byte? Battery { get; init; }
    public string? State { get; init; }
    public string? Role { get; init; }
}

public sealed record TrackerRemoved
{
    public ushort Index { get; init; }
    public required string Id { get; init; }
}

public sealed record SetEnabled
{
    public required string Id { get; init; }
    public bool Enabled { get; init; }
}

public sealed record SetPower
{
    public required string Id { get; init; }
    public required string Power { get; init; }
}

public sealed record SetRole
{
    public required string Id { get; init; }
    public required string Role { get; init; }
}

public sealed record Calibrate
{
    public required string Group { get; init; }
    public required string Tracker { get; init; }
    public string Reference { get; init; } = "hmd";
    public required string Mode { get; init; }
    public uint? Samples { get; init; }
    public bool Reset { get; init; }
}

public sealed record CancelCalibration
{
    public required string Group { get; init; }
}

public sealed record CalibrationStatus
{
    public required string Group { get; init; }
    public required string State { get; init; }
    public float Progress { get; init; }
    public uint Samples { get; init; }
    public uint Required { get; init; }
    public float DeviationM { get; init; }
    public float DeviationDeg { get; init; }
    public string Message { get; init; } = "";
}

public sealed record ErrorPayload
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public bool Fatal { get; init; }
}

public sealed record SourceInfo
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string DisplayName { get; init; }
    public string? SpaceFingerprint { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

public sealed record BackendHello
{
    public required ProtocolRange Protocol { get; init; }
    public required string Backend { get; init; }
    public required string BackendVersion { get; init; }
    public IReadOnlyList<SourceInfo> Sources { get; init; } = [];
}

public sealed record BackendWelcome
{
    public required int Protocol { get; init; }
    public required string SessionId { get; init; }
}

public sealed record TrackerAdded
{
    public required string Source { get; init; }
    public uint BackendTrackerId { get; init; }
    public string? Serial { get; init; }
    public required string Name { get; init; }
    public string? Model { get; init; }
    public byte? Battery { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

public sealed record BackendTrackerState
{
    public required string Source { get; init; }
    public uint BackendTrackerId { get; init; }
    public bool Connected { get; init; }
    public byte? Battery { get; init; }
    public string? State { get; init; }
}

public sealed record BackendTrackerRemoved
{
    public required string Source { get; init; }
    public uint BackendTrackerId { get; init; }
}

/// <summary>
/// A single control message from the core to a backend. Only the fields that
/// are present are meaningful; absent optional fields are omitted on the wire.
/// </summary>
public sealed record BackendControl
{
    public required string Source { get; init; }
    public uint BackendTrackerId { get; init; }
    public bool? Enabled { get; init; }
    public string? Power { get; init; }
    public bool? Pair { get; init; }
    public uint? Identify { get; init; }
}
