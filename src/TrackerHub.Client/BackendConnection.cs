using System.Net.Sockets;
using TrackerHub.Protocol;

namespace TrackerHub.Client;

/// <summary>A backend-protocol connection after a successful handshake.</summary>
public sealed class BackendConnection : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ulong _sequence;

    public BackendWelcome Welcome { get; }

    private BackendConnection(Socket socket, NetworkStream stream, BackendWelcome welcome)
    {
        _socket = socket;
        _stream = stream;
        Welcome = welcome;
    }

    public static async Task<BackendConnection> ConnectAsync(
        string socketPath,
        BackendHello hello,
        CancellationToken ct = default)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        NetworkStream? stream = null;
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            var connection = new BackendConnection(socket, stream, new BackendWelcome { Protocol = ProtocolVersion.Value, SessionId = "" });
            await connection.SendPayloadAsync(MessageType.BackendHello, CborCodec.Encode(hello), ct).ConfigureAwait(false);

            while (true)
            {
                var frame = await connection.ReadFrameAsync(ct).ConfigureAwait(false);
                if (frame.Type == MessageType.BackendError)
                {
                    var error = CborCodec.DecodeErrorPayload(frame.Payload);
                    throw new ProtocolException($"{error.Code}: {error.Message}");
                }

                if (frame.Type == MessageType.BackendWelcome)
                {
                    var welcome = CborCodec.DecodeBackendWelcome(frame.Payload);
                    return new BackendConnection(socket, stream, welcome);
                }
            }
        }
        catch
        {
            stream?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    public ValueTask<Frame> ReadFrameAsync(CancellationToken ct = default) => FrameCodec.ReadFrameAsync(_stream, ct);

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

    public Task SendTrackerAddedAsync(TrackerAdded added, CancellationToken ct = default)
        => SendPayloadAsync(MessageType.TrackerAdded, CborCodec.Encode(added), ct);

    public Task SendTrackerStateAsync(BackendTrackerState state, CancellationToken ct = default)
        => SendPayloadAsync(MessageType.BackendTrackerState, CborCodec.Encode(state), ct);

    public Task SendTrackerRemovedAsync(BackendTrackerRemoved removed, CancellationToken ct = default)
        => SendPayloadAsync(MessageType.BackendTrackerRemoved, CborCodec.Encode(removed), ct);

    public Task SendSourceInfoAsync(SourceInfo source, CancellationToken ct = default)
        => SendPayloadAsync(MessageType.SourceInfo, CborCodec.Encode(source), ct);

    public Task SendPoseAsync(BackendTrackerPose pose, CancellationToken ct = default)
        => SendPayloadAsync(MessageType.BackendTrackerPose, pose.Encode(), ct);

    public ValueTask DisposeAsync()
    {
        _stream.Dispose();
        _socket.Dispose();
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
