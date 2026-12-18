using TrackerHub.Core;
using TrackerHub.Protocol;
using Xunit;

namespace TrackerHub.Core.Tests;

public class RegistryTests
{
    private static TrackerAdded Added(uint id, string serial) => new()
    {
        Source = "test:default",
        BackendTrackerId = id,
        Serial = serial,
        Name = $"Tracker {serial}",
        Model = null,
        Battery = 90,
        Capabilities = [],
    };

    [Fact]
    public void AssignsStableIndices()
    {
        var registry = new Registry();
        var a = registry.AddTracker(Added(1, "A"), TrackerPrefs.Default);
        var b = registry.AddTracker(Added(2, "B"), TrackerPrefs.Default);
        Assert.NotEqual(a.Index, b.Index);

        // The same tracker reconnects with a different backend id.
        var a2 = registry.AddTracker(Added(7, "A"), TrackerPrefs.Default);
        Assert.Equal(a.Index, a2.Index);
        Assert.Equal(a2.Index, registry.IndexForBackendId(7));
        Assert.Null(registry.IndexForBackendId(1));
    }

    [Fact]
    public void BuildsGlobalIds()
    {
        Assert.Equal("vut:default/ABC123", Registry.GlobalId("vut:default", "ABC123", 3));
        Assert.Equal("vut:default/id-3", Registry.GlobalId("vut:default", null, 3));
        Assert.Equal("vut:default/id-3", Registry.GlobalId("vut:default", "", 3));
    }

    [Fact]
    public void MarksSourceDisconnected()
    {
        var registry = new Registry();
        registry.AddTracker(Added(1, "A"), TrackerPrefs.Default);
        var changed = registry.MarkSourceDisconnected("test:default");
        Assert.Single(changed);
        Assert.False(changed[0].Connected);
        Assert.Empty(registry.MarkSourceDisconnected("test:default"));
    }

    [Fact]
    public void MarksStaleTrackersDisconnected()
    {
        var registry = new Registry();
        registry.AddTracker(Added(1, "A"), TrackerPrefs.Default);
        registry.TouchPose(1, 1_000);

        var changed = registry.StaleTrackers(2_000_000_000, 1_000_000_000);
        Assert.Single(changed);
        Assert.False(changed[0].Connected);
        Assert.Empty(registry.StaleTrackers(3_000_000_000, 1_000_000_000));

        var revived = registry.MarkConnected(1);
        Assert.NotNull(revived);
        Assert.True(revived!.Connected);
        Assert.Null(registry.MarkConnected(1));
    }

    [Fact]
    public void AppliesPreferencesAndUpdates()
    {
        var registry = new Registry();
        var info = registry.AddTracker(Added(3, "X"), new TrackerPrefs(false, "waist"));
        Assert.False(info.Enabled);
        Assert.Equal("waist", info.Role);
        Assert.True(info.Connected);
        Assert.Equal("test:default", info.Group);
        Assert.Equal((ushort)0, info.Index);

        Assert.True(registry.SetEnabled(info.Id, true)!.Enabled);
        Assert.Equal("left_foot", registry.SetRole(info.Id, "left_foot")!.Role);
        Assert.True(registry.IsEnabledIndex(info.Index));
        Assert.Equal("left_foot", registry.Get(info.Id)!.Role);
        Assert.Equal("test:default", registry.GroupForIndex(info.Index));
        Assert.Equal(info.Id, registry.TrackerIdForIndex(info.Index));
        Assert.Null(registry.SetEnabled("missing", true));

        var updated = registry.UpdateState(3, false, 42)!;
        Assert.False(updated.Connected);
        Assert.Equal((byte)42, updated.Battery);
        var keptBattery = registry.UpdateState(3, true, null)!;
        Assert.True(keptBattery.Connected);
        Assert.Equal((byte)42, keptBattery.Battery);
        Assert.Null(registry.UpdateState(99, true, null));

        var removed = registry.MarkBackendTrackerDisconnected(3)!;
        Assert.False(removed.Connected);
        Assert.Null(registry.MarkBackendTrackerDisconnected(99));
    }
}
