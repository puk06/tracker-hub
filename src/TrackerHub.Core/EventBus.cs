using System.Threading.Channels;
using TrackerHub.Protocol;

namespace TrackerHub.Core;

public abstract record HubEvent;

public sealed record TrackerListEvent(IReadOnlyList<TrackerInfo> Trackers) : HubEvent;

public sealed record TrackerStateEvent(TrackerStateUpdate Update) : HubEvent;

public sealed record TrackerPoseEvent(TrackerPose Pose) : HubEvent;

public sealed record CalibrationStatusEvent(CalibrationStatus Status) : HubEvent;

public sealed record ReferenceFrameEvent(ReferenceFrame Frame) : HubEvent;

/// <summary>
/// In-process broadcast of hub events. Each consumer has a bounded queue; a
/// slow consumer is flagged as lagged so the hub can resend the tracker list,
/// mirroring tokio's broadcast channel with capacity 2048.
/// </summary>
public sealed class EventBus
{
    public const int Capacity = 2048;

    private readonly object _lock = new();
    private readonly List<Subscription> _subscriptions = new();

    public Subscription Subscribe()
    {
        var subscription = new Subscription(this);
        lock (_lock)
            _subscriptions.Add(subscription);
        return subscription;
    }

    public void Publish(HubEvent hubEvent)
    {
        Subscription[] subscriptions;
        lock (_lock)
            subscriptions = _subscriptions.ToArray();

        foreach (var subscription in subscriptions)
            subscription.TryPublish(hubEvent);
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_lock)
            _subscriptions.Remove(subscription);
    }

    public sealed class Subscription : IDisposable
    {
        private readonly EventBus _bus;
        private readonly Channel<HubEvent> _channel;
        private int _lagged;
        private int _disposed;

        internal Subscription(EventBus bus)
        {
            _bus = bus;
            _channel = Channel.CreateBounded<HubEvent>(new BoundedChannelOptions(Capacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        internal void TryPublish(HubEvent hubEvent)
        {
            if (!_channel.Writer.TryWrite(hubEvent))
                Interlocked.Exchange(ref _lagged, 1);
        }

        /// <summary>Returns true once if events were dropped since the last call.</summary>
        public bool ConsumeLagged() => Interlocked.Exchange(ref _lagged, 0) == 1;

        public IAsyncEnumerable<HubEvent> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);

        public ValueTask<bool> WaitToReadAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct);

        public bool TryRead(out HubEvent hubEvent) => _channel.Reader.TryRead(out hubEvent!);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _bus.Unsubscribe(this);
                _channel.Writer.TryComplete();
            }
        }
    }
}
