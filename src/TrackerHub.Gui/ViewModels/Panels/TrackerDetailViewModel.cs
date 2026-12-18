using System.Reactive.Disposables;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Component;

namespace TrackerHub.Gui.ViewModels.Panels;

/// <summary>Selected tracker details, role editing, enable/disable, and power off.</summary>
public sealed partial class TrackerDetailViewModel : ViewModelBase, IDisposable
{
    private static readonly string[] KnownRoles =
    [
        "none", "hip", "waist", "chest", "left_foot", "right_foot",
        "left_knee", "right_knee", "left_elbow", "right_elbow",
        "left_shoulder", "right_shoulder", "camera", "prop",
    ];

    private readonly HubConnectionService _hub;
    private readonly Action<string> _setStatus;
    private readonly CompositeDisposable _subscriptions = new();
    private bool _syncingRole;

    [Reactive] public partial TrackerItemViewModel? Tracker { get; private set; }
    [Reactive] public partial string? SelectedRole { get; set; }
    [Reactive] public partial bool CanEdit { get; private set; }
    [Reactive] public partial bool CanPowerOff { get; private set; }

    public bool HasTracker => Tracker is not null;

    public IReadOnlyList<string> Roles => KnownRoles;

    public IReactiveCommand ToggleEnabledCommand { get; }
    public IReactiveCommand PowerOffCommand { get; }

    public TrackerDetailViewModel(HubConnectionService hub, TrackerListViewModel trackerList, Action<string> setStatus)
    {
        _hub = hub;
        _setStatus = setStatus;

        // Follow the tracker selection.
        _subscriptions.Add(trackerList.WhenAnyValue(x => x.SelectedTracker).Subscribe(tracker =>
        {
            Tracker = tracker;
            this.RaisePropertyChanged(nameof(HasTracker));
        }));

        // Keep the role picker in sync with the tracker's current role (also when it changes remotely).
        var roleChanges = Observable.Switch(this.WhenAnyValue(x => x.Tracker)
            .Select(tracker => tracker is null ? Observable.Return("none") : tracker.WhenAnyValue(x => x.Role)));
        _subscriptions.Add(roleChanges.Subscribe(role =>
        {
            _syncingRole = true;
            SelectedRole = KnownRoles.Contains(role) ? role : null;
            _syncingRole = false;
        }));

        // Picking a role in the ComboBox applies it immediately.
        _subscriptions.Add(this.WhenAnyValue(x => x.SelectedRole)
            .Where(role => !_syncingRole && role is not null)
            .Subscribe(role => ApplyRole(role!)));

        var connected = hub.Snapshots.Select(snapshot => snapshot.Connected).DistinctUntilChanged();
        var selected = trackerList.WhenAnyValue(x => x.SelectedTracker);

        _subscriptions.Add(connected
            .CombineLatest(selected, (isConnected, tracker) => isConnected && tracker is not null)
            .Subscribe(canEdit => CanEdit = canEdit));

        var selectedHasPower = Observable.Switch(selected
            .Select(tracker => tracker is null ? Observable.Return(false) : tracker.WhenAnyValue(x => x.HasPower)));
        _subscriptions.Add(connected
            .CombineLatest(selectedHasPower, (isConnected, hasPower) => isConnected && hasPower)
            .Subscribe(canPowerOff => CanPowerOff = canPowerOff));

        ToggleEnabledCommand = ReactiveCommand.Create(ToggleEnabled, this.WhenAnyValue(x => x.CanEdit));
        PowerOffCommand = ReactiveCommand.Create(PowerOff, this.WhenAnyValue(x => x.CanPowerOff));
    }

    private void ApplyRole(string role)
    {
        if (Tracker is not { } tracker || role == tracker.Role)
            return;

        _hub.SetRole(tracker.Id, role);
        _setStatus($"Setting role of {tracker.Id} to {role}");
    }

    private void ToggleEnabled()
    {
        if (Tracker is not { } tracker)
            return;

        _hub.SetEnabled(tracker.Id, !tracker.Enabled);
        _setStatus($"{(tracker.Enabled ? "Disabling" : "Enabling")} {tracker.Id}");
    }

    private void PowerOff()
    {
        if (Tracker is not { } tracker)
            return;

        _hub.SetPower(tracker.Id, "off");
        _setStatus($"Power off requested for {tracker.Id}");
    }

    public void Dispose() => _subscriptions.Dispose();
}
