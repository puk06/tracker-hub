using TrackerHub.Protocol;

namespace TrackerHub.Core;

/// <summary>The in-memory tracker registry.</summary>
public sealed class Registry
{
    public sealed record Source(
        string Id,
        string Kind,
        string DisplayName,
        string? SpaceFingerprint,
        IReadOnlyList<string> Capabilities);

    public sealed record Tracker(
        ushort Index,
        string Id,
        string SourceId,
        uint BackendTrackerId,
        string Name,
        string Serial,
        string Model,
        string Role,
        bool Connected,
        bool Enabled,
        byte? Battery,
        IReadOnlyList<string> Capabilities,
        string Group,
        long LastUpdateNs)
    {
        public TrackerInfo ToInfo() => new()
        {
            Index = Index,
            Id = Id,
            Source = SourceId,
            Name = Name,
            Serial = Serial,
            Model = Model,
            Role = Role,
            Connected = Connected,
            Enabled = Enabled,
            Battery = Battery,
            Capabilities = Capabilities,
            Group = Group,
        };
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Source> _sources = new();
    private readonly Dictionary<string, Tracker> _trackers = new();
    private readonly Dictionary<uint, string> _byBackendId = new();
    private readonly Dictionary<ushort, string> _byIndex = new();
    private ushort _nextIndex;

    public void RegisterSource(SourceInfo source)
    {
        lock (_lock)
        {
            _sources[source.Id] = new Source(source.Id, source.Kind, source.DisplayName, source.SpaceFingerprint, source.Capabilities);
        }
    }

    public static string GlobalId(string source, string? serial, uint backendTrackerId)
        => !string.IsNullOrEmpty(serial) ? $"{source}/{serial}" : $"{source}/id-{backendTrackerId}";

    public TrackerInfo AddTracker(TrackerAdded added, TrackerPrefs prefs)
    {
        lock (_lock)
        {
            var id = GlobalId(added.Source, added.Serial, added.BackendTrackerId);
            var index = _trackers.TryGetValue(id, out var existing) ? existing.Index : AllocateIndexLocked();

            // If a tracker reconnects with a different SDK id, move the mapping.
            foreach (var key in _byBackendId.Where(pair => pair.Value == id).Select(pair => pair.Key).ToList())
                _byBackendId.Remove(key);
            _byBackendId[added.BackendTrackerId] = id;
            _byIndex[index] = id;

            var tracker = new Tracker(
                Index: index,
                Id: id,
                SourceId: added.Source,
                BackendTrackerId: added.BackendTrackerId,
                Name: added.Name,
                Serial: added.Serial ?? "",
                Model: added.Model ?? "",
                Role: prefs.Role,
                Connected: true,
                Enabled: prefs.Enabled,
                Battery: added.Battery,
                Capabilities: added.Capabilities,
                Group: added.Source,
                LastUpdateNs: 0);

            _trackers[id] = tracker;
            return tracker.ToInfo();
        }
    }

    public TrackerInfo? UpdateState(uint backendTrackerId, bool connected, byte? battery)
    {
        lock (_lock)
        {
            if (!_byBackendId.TryGetValue(backendTrackerId, out var id) || !_trackers.TryGetValue(id, out var tracker))
                return null;

            var updated = tracker with { Connected = connected, Battery = battery ?? tracker.Battery };
            _trackers[id] = updated;
            return updated.ToInfo();
        }
    }

    public void TouchPose(uint backendTrackerId, long timeNs)
    {
        lock (_lock)
        {
            if (!_byBackendId.TryGetValue(backendTrackerId, out var id) || !_trackers.TryGetValue(id, out var tracker))
                return;
            _trackers[id] = tracker with { LastUpdateNs = timeNs };
        }
    }

    /// <summary>Marks a tracker connected if a pose arrives after a stale timeout. Returns info only when the state changed.</summary>
    public TrackerInfo? MarkConnected(uint backendTrackerId)
    {
        lock (_lock)
        {
            if (!_byBackendId.TryGetValue(backendTrackerId, out var id) || !_trackers.TryGetValue(id, out var tracker))
                return null;
            if (tracker.Connected)
                return null;

            var updated = tracker with { Connected = true };
            _trackers[id] = updated;
            return updated.ToInfo();
        }
    }

    public List<TrackerInfo> StaleTrackers(long nowNs, long timeoutNs)
    {
        lock (_lock)
        {
            var changed = new List<TrackerInfo>();
            foreach (var (id, tracker) in _trackers.ToList())
            {
                if (!tracker.Connected || tracker.LastUpdateNs == 0)
                    continue;
                if (nowNs - tracker.LastUpdateNs > timeoutNs)
                {
                    var updated = tracker with { Connected = false };
                    _trackers[id] = updated;
                    changed.Add(updated.ToInfo());
                }
            }

            return changed;
        }
    }

    public TrackerInfo? MarkBackendTrackerDisconnected(uint backendTrackerId)
    {
        lock (_lock)
        {
            if (!_byBackendId.TryGetValue(backendTrackerId, out var id) || !_trackers.TryGetValue(id, out var tracker))
                return null;
            var updated = tracker with { Connected = false };
            _trackers[id] = updated;
            return updated.ToInfo();
        }
    }

    public List<TrackerInfo> MarkSourceDisconnected(string sourceId)
    {
        lock (_lock)
        {
            var changed = new List<TrackerInfo>();
            foreach (var (id, tracker) in _trackers.ToList())
            {
                if (tracker.SourceId != sourceId || !tracker.Connected)
                    continue;
                var updated = tracker with { Connected = false };
                _trackers[id] = updated;
                changed.Add(updated.ToInfo());
            }

            return changed;
        }
    }

    public TrackerInfo? SetEnabled(string id, bool enabled)
    {
        lock (_lock)
        {
            if (!_trackers.TryGetValue(id, out var tracker))
                return null;
            var updated = tracker with { Enabled = enabled };
            _trackers[id] = updated;
            return updated.ToInfo();
        }
    }

    public TrackerInfo? SetRole(string id, string role)
    {
        lock (_lock)
        {
            if (!_trackers.TryGetValue(id, out var tracker))
                return null;
            var updated = tracker with { Role = role };
            _trackers[id] = updated;
            return updated.ToInfo();
        }
    }

    public Tracker? Get(string id)
    {
        lock (_lock)
            return _trackers.TryGetValue(id, out var tracker) ? tracker : null;
    }

    public List<TrackerInfo> List()
    {
        lock (_lock)
            return _trackers.Values.OrderBy(tracker => tracker.Index).Select(tracker => tracker.ToInfo()).ToList();
    }

    public ushort? IndexForBackendId(uint backendTrackerId)
    {
        lock (_lock)
        {
            if (!_byBackendId.TryGetValue(backendTrackerId, out var id) || !_trackers.TryGetValue(id, out var tracker))
                return null;
            return tracker.Index;
        }
    }

    public bool IsEnabledIndex(ushort index)
    {
        lock (_lock)
        {
            return _byIndex.TryGetValue(index, out var id) && _trackers.TryGetValue(id, out var tracker) && tracker.Enabled;
        }
    }

    public string? GroupForIndex(ushort index)
    {
        lock (_lock)
        {
            return _byIndex.TryGetValue(index, out var id) && _trackers.TryGetValue(id, out var tracker) ? tracker.Group : null;
        }
    }

    public string? TrackerIdForIndex(ushort index)
    {
        lock (_lock)
            return _byIndex.TryGetValue(index, out var id) ? id : null;
    }

    private ushort AllocateIndexLocked()
    {
        // Mirror the Rust allocator: the next_index counter wraps and scans.
        var attempts = 0;
        while (attempts <= ushort.MaxValue)
        {
            var index = _nextIndex;
            _nextIndex = unchecked((ushort)(_nextIndex + 1));
            if (!_byIndex.ContainsKey(index))
                return index;
            attempts++;
        }

        for (var candidate = 0; candidate <= ushort.MaxValue; candidate++)
        {
            if (!_byIndex.ContainsKey((ushort)candidate))
                return (ushort)candidate;
        }

        throw new InvalidOperationException("tracker index space exhausted");
    }
}
