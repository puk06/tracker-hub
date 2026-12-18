using System.Globalization;
using System.Numerics;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Client;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Component;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels.Panels;

/// <summary>Reference device poses and how far the selected tracker is from them.</summary>
public sealed partial class ReferenceViewModel : ViewModelBase, IDisposable
{
    private readonly IDisposable _subscription;

    [Reactive] public partial bool HasReference { get; private set; }
    [Reactive] public partial string HmdText { get; private set; } = "-";
    [Reactive] public partial string LeftText { get; private set; } = "-";
    [Reactive] public partial string RightText { get; private set; } = "-";
    [Reactive] public partial string HmdCompareText { get; private set; } = string.Empty;
    [Reactive] public partial string LeftCompareText { get; private set; } = string.Empty;
    [Reactive] public partial string RightCompareText { get; private set; } = string.Empty;

    public ReferenceViewModel(HubConnectionService hub, TrackerListViewModel trackerList)
    {
        var selected = trackerList.WhenAnyValue(x => x.SelectedTracker).StartWith(trackerList.SelectedTracker);
        _subscription = hub.Snapshots
            .CombineLatest(selected, (snapshot, tracker) => (snapshot, tracker))
            .Subscribe(pair => Apply(pair.snapshot, pair.tracker));
    }

    private void Apply(HubSnapshot snapshot, TrackerItemViewModel? tracker)
    {
        if (snapshot.Reference is not { } reference)
        {
            HasReference = false;
            HmdText = "-";
            LeftText = "-";
            RightText = "-";
            HmdCompareText = string.Empty;
            LeftCompareText = string.Empty;
            RightCompareText = string.Empty;
            return;
        }

        HasReference = true;
        Pose? selectedPose = tracker is not null && snapshot.Poses.TryGetValue(tracker.Index, out var sample)
            ? sample.Pose.Pose
            : null;

        var hmdValid = (reference.Flags & ReferenceConstants.ReferenceFlagHmd) != 0;
        var leftValid = (reference.Flags & ReferenceConstants.ReferenceFlagLeft) != 0;
        var rightValid = (reference.Flags & ReferenceConstants.ReferenceFlagRight) != 0;

        HmdText = FormatReference(reference.Hmd, hmdValid);
        LeftText = FormatReference(reference.Left, leftValid);
        RightText = FormatReference(reference.Right, rightValid);
        HmdCompareText = CompareText("HMD", selectedPose, reference.Hmd, hmdValid);
        LeftCompareText = CompareText("left controller", selectedPose, reference.Left, leftValid);
        RightCompareText = CompareText("right controller", selectedPose, reference.Right, rightValid);
    }

    private static string FormatReference(Pose pose, bool valid)
    {
        if (!valid)
            return "-";

        return string.Create(CultureInfo.InvariantCulture, $"{pose.Position.X,6:F2} {pose.Position.Y,6:F2} {pose.Position.Z,6:F2}");
    }

    private static string CompareText(string name, Pose? selected, Pose reference, bool referenceValid)
    {
        if (selected is not { } pose || !referenceValid || !reference.IsValid || !pose.IsValid)
            return string.Empty;

        var distance = Vector3.Distance(pose.Position, reference.Position);
        var angle = QuaternionAngle(pose.Orientation, reference.Orientation);
        return string.Create(CultureInfo.InvariantCulture, $"selected vs {name}: {distance:F3} m / {angle:F1} deg");
    }

    private static float QuaternionAngle(Quaternion a, Quaternion b)
    {
        var dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        return 2.0f * MathF.Acos(Math.Clamp(MathF.Abs(dot), 0.0f, 1.0f)) * (180.0f / MathF.PI);
    }

    public void Dispose() => _subscription.Dispose();
}
