using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using TrackerHub.Core.Calibration;
using TrackerHub.Protocol;

namespace TrackerHub.Core;

/// <summary>The Tracker Hub daemon: consumer/backend sockets, registry, calibration and persistence.</summary>
public sealed class Hub
{
    public const string ServerName = "tracker-hub";
    public const string ServerVersion = "0.1.0";

    private readonly Config _config;
    private readonly Registry _registry = new();
    private readonly StateStore _state;
    private readonly CalibrationManager _calibration;
    private readonly EventBus _events = new();
    private readonly object _controlsLock = new();
    private readonly Dictionary<string, ChannelWriter<BackendControl>> _backendControls = new();
    private readonly string _sessionId;
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();

    public Hub(Config config)
    {
        _config = config;
        _state = StateStore.Load(config.StatePath);
        try
        {
            _calibration = CalibrationManager.Load(config.CalibrationsPath);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not load calibrations: {ex.Message}");
            _calibration = CalibrationManager.Empty(config.CalibrationsPath);
        }

        var nowNs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000UL;
        _sessionId = $"{nowNs:x}-{(uint)Environment.ProcessId:x}";
    }

    public Config Config => _config;
    public Registry Registry => _registry;
    public CalibrationManager Calibration => _calibration;
    public string SessionId => _sessionId;

    /// <summary>Completes once both sockets are bound and accepting connections.</summary>
    public Task Listening => _listening.Task;

    /// <summary>Requests a graceful shutdown.</summary>
    public void Stop() => _stop.Cancel();

    /// <summary>Runs until SIGTERM/SIGINT, then shuts down gracefully.</summary>
    public async Task RunAsync()
    {
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            Log.Info("SIGTERM received");
            _stop.Cancel();
        });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            _stop.Cancel();
        });

        await RunUntilAsync(_stop.Token).ConfigureAwait(false);
    }

    /// <summary>Runs until the given token is cancelled.</summary>
    public async Task RunUntilAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;

        var consumerListener = BindSocket(_config.ConsumerSocket);
        Socket backendListener;
        try
        {
            backendListener = BindSocket(_config.BackendSocket);
        }
        catch
        {
            consumerListener.Dispose();
            throw;
        }

        Log.Info($"tracker-hub listening consumer_socket={_config.ConsumerSocket} backend_socket={_config.BackendSocket} session={_sessionId}");

        var acceptConsumers = AcceptLoopAsync(consumerListener, HandleConsumerAsync, "consumer", token);
        var acceptBackends = AcceptLoopAsync(backendListener, HandleBackendAsync, "backend", token);
        var sweep = SweepStaleAsync(token);
        var supervisors = _config.Backends
            .Select(backend => new BackendSupervisor(backend, _config.BackendSocket).RunAsync(token))
            .ToArray();

        _listening.TrySetResult();

        try
        {
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log.Info("shutdown requested");
        }
        finally
        {
            linked.Cancel();
            consumerListener.Dispose();
            backendListener.Dispose();

            try
            {
                await Task.WhenAll(supervisors).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                Log.Warn($"backend supervisors did not stop in time: {ex.Message}");
            }

            try
            {
                await Task.WhenAll(acceptConsumers, acceptBackends, sweep).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                Log.Debug($"listener tasks did not stop in time: {ex.Message}");
            }

            TryDeleteFile(_config.ConsumerSocket);
            TryDeleteFile(_config.BackendSocket);
        }
    }

    // ------------------------------------------------------------------ sockets

    private static Socket BindSocket(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            try
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"could not set permissions on {directory}: {ex.Message}");
            }
        }

        var fullPath = Path.GetFullPath(path);
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"removing stale socket {path}: {ex.Message}", ex);
        }

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(fullPath));
            listener.Listen(128);
            File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex)
        {
            listener.Dispose();
            throw new InvalidOperationException($"binding socket {path}: {ex.Message}", ex);
        }

        return listener;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"could not remove {path}: {ex.Message}");
        }
    }

    private async Task AcceptLoopAsync(Socket listener, Func<Socket, CancellationToken, Task> handler, string kind, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                Log.Warn($"{kind} accept failed: {ex.Message}");
                continue;
            }

            try
            {
                Native.CheckPeerUid(socket);
            }
            catch (Exception ex)
            {
                Log.Warn($"rejecting {kind}: {ex.Message}");
                socket.Dispose();
                continue;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await handler(socket, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Shutting down.
                }
                catch (DisconnectedException)
                {
                    Log.Debug($"{kind} disconnected");
                }
                catch (Exception ex)
                {
                    Log.Debug($"{kind} disconnected: {ex.Message}");
                }
                finally
                {
                    socket.Dispose();
                }
            }, CancellationToken.None);
        }
    }

    // ----------------------------------------------------------------- consumer

    private async Task HandleConsumerAsync(Socket socket, CancellationToken ct)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        var first = await FrameCodec.ReadFrameAsync(stream, ct).ConfigureAwait(false);

        if (first.Type != MessageType.Hello)
        {
            await SendProtocolErrorAsync(stream, MessageType.Error, "bad_payload", "expected hello as the first frame", true, ct).ConfigureAwait(false);
            return;
        }

        if (first.VersionMajorValue != Frame.VersionMajor)
        {
            await SendProtocolErrorAsync(stream, MessageType.Error, "unsupported_version", $"server supports protocol {Frame.VersionMajor}.x", true, ct).ConfigureAwait(false);
            return;
        }

        Hello hello;
        try
        {
            hello = CborCodec.DecodeHello(first.Payload);
        }
        catch (Exception ex) when (ex is ProtocolException or System.Formats.Cbor.CborContentException)
        {
            return;
        }

        if (!hello.Protocol.Supports(ProtocolVersion.Value))
        {
            await SendProtocolErrorAsync(stream, MessageType.Error, "unsupported_version", $"client does not support protocol {ProtocolVersion.Value}", true, ct).ConfigureAwait(false);
            return;
        }

        var trackers = _registry.List();
        var welcome = new Welcome
        {
            Protocol = ProtocolVersion.Value,
            Server = ServerName,
            ServerVersion = ServerVersion,
            SessionId = _sessionId,
            Slots = hello.Slots,
            TrackerCount = (ulong)trackers.Count,
            Features = ["battery", "calibration_status"],
        };

        ulong sequence = 0;
        sequence = await SendCborDirectAsync(stream, sequence, MessageType.Welcome, CborCodec.Encode(welcome), ct).ConfigureAwait(false);
        sequence = await SendCborDirectAsync(stream, sequence, MessageType.TrackerList, CborCodec.Encode(new TrackerList { Trackers = trackers }), ct).ConfigureAwait(false);
        foreach (var status in _calibration.Statuses())
            sequence = await SendCborDirectAsync(stream, sequence, MessageType.CalibrationStatus, CborCodec.Encode(status), ct).ConfigureAwait(false);

        using var subscription = _events.Subscribe();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outbound = Channel.CreateUnbounded<(MessageType Type, byte[] Payload)>(new UnboundedChannelOptions { SingleReader = true });

        var sendPoses = hello.Poses;
        var sendReferenceFrames = hello.Features.Contains("reference_frames");

        var writerTask = OutboundWriterAsync(stream, outbound.Reader, sequence, linked.Token);
        var eventsTask = ConsumerEventsAsync(subscription, outbound.Writer, sendPoses, sendReferenceFrames, linked.Token);
        var readerTask = ConsumerReaderAsync(stream, outbound.Writer, linked.Token);

        await Task.WhenAny(readerTask, writerTask).ConfigureAwait(false);
        linked.Cancel();
        outbound.Writer.TryComplete();
        await IgnoreAsync(Task.WhenAll(readerTask, writerTask, eventsTask)).ConfigureAwait(false);
    }

    private async Task ConsumerReaderAsync(NetworkStream stream, ChannelWriter<(MessageType Type, byte[] Payload)> outbound, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                Frame frame;
                try
                {
                    frame = await FrameCodec.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                }
                catch (DisconnectedException)
                {
                    return;
                }

                if (frame.Type == MessageType.ReferenceFrame)
                {
                    var reference = ReferenceFrame.Decode(frame.Payload);
                    _events.Publish(new ReferenceFrameEvent(reference));
                    foreach (var status in _calibration.OnReferenceFrame(reference))
                        _events.Publish(new CalibrationStatusEvent(status));
                }
                else if (frame.Type == MessageType.SetEnabled)
                {
                    var request = CborCodec.DecodeSetEnabled(frame.Payload);
                    if (HandleSetEnabled(request) is { } error)
                        outbound.TryWrite((MessageType.Error, CborCodec.Encode(error)));
                }
                else if (frame.Type == MessageType.SetRole)
                {
                    var request = CborCodec.DecodeSetRole(frame.Payload);
                    if (HandleSetRole(request) is { } error)
                        outbound.TryWrite((MessageType.Error, CborCodec.Encode(error)));
                }
                else if (frame.Type == MessageType.SetPower)
                {
                    var request = CborCodec.DecodeSetPower(frame.Payload);
                    if (HandleSetPower(request) is { } error)
                        outbound.TryWrite((MessageType.Error, CborCodec.Encode(error)));
                }
                else if (frame.Type == MessageType.Calibrate)
                {
                    var request = CborCodec.DecodeCalibrate(frame.Payload);
                    var status = _calibration.Start(request);
                    outbound.TryWrite((MessageType.CalibrationStatus, CborCodec.Encode(status)));
                }
                else if (frame.Type == MessageType.CancelCalibration)
                {
                    var request = CborCodec.DecodeCancelCalibration(frame.Payload);
                    var status = _calibration.Cancel(request.Group);
                    outbound.TryWrite((MessageType.CalibrationStatus, CborCodec.Encode(status)));
                }
                else if (frame.Type == MessageType.Ping)
                {
                    outbound.TryWrite((MessageType.Pong, []));
                }
                else if (frame.Type == MessageType.Bye)
                {
                    return;
                }
                else
                {
                    Log.Debug($"ignoring consumer message {frame.Type}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Connection closed or hub shutting down.
        }
        catch (Exception ex) when (ex is ProtocolException or System.Formats.Cbor.CborContentException or InvalidOperationException or OverflowException)
        {
            Log.Debug($"consumer protocol error: {ex.Message}");
        }
    }

    private async Task ConsumerEventsAsync(
        EventBus.Subscription subscription,
        ChannelWriter<(MessageType Type, byte[] Payload)> outbound,
        bool sendPoses,
        bool sendReferenceFrames,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (subscription.ConsumeLagged())
                {
                    Log.Warn("consumer lagged; resending tracker list");
                    outbound.TryWrite((MessageType.TrackerList, CborCodec.Encode(new TrackerList { Trackers = _registry.List() })));
                }

                if (!await subscription.WaitToReadAsync(ct).ConfigureAwait(false))
                    break;

                while (subscription.TryRead(out var hubEvent))
                {
                    switch (hubEvent)
                    {
                        case TrackerListEvent list:
                            outbound.TryWrite((MessageType.TrackerList, CborCodec.Encode(new TrackerList { Trackers = list.Trackers })));
                            break;
                        case TrackerStateEvent state:
                            outbound.TryWrite((MessageType.TrackerState, CborCodec.Encode(state.Update)));
                            break;
                        case TrackerPoseEvent pose when sendPoses:
                            outbound.TryWrite((MessageType.TrackerPose, pose.Pose.Encode()));
                            break;
                        case ReferenceFrameEvent reference when sendReferenceFrames:
                            outbound.TryWrite((MessageType.ReferenceFrame, reference.Frame.Encode()));
                            break;
                        case CalibrationStatusEvent status:
                            outbound.TryWrite((MessageType.CalibrationStatus, CborCodec.Encode(status.Status)));
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Hub shutting down or consumer closed.
        }
    }

    private static async Task OutboundWriterAsync(
        NetworkStream stream,
        ChannelReader<(MessageType Type, byte[] Payload)> reader,
        ulong sequence,
        CancellationToken ct)
    {
        try
        {
            await foreach (var (type, payload) in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await FrameCodec.WriteFrameAsync(stream, type, sequence, payload, ct).ConfigureAwait(false);
                sequence++;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ProtocolException)
        {
            // Connection closed.
        }
    }

    private ErrorPayload? HandleSetEnabled(SetEnabled request)
    {
        var info = _registry.SetEnabled(request.Id, request.Enabled);
        if (info is null)
        {
            Log.Warn($"set_enabled for unknown tracker {request.Id}");
            return UnknownTracker(request.Id);
        }

        try
        {
            _state.SetEnabled(request.Id, request.Enabled);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not persist enabled state for {request.Id}: {ex.Message}");
        }

        BroadcastState(info);
        if (_registry.Get(request.Id) is { } tracker)
        {
            SendBackendControl(new BackendControl
            {
                Source = tracker.SourceId,
                BackendTrackerId = tracker.BackendTrackerId,
                Enabled = request.Enabled,
            });
        }

        return null;
    }

    private ErrorPayload? HandleSetRole(SetRole request)
    {
        var info = _registry.SetRole(request.Id, request.Role);
        if (info is null)
        {
            Log.Warn($"set_role for unknown tracker {request.Id}");
            return UnknownTracker(request.Id);
        }

        try
        {
            _state.SetRole(request.Id, request.Role);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not persist role for {request.Id}: {ex.Message}");
        }

        BroadcastState(info);
        return null;
    }

    private ErrorPayload? HandleSetPower(SetPower request)
    {
        var tracker = _registry.Get(request.Id);
        if (tracker is null)
            return UnknownTracker(request.Id);

        ChannelWriter<BackendControl>? sender;
        lock (_controlsLock)
            _backendControls.TryGetValue(tracker.SourceId, out sender);

        if (sender is null)
        {
            return new ErrorPayload
            {
                Code = "not_supported",
                Message = "tracker backend does not accept power commands",
                Fatal = false,
            };
        }

        var control = new BackendControl
        {
            Source = tracker.SourceId,
            BackendTrackerId = tracker.BackendTrackerId,
            Power = request.Power,
        };
        if (!sender.TryWrite(control))
        {
            return new ErrorPayload
            {
                Code = "not_supported",
                Message = "backend control channel closed",
                Fatal = false,
            };
        }

        return null;
    }

    private void SendBackendControl(BackendControl control)
    {
        ChannelWriter<BackendControl>? sender;
        lock (_controlsLock)
            _backendControls.TryGetValue(control.Source, out sender);

        if (sender is null)
        {
            Log.Debug($"no backend control channel for {control.Source}");
            return;
        }

        if (!sender.TryWrite(control))
            Log.Debug($"backend control channel closed for {control.Source}");
    }

    // ------------------------------------------------------------------ backend

    private async Task HandleBackendAsync(Socket socket, CancellationToken ct)
    {
        await using var stream = new NetworkStream(socket, ownsSocket: true);
        var first = await FrameCodec.ReadFrameAsync(stream, ct).ConfigureAwait(false);

        if (first.Type != MessageType.BackendHello)
        {
            await SendProtocolErrorAsync(stream, MessageType.BackendError, "bad_payload", "expected backend_hello as the first frame", true, ct).ConfigureAwait(false);
            return;
        }

        if (first.VersionMajorValue != Frame.VersionMajor)
        {
            await SendProtocolErrorAsync(stream, MessageType.BackendError, "unsupported_version", $"server supports protocol {Frame.VersionMajor}.x", true, ct).ConfigureAwait(false);
            return;
        }

        BackendHello hello;
        try
        {
            hello = CborCodec.DecodeBackendHello(first.Payload);
        }
        catch (Exception ex) when (ex is ProtocolException or System.Formats.Cbor.CborContentException)
        {
            return;
        }

        if (!hello.Protocol.Supports(ProtocolVersion.Value))
        {
            await SendProtocolErrorAsync(stream, MessageType.BackendError, "unsupported_version", $"backend does not support protocol {ProtocolVersion.Value}", true, ct).ConfigureAwait(false);
            return;
        }

        var sourceIds = hello.Sources.Select(source => source.Id).ToList();
        foreach (var source in hello.Sources)
            _registry.RegisterSource(source);

        var controlChannel = Channel.CreateUnbounded<BackendControl>(new UnboundedChannelOptions { SingleReader = true });
        lock (_controlsLock)
        {
            foreach (var sourceId in sourceIds)
                _backendControls[sourceId] = controlChannel.Writer;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ulong sequence = 0;
        var welcome = new BackendWelcome { Protocol = ProtocolVersion.Value, SessionId = _sessionId };
        sequence = await SendCborDirectAsync(stream, sequence, MessageType.BackendWelcome, CborCodec.Encode(welcome), ct).ConfigureAwait(false);

        var writerTask = BackendControlWriterAsync(stream, controlChannel.Reader, sequence, linked.Token);
        var readerTask = BackendReaderAsync(stream, linked.Token);

        await Task.WhenAny(readerTask, writerTask).ConfigureAwait(false);
        linked.Cancel();
        controlChannel.Writer.TryComplete();
        await IgnoreAsync(Task.WhenAll(readerTask, writerTask)).ConfigureAwait(false);

        lock (_controlsLock)
        {
            foreach (var sourceId in sourceIds)
                _backendControls.Remove(sourceId);
        }

        foreach (var sourceId in sourceIds)
        {
            foreach (var tracker in _registry.MarkSourceDisconnected(sourceId))
                BroadcastState(tracker);
        }

        BroadcastList();
    }

    private static async Task BackendControlWriterAsync(
        NetworkStream stream,
        ChannelReader<BackendControl> reader,
        ulong sequence,
        CancellationToken ct)
    {
        try
        {
            await foreach (var control in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await FrameCodec.WriteFrameAsync(stream, MessageType.BackendControl, sequence, CborCodec.Encode(control), ct).ConfigureAwait(false);
                sequence++;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ProtocolException)
        {
            // Connection closed.
        }
    }

    private async Task BackendReaderAsync(NetworkStream stream, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                Frame frame;
                try
                {
                    frame = await FrameCodec.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                }
                catch (DisconnectedException)
                {
                    return;
                }

                if (frame.Type == MessageType.TrackerAdded)
                {
                    HandleTrackerAdded(CborCodec.DecodeTrackerAdded(frame.Payload));
                }
                else if (frame.Type == MessageType.BackendTrackerPose)
                {
                    await HandleBackendPoseAsync(BackendTrackerPose.Decode(frame.Payload)).ConfigureAwait(false);
                }
                else if (frame.Type == MessageType.BackendTrackerState)
                {
                    HandleBackendState(CborCodec.DecodeBackendTrackerState(frame.Payload));
                }
                else if (frame.Type == MessageType.BackendTrackerRemoved)
                {
                    HandleBackendRemoved(CborCodec.DecodeBackendTrackerRemoved(frame.Payload));
                }
                else if (frame.Type == MessageType.SourceInfo)
                {
                    _registry.RegisterSource(CborCodec.DecodeSourceInfo(frame.Payload));
                    BroadcastList();
                }
                else if (frame.Type == MessageType.BackendBye)
                {
                    return;
                }
                else
                {
                    Log.Debug($"ignoring backend message {frame.Type}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Connection closed or hub shutting down.
        }
        catch (Exception ex) when (ex is ProtocolException or System.Formats.Cbor.CborContentException or InvalidOperationException or OverflowException)
        {
            Log.Debug($"backend protocol error: {ex.Message}");
        }
    }

    private void HandleTrackerAdded(TrackerAdded added)
    {
        var id = Registry.GlobalId(added.Source, added.Serial, added.BackendTrackerId);
        var prefs = _state.Prefs(id);
        var info = _registry.AddTracker(added, prefs);
        Log.Info($"tracker added index={info.Index} id={info.Id} source={info.Source}");
        BroadcastList();
    }

    private async Task HandleBackendPoseAsync(BackendTrackerPose pose)
    {
        if (pose.Connected)
        {
            if (_registry.MarkConnected(pose.BackendTrackerId) is { } connected)
                BroadcastState(connected);
            _registry.TouchPose(pose.BackendTrackerId, pose.TimeNs);
        }

        var index = _registry.IndexForBackendId(pose.BackendTrackerId);
        if (index is null)
            return;

        if (!_registry.IsEnabledIndex(index.Value))
            return;

        if (!pose.Pose.IsValid)
        {
            Log.Debug($"dropping invalid pose index={index.Value}");
            return;
        }

        var group = _registry.GroupForIndex(index.Value) ?? "";
        var trackerId = _registry.TrackerIdForIndex(index.Value) ?? "";

        var status = await _calibration.OnTrackerPoseAsync(group, trackerId, pose.Pose, pose.TimeNs).ConfigureAwait(false);
        if (status is not null)
            _events.Publish(new CalibrationStatusEvent(status));

        var transform = _calibration.GetTransform(group);
        Pose calibratedPose;
        System.Numerics.Vector3 linearVelocity;
        System.Numerics.Vector3 angularVelocity;
        if (transform is { } t)
        {
            calibratedPose = t.ApplyPose(pose.Pose);
            linearVelocity = t.RotateVector(pose.LinearVelocity);
            angularVelocity = t.RotateVector(pose.AngularVelocity);
        }
        else
        {
            calibratedPose = pose.Pose;
            linearVelocity = pose.LinearVelocity;
            angularVelocity = pose.AngularVelocity;
        }

        var trackerPose = new TrackerPose(
            index.Value,
            pose.TimeNs,
            calibratedPose,
            linearVelocity,
            angularVelocity,
            pose.Battery,
            pose.Connected,
            pose.Enabled);
        _events.Publish(new TrackerPoseEvent(trackerPose));
    }

    private void HandleBackendState(BackendTrackerState state)
    {
        if (_registry.UpdateState(state.BackendTrackerId, state.Connected, state.Battery) is { } info)
            BroadcastState(info);
    }

    private void HandleBackendRemoved(BackendTrackerRemoved removed)
    {
        if (_registry.MarkBackendTrackerDisconnected(removed.BackendTrackerId) is { } info)
        {
            BroadcastState(info);
            BroadcastList();
        }
    }

    private async Task SweepStaleAsync(CancellationToken ct)
    {
        const long timeoutNs = 1_000_000_000L;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                foreach (var info in _registry.StaleTrackers(Native.MonotonicNs(), timeoutNs))
                {
                    Log.Debug($"tracker pose timed out id={info.Id}");
                    BroadcastState(info);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    // ------------------------------------------------------------------ helpers

    private void BroadcastState(TrackerInfo info)
    {
        var update = new TrackerStateUpdate
        {
            Index = info.Index,
            Id = info.Id,
            Connected = info.Connected,
            Enabled = info.Enabled,
            Battery = info.Battery,
            State = info.Connected ? "connected" : "disconnected",
            Role = info.Role,
        };
        _events.Publish(new TrackerStateEvent(update));
    }

    private void BroadcastList()
    {
        _events.Publish(new TrackerListEvent(_registry.List()));
    }

    private static async Task<ulong> SendCborDirectAsync(NetworkStream stream, ulong sequence, MessageType type, byte[] payload, CancellationToken ct)
    {
        await FrameCodec.WriteFrameAsync(stream, type, sequence, payload, ct).ConfigureAwait(false);
        return sequence + 1;
    }

    private static async Task SendProtocolErrorAsync(NetworkStream stream, MessageType type, string code, string message, bool fatal, CancellationToken ct)
    {
        var error = new ErrorPayload { Code = code, Message = message, Fatal = fatal };
        await FrameCodec.WriteFrameAsync(stream, type, 0, CborCodec.Encode(error), ct).ConfigureAwait(false);
    }

    private static async Task IgnoreAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Connection tasks are expected to fail when the peer goes away.
        }
    }

    private static ErrorPayload UnknownTracker(string id) => new()
    {
        Code = "unknown_tracker",
        Message = $"unknown tracker {id}",
        Fatal = false,
    };
}
