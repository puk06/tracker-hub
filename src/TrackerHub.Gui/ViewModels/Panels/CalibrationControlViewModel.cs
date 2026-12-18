using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Client;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Component;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels.Panels;

/// <summary>Calibration inputs (samples, continuous) and calibration commands.</summary>
public sealed partial class CalibrationControlViewModel : ViewModelBase, IDisposable
{
    private readonly HubConnectionService _hub;
    private readonly TrackerListViewModel _trackerList;
    private readonly Action<string> _setStatus;
    private readonly CompositeDisposable _subscriptions = new();
    private string _lastReference = "hmd";

    [Reactive] public partial decimal? Samples { get; set; } = SamplesSettings.Load();
    [Reactive] public partial bool Continuous { get; set; }
    [Reactive] public partial bool CanCalibrate { get; private set; }

    public IReactiveCommand CalibrateHmdCommand { get; }
    public IReactiveCommand CalibrateLeftCommand { get; }
    public IReactiveCommand CalibrateRightCommand { get; }
    public IReactiveCommand RefineOffsetCommand { get; }
    public IReactiveCommand CancelCommand { get; }

    public CalibrationControlViewModel(HubConnectionService hub, TrackerListViewModel trackerList, Action<string> setStatus)
    {
        _hub = hub;
        _trackerList = trackerList;
        _setStatus = setStatus;

        // Calibration buttons are enabled while connected and a tracker is selected.
        var connected = hub.Snapshots.Select(snapshot => snapshot.Connected).DistinctUntilChanged();
        var selected = trackerList.WhenAnyValue(x => x.SelectedTracker);
        _subscriptions.Add(connected
            .CombineLatest(selected, (isConnected, tracker) => isConnected && tracker is not null)
            .Subscribe(canCalibrate => CanCalibrate = canCalibrate));

        var canCalibrate = this.WhenAnyValue(x => x.CanCalibrate);
        CalibrateHmdCommand = ReactiveCommand.Create(() => StartReference("hmd"), canCalibrate);
        CalibrateLeftCommand = ReactiveCommand.Create(() => StartReference("left_controller"), canCalibrate);
        CalibrateRightCommand = ReactiveCommand.Create(() => StartReference("right_controller"), canCalibrate);
        RefineOffsetCommand = ReactiveCommand.Create(RefineOffset, canCalibrate);
        CancelCommand = ReactiveCommand.Create(Cancel, canCalibrate);

        // Samples are clamped to 50..5000 and persisted whenever they change.
        _subscriptions.Add(this.WhenAnyValue(x => x.Samples).Subscribe(OnSamplesChanged));
    }

    private void OnSamplesChanged(decimal? value)
    {
        var requested = value is null ? SamplesSettings.Default : (int)Math.Round(value.Value);
        var clamped = (decimal)SamplesSettings.Clamp(requested);
        if (value != clamped)
        {
            Samples = clamped;
            return;
        }

        SamplesSettings.Save((int)clamped);
    }

    private int CurrentSamples() => SamplesSettings.Clamp((int)Math.Round(Samples ?? SamplesSettings.Default));

    public void AdjustSamples(int delta)
    {
        Samples = SamplesSettings.Clamp(CurrentSamples() + delta);
        _setStatus($"Samples set to {CurrentSamples()}");
    }

    private void StartReference(string reference)
    {
        if (_trackerList.SelectedTracker is not { } tracker)
            return;

        Calibrate(tracker, reference, Continuous ? "continuous" : "one_shot");
    }

    private void RefineOffset()
    {
        if (_trackerList.SelectedTracker is not { } tracker)
            return;

        Calibrate(tracker, _lastReference, "translation_only");
    }

    private void Calibrate(TrackerItemViewModel tracker, string reference, string mode)
    {
        var samples = CurrentSamples();
        var group = GroupOf(tracker);
        _hub.Calibrate(new Calibrate
        {
            Group = group,
            Tracker = tracker.Id,
            Reference = reference,
            Mode = mode,
            Samples = mode == "continuous" ? null : (uint)samples,
            Reset = false,
        });
        _lastReference = reference;

        var referenceName = ReferenceName(reference);
        _setStatus(mode switch
        {
            "continuous" => $"Continuous calibration for {tracker.Id} with {referenceName} (keep it attached and move; press Cancel to stop)",
            "translation_only" => $"Refining the offset of {tracker.Id} with {referenceName} (rotation kept, {samples} samples)",
            _ => $"Calibrating {tracker.Id} with {referenceName} ({samples} samples)",
        });
    }

    private void Cancel()
    {
        if (_trackerList.SelectedTracker is not { } tracker)
            return;

        var group = GroupOf(tracker);
        _hub.CancelCalibration(group);
        _setStatus($"Cancelling calibration for {group}");
    }

    private static string GroupOf(TrackerItemViewModel tracker)
        => string.IsNullOrEmpty(tracker.Group) ? tracker.Source : tracker.Group;

    private static string ReferenceName(string reference) => reference switch
    {
        "left_controller" or "left" => "the left controller",
        "right_controller" or "right" => "the right controller",
        _ => "the HMD",
    };

    public void Dispose() => _subscriptions.Dispose();
}
