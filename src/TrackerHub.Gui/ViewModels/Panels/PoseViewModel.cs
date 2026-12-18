using System.Globalization;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Client;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Component;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels.Panels;

/// <summary>Live pose of the selected tracker.</summary>
public sealed partial class PoseViewModel : ViewModelBase, IDisposable
{
    private readonly IDisposable _subscription;

    [Reactive] public partial bool HasPose { get; private set; }
    [Reactive] public partial string PositionText { get; private set; } = string.Empty;
    [Reactive] public partial string OrientationText { get; private set; } = string.Empty;
    [Reactive] public partial string AgeText { get; private set; } = string.Empty;
    [Reactive] public partial string FlagsText { get; private set; } = string.Empty;

    public PoseViewModel(HubConnectionService hub, TrackerListViewModel trackerList)
    {
        var selected = trackerList.WhenAnyValue(x => x.SelectedTracker).StartWith(trackerList.SelectedTracker);
        _subscription = hub.Snapshots
            .CombineLatest(selected, (snapshot, tracker) => (snapshot, tracker))
            .Subscribe(pair => Apply(pair.snapshot, pair.tracker));
    }

    private void Apply(HubSnapshot snapshot, TrackerItemViewModel? tracker)
    {
        if (tracker is null || !snapshot.Poses.TryGetValue(tracker.Index, out var sample))
        {
            HasPose = false;
            PositionText = string.Empty;
            OrientationText = string.Empty;
            AgeText = string.Empty;
            FlagsText = string.Empty;
            return;
        }

        var pose = sample.Pose.Pose;
        HasPose = true;
        PositionText = string.Create(CultureInfo.InvariantCulture,
            $"x {pose.Position.X,7:F3}    y {pose.Position.Y,7:F3}    z {pose.Position.Z,7:F3}");
        OrientationText = string.Create(CultureInfo.InvariantCulture,
            $"qx {pose.Orientation.X,6:F3}   qy {pose.Orientation.Y,6:F3}   qz {pose.Orientation.Z,6:F3}   qw {pose.Orientation.W,6:F3}");
        var age = Math.Max(0, MonotonicClock.NowMs() - sample.ReceivedMs) / 1000.0;
        AgeText = string.Create(CultureInfo.InvariantCulture, $"({age:F1} s ago)");
        FlagsText = DescribeFlags(pose.RelationFlags);
    }

    private static string DescribeFlags(uint flags)
    {
        var parts = new List<string>();
        if ((flags & PoseFlags.PositionValid) != 0) parts.Add("position");
        if ((flags & PoseFlags.OrientationValid) != 0) parts.Add("orientation");
        if ((flags & PoseFlags.PositionTracked) != 0) parts.Add("position tracked");
        if ((flags & PoseFlags.OrientationTracked) != 0) parts.Add("orientation tracked");
        return parts.Count == 0 ? "no valid data" : string.Join(", ", parts);
    }

    public void Dispose() => _subscription.Dispose();
}
