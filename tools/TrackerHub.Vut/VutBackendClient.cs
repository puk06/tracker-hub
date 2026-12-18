using System.Threading.Channels;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.Vut;

/// <summary>
/// Reconnecting backend-protocol client for the VUT backend. Messages are
/// queued from SDK callback threads and written by a dedicated writer loop.
/// While disconnected, messages are dropped; the source resends tracker
/// metadata on every (re)connect.
/// </summary>
internal sealed class VutBackendClient
{
    private readonly string _socketPath;
    private readonly string _sourceId;
    private readonly VutSource _listener;
    private readonly Channel<(MessageType Type, byte[] Payload)> _outbound = Channel.CreateUnbounded<(MessageType, byte[] Payload)>();
    private readonly object _connectionLock = new();
    private BackendConnection? _connection;
    private CancellationTokenSource? _cts;
    private Task? _task;
    private volatile bool _shutdown;

    public VutBackendClient(string socketPath, string sourceId, VutSource listener)
    {
        _socketPath = socketPath;
        _sourceId = sourceId;
        _listener = listener;
    }

    public bool Connected
    {
        get
        {
            lock (_connectionLock)
                return _connection is not null;
        }
    }

    public bool ShutdownRequested => _shutdown;

    public void Start()
    {
        if (_task is not null)
            return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _task = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    public void Stop()
    {
        _shutdown = true;
        _cts?.Cancel();
        try
        {
            _task?.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // Task was cancelled or faulted during shutdown.
        }

        lock (_connectionLock)
            _connection = null;
    }

    public void SendTrackerAdded(TrackerAdded added) => Enqueue(MessageType.TrackerAdded, CborCodec.Encode(added));

    public void SendTrackerState(BackendTrackerState state) => Enqueue(MessageType.BackendTrackerState, CborCodec.Encode(state));

    public void SendTrackerRemoved(BackendTrackerRemoved removed) => Enqueue(MessageType.BackendTrackerRemoved, CborCodec.Encode(removed));

    public void SendTrackerPose(BackendTrackerPose pose) => Enqueue(MessageType.BackendTrackerPose, pose.Encode());

    private void Enqueue(MessageType type, byte[] payload)
    {
        lock (_connectionLock)
        {
            if (_connection is null)
                return;
            _outbound.Writer.TryWrite((type, payload));
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_shutdown)
        {
            var hello = new BackendHello
            {
                Protocol = ProtocolRange.Current,
                Backend = "tracker-hub-vut",
                BackendVersion = "0.1.0",
                Sources =
                [
                    new SourceInfo
                    {
                        Id = _sourceId,
                        Kind = "vut",
                        DisplayName = "VIVE Ultimate Tracker",
                        SpaceFingerprint = null,
                        Capabilities = ["battery", "power", "pair", "identify"],
                    },
                ],
            };

            BackendConnection connection;
            try
            {
                connection = await BackendConnection.ConnectAsync(_socketPath, hello, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                VutLog.Warn($"waiting for Tracker Hub at {_socketPath}: {ex.Message}");
                if (!await DelayRetryAsync(ct).ConfigureAwait(false))
                    break;
                continue;
            }

            await using (connection)
            {
                VutLog.Info($"connected to Tracker Hub at {_socketPath}");
                lock (_connectionLock)
                {
                    while (_outbound.Reader.TryRead(out _)) { }
                    _connection = connection;
                }

                _listener.BackendConnected();

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var writerTask = WriteLoopAsync(connection, linked.Token);
                try
                {
                    await ReadLoopAsync(connection, linked.Token).ConfigureAwait(false);
                }
                finally
                {
                    linked.Cancel();
                    try
                    {
                        await writerTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Writer stops with the connection.
                    }

                    lock (_connectionLock)
                        _connection = null;
                }
            }

            _listener.BackendDisconnected();

            if (_shutdown || ct.IsCancellationRequested)
                break;

            if (!await DelayRetryAsync(ct).ConfigureAwait(false))
                break;
        }
    }

    private static async Task<bool> DelayRetryAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(1000, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task WriteLoopAsync(BackendConnection connection, CancellationToken ct)
    {
        try
        {
            await foreach (var (type, payload) in _outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                await connection.SendPayloadAsync(type, payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ProtocolException)
        {
            // Connection closed.
        }
    }

    private async Task ReadLoopAsync(BackendConnection connection, CancellationToken ct)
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
                VutLog.Warn("Tracker Hub disconnected; keeping the SDK server running");
                return;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ProtocolException)
            {
                return;
            }

            try
            {
                if (frame.Type == MessageType.BackendControl)
                {
                    _listener.BackendControl(CborCodec.DecodeBackendControl(frame.Payload));
                }
                else if (frame.Type == MessageType.BackendShutdown || frame.Type == MessageType.BackendBye)
                {
                    _shutdown = true;
                    return;
                }
                else
                {
                    VutLog.Warn($"ignoring message {frame.Type}");
                }
            }
            catch (Exception ex)
            {
                VutLog.Warn($"could not handle message: {ex.Message}");
            }
        }
    }
}
