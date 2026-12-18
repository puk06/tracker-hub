using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels;

public sealed class MainWindowViewModel : ObservableObject, IDisposable
{
    public const string ClientVersion = "0.1.0";

    private static readonly string[] KnownRoles =
    [
        "none", "hip", "waist", "chest", "left_foot", "right_foot",
        "left_knee", "right_knee", "left_elbow", "right_elbow",
        "left_shoulder", "right_shoulder", "camera", "prop",
    ];

    private readonly HubClient _client;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _runTask;
    private readonly Dictionary<ushort, TrackerItem> _trackerByIndex = new();
    private readonly Dictionary<string, CalibrationItem> _calibrationByGroup = new(StringComparer.Ordinal);

    private HubSnapshot _snapshot = new(
        false, null, "connecting", [], new Dictionary<ushort, PoseSample>(),
        new Dictionary<string, CalibrationStatus>(), null);
    private string _lastReference = "hmd";
    private bool _syncingRole;

    private TrackerItem? _selectedTracker;
    private bool _isConnected;
    private string _connectionText = "disconnected";
    private string _versionText = "";
    private string _sessionText = "";
    private string _hubMessage = "";
    private decimal? _samplesValue = SamplesSettings.Default;
    private bool _continuous;
    private string _statusMessage = "ready";
    private bool _hasSelection;
    private bool _hasPose;
    private string _posePositionText = "";
    private string _poseOrientationText = "";
    private string _poseAgeText = "";
    private string _poseFlagsText = "";
    private bool _hasReference;
    private string _hmdText = "-";
    private string _leftText = "-";
    private string _rightText = "-";
    private string _hmdCompareText = "";
    private string _leftCompareText = "";
    private string _rightCompareText = "";
    private string? _selectedRole;
    private string _socketPath;

    public MainWindowViewModel(string socketPath)
    {
        _socketPath = socketPath;
        _samplesValue = SamplesSettings.Load();
        _client = new HubClient(socketPath, "tracker-hub-gui", ClientVersion, poses: true, features: ["reference_frames"]);
        _hubMessage = $"connecting to {socketPath}";
        _runTask = Task.Run(() => _client.RunAsync(_cts.Token));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    public ObservableCollection<TrackerItem> Trackers { get; } = [];

    public ObservableCollection<CalibrationItem> Calibrations { get; } = [];

    public IReadOnlyList<string> Roles => KnownRoles;

    public TrackerItem? SelectedTracker
    {
        get => _selectedTracker;
        set
        {
            if (SetProperty(ref _selectedTracker, value))
                UpdateDetails();
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(CanAct));
                OnPropertyChanged(nameof(CanPowerOff));
                OnPropertyChanged(nameof(ShowDisconnectedBanner));
            }
        }
    }

    public bool ShowDisconnectedBanner => !_isConnected;

    public string SelectedName => _selectedTracker?.Name ?? "No tracker selected";

    public string ConnectionText { get => _connectionText; private set => SetProperty(ref _connectionText, value); }

    public string VersionText { get => _versionText; private set => SetProperty(ref _versionText, value); }

    public string SessionText { get => _sessionText; private set => SetProperty(ref _sessionText, value); }

    public string HubMessage
    {
        get => _hubMessage;
        private set
        {
            if (SetProperty(ref _hubMessage, value))
                OnPropertyChanged(nameof(FooterText));
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
                OnPropertyChanged(nameof(FooterText));
        }
    }

    public string FooterText => $"status: {_statusMessage}   |   hub: {_hubMessage}";

    public decimal? SamplesValue
    {
        get => _samplesValue;
        set
        {
            var requested = value is null ? SamplesSettings.Default : (int)Math.Round(value.Value);
            var clamped = (decimal)SamplesSettings.Clamp(requested);
            if (SetProperty(ref _samplesValue, clamped))
                SamplesSettings.Save((int)clamped);
        }
    }

    public bool Continuous { get => _continuous; set => SetProperty(ref _continuous, value); }

    public bool HasSelection
    {
        get => _hasSelection;
        private set
        {
            if (SetProperty(ref _hasSelection, value))
                OnPropertyChanged(nameof(CanAct));
        }
    }

    public bool CanAct => _hasSelection && _isConnected;

    public bool CanPowerOff => _hasSelection && _isConnected && _selectedTracker?.HasPower == true;

    public bool HasPose { get => _hasPose; private set => SetProperty(ref _hasPose, value); }

    public string PosePositionText { get => _posePositionText; private set => SetProperty(ref _posePositionText, value); }

    public string PoseOrientationText { get => _poseOrientationText; private set => SetProperty(ref _poseOrientationText, value); }

    public string PoseAgeText { get => _poseAgeText; private set => SetProperty(ref _poseAgeText, value); }

    public string PoseFlagsText { get => _poseFlagsText; private set => SetProperty(ref _poseFlagsText, value); }

    public bool HasReference { get => _hasReference; private set => SetProperty(ref _hasReference, value); }

    public string HmdText { get => _hmdText; private set => SetProperty(ref _hmdText, value); }

    public string LeftText { get => _leftText; private set => SetProperty(ref _leftText, value); }

    public string RightText { get => _rightText; private set => SetProperty(ref _rightText, value); }

    public string HmdCompareText { get => _hmdCompareText; private set => SetProperty(ref _hmdCompareText, value); }

    public string LeftCompareText { get => _leftCompareText; private set => SetProperty(ref _leftCompareText, value); }

    public string RightCompareText { get => _rightCompareText; private set => SetProperty(ref _rightCompareText, value); }

    public string? SelectedRole
    {
        get => _selectedRole;
        set => SetProperty(ref _selectedRole, value);
    }

    // ---------------------------------------------------------------- actions

    public void CalibrateHmd() => StartReference("hmd");

    public void CalibrateLeft() => StartReference("left_controller");

    public void CalibrateRight() => StartReference("right_controller");

    public void RefineOffset()
    {
        if (SelectedTracker is not { } tracker)
            return;
        Calibrate(tracker, _lastReference, "translation_only");
    }

    private void StartReference(string reference)
    {
        if (SelectedTracker is not { } tracker)
            return;
        Calibrate(tracker, reference, Continuous ? "continuous" : "one_shot");
    }

    private void Calibrate(TrackerItem tracker, string reference, string mode)
    {
        var samples = CurrentSamples();
        var group = GroupOf(tracker);
        _client.Calibrate(new Calibrate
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
        StatusMessage = mode switch
        {
            "continuous" => $"Continuous calibration for {tracker.Id} with {referenceName} (keep it attached and move; press Cancel to stop)",
            "translation_only" => $"Refining the offset of {tracker.Id} with {referenceName} (rotation kept, {samples} samples)",
            _ => $"Calibrating {tracker.Id} with {referenceName} ({samples} samples)",
        };
    }

    public void ToggleEnabled()
    {
        if (SelectedTracker is not { } tracker)
            return;
        _client.SetEnabled(tracker.Id, !tracker.Enabled);
        StatusMessage = $"{(tracker.Enabled ? "Disabling" : "Enabling")} {tracker.Id}";
    }

    public void CancelCalibration()
    {
        if (SelectedTracker is not { } tracker)
            return;
        var group = GroupOf(tracker);
        _client.CancelCalibration(group);
        StatusMessage = $"Cancelling calibration for {group}";
    }

    public void PowerOff()
    {
        if (SelectedTracker is not { } tracker)
            return;
        _client.SetPower(tracker.Id, "off");
        StatusMessage = $"Power off requested for {tracker.Id}";
    }

    public void SelectRelative(int offset)
    {
        if (Trackers.Count == 0)
            return;
        var index = SelectedTracker is null ? 0 : Trackers.IndexOf(SelectedTracker) + offset;
        SelectedTracker = Trackers[Math.Clamp(index, 0, Trackers.Count - 1)];
    }

    public void AdjustSamples(int delta)
    {
        SamplesValue = SamplesSettings.Clamp(CurrentSamples() + delta);
        StatusMessage = $"Samples set to {CurrentSamples()}";
    }

    /// <summary>Called when the user picks a role in the ComboBox.</summary>
    public void ApplyRole(string role)
    {
        if (_syncingRole || SelectedTracker is not { } tracker || role == tracker.Role)
            return;
        _client.SetRole(tracker.Id, role);
        StatusMessage = $"Setting role of {tracker.Id} to {role}";
    }

    private int CurrentSamples() => SamplesSettings.Clamp((int)(_samplesValue ?? SamplesSettings.Default));

    private static string GroupOf(TrackerItem tracker) => string.IsNullOrEmpty(tracker.Group) ? tracker.Source : tracker.Group;

    private static string ReferenceName(string reference) => reference switch
    {
        "left_controller" or "left" => "the left controller",
        "right_controller" or "right" => "the right controller",
        _ => "the HMD",
    };

    // ---------------------------------------------------------------- refresh

    private void Refresh()
    {
        var snapshot = _client.Snapshot();
        _snapshot = snapshot;

        if (IsConnected != snapshot.Connected)
        {
            IsConnected = snapshot.Connected;
            ConnectionText = snapshot.Connected ? "connected" : "disconnected";
        }

        if (snapshot.Welcome is { } welcome)
        {
            VersionText = $"v{welcome.ServerVersion}";
            var shortSession = welcome.SessionId.Split('-')[0];
            SessionText = $"session {shortSession}";
        }

        HubMessage = snapshot.Message;

        // Trackers: update in place, add new, remove missing.
        var seen = new HashSet<ushort>();
        foreach (var info in snapshot.Trackers)
        {
            seen.Add(info.Index);
            if (_trackerByIndex.TryGetValue(info.Index, out var existing))
            {
                existing.Update(info);
            }
            else
            {
                var item = new TrackerItem(info);
                _trackerByIndex[info.Index] = item;
                InsertSorted(Trackers, item);
            }
        }

        foreach (var index in _trackerByIndex.Keys.Where(index => !seen.Contains(index)).ToList())
        {
            var item = _trackerByIndex[index];
            _trackerByIndex.Remove(index);
            Trackers.Remove(item);
            if (ReferenceEquals(SelectedTracker, item))
                SelectedTracker = null;
        }

        if (SelectedTracker is null && Trackers.Count > 0)
            SelectedTracker = Trackers[0];

        // Calibration groups.
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (group, status) in snapshot.Calibrations)
        {
            seenGroups.Add(group);
            if (_calibrationByGroup.TryGetValue(group, out var existing))
            {
                existing.Update(status);
            }
            else
            {
                var item = new CalibrationItem(status);
                _calibrationByGroup[group] = item;
                InsertCalibrationSorted(item);
            }
        }

        foreach (var group in _calibrationByGroup.Keys.Where(group => !seenGroups.Contains(group)).ToList())
        {
            var item = _calibrationByGroup[group];
            _calibrationByGroup.Remove(group);
            Calibrations.Remove(item);
        }

        UpdateDetails();
    }

    private static void InsertSorted(ObservableCollection<TrackerItem> items, TrackerItem item)
    {
        var position = 0;
        while (position < items.Count && items[position].IndexValue < item.IndexValue)
            position++;
        items.Insert(position, item);
    }

    private void InsertCalibrationSorted(CalibrationItem item)
    {
        var position = 0;
        while (position < Calibrations.Count && string.CompareOrdinal(Calibrations[position].Group, item.Group) < 0)
            position++;
        Calibrations.Insert(position, item);
    }

    private void UpdateDetails()
    {
        var tracker = SelectedTracker;
        var snapshot = _snapshot;
        OnPropertyChanged(nameof(CanAct));
        OnPropertyChanged(nameof(CanPowerOff));
        OnPropertyChanged(nameof(SelectedName));

        if (tracker is null)
        {
            HasSelection = false;
            HasPose = false;
            HasReference = false;
            PosePositionText = "";
            PoseOrientationText = "";
            PoseAgeText = "";
            PoseFlagsText = "";
            HmdText = "-";
            LeftText = "-";
            RightText = "-";
            HmdCompareText = "";
            LeftCompareText = "";
            RightCompareText = "";
            SetSelectedRoleSilently(null);
            return;
        }

        HasSelection = true;
        SetSelectedRoleSilently(KnownRoles.Contains(tracker.Role) ? tracker.Role : null);

        if (snapshot.Poses.TryGetValue(tracker.IndexValue, out var sample))
        {
            HasPose = true;
            var pose = sample.Pose.Pose;
            PosePositionText = string.Create(CultureInfo.InvariantCulture,
                $"x {pose.Position.X,7:F3}    y {pose.Position.Y,7:F3}    z {pose.Position.Z,7:F3}");
            PoseOrientationText = string.Create(CultureInfo.InvariantCulture,
                $"qx {pose.Orientation.X,6:F3}   qy {pose.Orientation.Y,6:F3}   qz {pose.Orientation.Z,6:F3}   qw {pose.Orientation.W,6:F3}");
            var age = Math.Max(0, MonotonicClock.NowMs() - sample.ReceivedMs) / 1000.0;
            PoseAgeText = string.Create(CultureInfo.InvariantCulture, $"({age:F1} s ago)");
            PoseFlagsText = DescribeFlags(pose.RelationFlags);
        }
        else
        {
            HasPose = false;
            PosePositionText = "";
            PoseOrientationText = "";
            PoseAgeText = "";
            PoseFlagsText = "";
        }

        if (snapshot.Reference is { } reference)
        {
            HasReference = true;
            Pose? selectedPose = snapshot.Poses.TryGetValue(tracker.IndexValue, out var poseSample) ? poseSample.Pose.Pose : null;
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
        else
        {
            HasReference = false;
            HmdText = "-";
            LeftText = "-";
            RightText = "-";
            HmdCompareText = "";
            LeftCompareText = "";
            RightCompareText = "";
        }
    }

    private void SetSelectedRoleSilently(string? role)
    {
        _syncingRole = true;
        try
        {
            SelectedRole = role;
        }
        finally
        {
            _syncingRole = false;
        }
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
            return "";
        var distance = Vector3.Distance(pose.Position, reference.Position);
        var angle = QuaternionAngle(pose.Orientation, reference.Orientation);
        return string.Create(CultureInfo.InvariantCulture, $"selected vs {name}: {distance:F3} m / {angle:F1} deg");
    }

    private static float QuaternionAngle(Quaternion a, Quaternion b)
    {
        var dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
        return 2.0f * MathF.Acos(Math.Clamp(MathF.Abs(dot), 0.0f, 1.0f)) * (180.0f / MathF.PI);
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

    public void Dispose()
    {
        _timer.Stop();
        _cts.Cancel();
        try
        {
            _runTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Client stopped.
        }

        _cts.Dispose();
        _client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
