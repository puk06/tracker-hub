using System.Net.Sockets;
using TrackerHub.Protocol;

namespace TrackerHub.Client;

/// <summary>A consumer-protocol connection after a successful handshake.</summary>
public sealed class ConsumerConnection : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ulong _sequence;

    public Welcome Welcome { get; }
    public TrackerList InitialTrackers { get; }

    private ConsumerConnection(Socket socket, NetworkStream stream, Welcome welcome, TrackerList initialTrackers)
    {
        _socket = socket;
        _stream = stream;
        Welcome = welcome;
        InitialTrackers = initialTrackers;
    }

    /// <summary>Connects, performs the consumer handshake, and returns after welcome + tracker_list.</summary>
    public static async Task<ConsumerConnection> ConnectAsync(
        string socketPath,
        string clientName,
        string clientVersion,
        bool poses,
        IReadOnlyList<string>? features = null,
        CancellationToken ct = default)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        NetworkStream? stream = null;
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            var connection = new ConsumerConnection(socket, stream, EmptyWelcome, new TrackerList());
            var hello = new Hello
            {
                Protocol = ProtocolRange.Current,
                Client = clientName,
                ClientVersion = clientVersion,
                Slots = 0,
                ReferenceSpace = "hmd_origin",
                Clock = "monotonic",
                Poses = poses,
                Features = features ?? [],
            };
            await connection.SendCborAsync(MessageType.Hello, hello, ct).ConfigureAwait(false);

            Welcome? welcome = null;
            TrackerList? trackers = null;
            while (welcome is null || trackers is null)
            {
                var frame = await connection.ReadFrameAsync(ct).ConfigureAwait(false);
                switch (frame.Type)
                {
                    case var t when t == MessageType.Error:
                        var error = CborCodec.DecodeErrorPayload(frame.Payload);
                        throw new ProtocolException($"{error.Code}: {error.Message}");
                    case var t when t == MessageType.Welcome:
                        if (frame.VersionMajorValue != Frame.VersionMajor)
                            throw new UnsupportedVersionException(frame.VersionMajorValue, frame.VersionMinorValue);
                        welcome = CborCodec.DecodeWelcome(frame.Payload);
                        break;
                    case var t when t == MessageType.TrackerList:
                        trackers = CborCodec.DecodeTrackerList(frame.Payload);
                        break;
                }
            }

            return new ConsumerConnection(socket, stream, welcome, trackers);
        }
        catch
        {
            stream?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    private static readonly Welcome EmptyWelcome = new()
    {
        Protocol = ProtocolVersion.Value,
        Server = "",
        ServerVersion = "",
        SessionId = "",
    };

    public ValueTask<Frame> ReadFrameAsync(CancellationToken ct = default) => FrameCodec.ReadFrameAsync(_stream, ct);

    public async Task SendCborAsync<T>(MessageType type, T value, CancellationToken ct = default)
    {
        var payload = Encode(value);
        await SendPayloadAsync(type, payload, ct).ConfigureAwait(false);
    }

    public async Task SendPayloadAsync(MessageType type, byte[] payload, CancellationToken ct = default)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await FrameCodec.WriteFrameAsync(_stream, type, _sequence, payload, ct).ConfigureAwait(false);
            _sequence++;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendSetEnabledAsync(string id, bool enabled, CancellationToken ct = default)
        => SendCborAsync(MessageType.SetEnabled, new SetEnabled { Id = id, Enabled = enabled }, ct);

    public Task SendSetRoleAsync(string id, string role, CancellationToken ct = default)
        => SendCborAsync(MessageType.SetRole, new SetRole { Id = id, Role = role }, ct);

    public Task SendSetPowerAsync(string id, string power, CancellationToken ct = default)
        => SendCborAsync(MessageType.SetPower, new SetPower { Id = id, Power = power }, ct);

    public Task SendCalibrateAsync(Calibrate request, CancellationToken ct = default)
        => SendCborAsync(MessageType.Calibrate, request, ct);

    public Task SendCancelCalibrationAsync(string group, CancellationToken ct = default)
        => SendCborAsync(MessageType.CancelCalibration, new CancelCalibration { Group = group }, ct);

    public Task SendPingAsync(CancellationToken ct = default)
        => SendPayloadAsync(MessageType.Ping, [], ct);

    public Task SendByeAsync(CancellationToken ct = default)
        => SendPayloadAsync(MessageType.Bye, [], ct);

    public Task SendReferenceFrameAsync(ReferenceFrame frame, CancellationToken ct = default)
        => SendPayloadAsync(MessageType.ReferenceFrame, frame.Encode(), ct);

    private static byte[] Encode<T>(T value) => value switch
    {
        Hello v => CborCodec.Encode(v),
        TrackerList v => CborCodec.Encode(v),
        SetEnabled v => CborCodec.Encode(v),
        SetRole v => CborCodec.Encode(v),
        SetPower v => CborCodec.Encode(v),
        Calibrate v => CborCodec.Encode(v),
        CancelCalibration v => CborCodec.Encode(v),
        _ => throw new ArgumentException($"unsupported consumer message type {typeof(T).Name}"),
    };

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _socket.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
