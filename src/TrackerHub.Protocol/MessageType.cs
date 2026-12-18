namespace TrackerHub.Protocol;

/// <summary>
/// A message type. Unknown values are preserved so peers can ignore them
/// instead of treating them as protocol errors.
/// </summary>
public readonly record struct MessageType(ushort Value)
{
    // Consumer protocol.
    public static readonly MessageType Hello = new(0x0001);
    public static readonly MessageType Welcome = new(0x0002);
    public static readonly MessageType Error = new(0x0003);
    public static readonly MessageType Bye = new(0x0004);
    public static readonly MessageType TrackerList = new(0x0010);
    public static readonly MessageType TrackerPose = new(0x0011);
    public static readonly MessageType TrackerState = new(0x0012);
    public static readonly MessageType TrackerRemoved = new(0x0013);
    public static readonly MessageType SetEnabled = new(0x0020);
    public static readonly MessageType SetPower = new(0x0021);
    public static readonly MessageType SetRole = new(0x0022);
    public static readonly MessageType Calibrate = new(0x0030);
    public static readonly MessageType CancelCalibration = new(0x0031);
    public static readonly MessageType CalibrationStatus = new(0x0032);
    public static readonly MessageType ReferenceFrame = new(0x0040);
    public static readonly MessageType Ping = new(0x0050);
    public static readonly MessageType Pong = new(0x0051);

    // Backend protocol.
    public static readonly MessageType BackendHello = new(0x0101);
    public static readonly MessageType BackendWelcome = new(0x0102);
    public static readonly MessageType BackendError = new(0x0103);
    public static readonly MessageType BackendBye = new(0x0104);
    public static readonly MessageType SourceInfo = new(0x0110);
    public static readonly MessageType TrackerAdded = new(0x0111);
    public static readonly MessageType BackendTrackerPose = new(0x0112);
    public static readonly MessageType BackendTrackerState = new(0x0113);
    public static readonly MessageType BackendTrackerRemoved = new(0x0114);
    public static readonly MessageType BackendControl = new(0x0120);
    public static readonly MessageType BackendShutdown = new(0x01F0);

    public override string ToString() => $"0x{Value:x4}";
}
