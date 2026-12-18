using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels;

/// <summary>One calibration group's progress and state.</summary>
public sealed class CalibrationItem : ObservableObject
{
    public string Group { get; }

    private string _state = "";
    private string _message = "";
    private string _counts = "";
    private string _deviation = "";
    private double _progress;
    private bool _isCalibrated;
    private bool _isCalibrating;
    private bool _isDegraded;
    private bool _isFailed;

    public CalibrationItem(CalibrationStatus status)
    {
        Group = status.Group;
        Update(status);
    }

    public string State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
                OnPropertyChanged(nameof(StateText));
        }
    }

    public string StateText => _state.ToUpperInvariant();

    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    public string Counts { get => _counts; private set => SetProperty(ref _counts, value); }

    public string Deviation
    {
        get => _deviation;
        private set
        {
            if (SetProperty(ref _deviation, value))
                OnPropertyChanged(nameof(HasDeviation));
        }
    }

    public bool HasDeviation => !string.IsNullOrEmpty(_deviation);

    public double Progress
    {
        get => _progress;
        private set
        {
            if (SetProperty(ref _progress, value))
                OnPropertyChanged(nameof(ProgressPercent));
        }
    }

    public string ProgressPercent => string.Create(CultureInfo.InvariantCulture, $"{_progress * 100.0:F0}%");

    public bool IsCalibrated { get => _isCalibrated; private set => SetProperty(ref _isCalibrated, value); }

    public bool IsCalibrating { get => _isCalibrating; private set => SetProperty(ref _isCalibrating, value); }

    public bool IsDegraded { get => _isDegraded; private set => SetProperty(ref _isDegraded, value); }

    public bool IsFailed { get => _isFailed; private set => SetProperty(ref _isFailed, value); }

    public void Update(CalibrationStatus status)
    {
        State = status.State;
        Progress = Math.Clamp(status.Progress, 0.0, 1.0);
        Counts = $"{status.Samples}/{status.Required}";
        Deviation = status.DeviationM > 0.0f || status.DeviationDeg > 0.0f
            ? string.Create(CultureInfo.InvariantCulture, $"{status.DeviationM * 100.0f:F2} cm / {status.DeviationDeg:F1} deg")
            : "";
        Message = status.Message;
        IsCalibrated = status.State == "calibrated";
        IsCalibrating = status.State == "calibrating";
        IsDegraded = status.State == "degraded";
        IsFailed = status.State == "failed";
    }
}
