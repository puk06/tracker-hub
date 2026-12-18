using System.Globalization;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels.Component;

/// <summary>One calibration group's progress, state, and message.</summary>
public sealed partial class CalibrationItemViewModel : ViewModelBase
{
    public string Group { get; }

    [Reactive] public partial string State { get; private set; } = string.Empty;
    [Reactive] public partial string Message { get; private set; } = string.Empty;
    [Reactive] public partial string Counts { get; private set; } = string.Empty;
    [Reactive] public partial string Deviation { get; private set; } = string.Empty;
    [Reactive] public partial double Progress { get; private set; }
    [Reactive] public partial bool IsCalibrated { get; private set; }
    [Reactive] public partial bool IsCalibrating { get; private set; }
    [Reactive] public partial bool IsDegraded { get; private set; }
    [Reactive] public partial bool IsFailed { get; private set; }

    public string StateText => State.ToUpperInvariant();

    public string ProgressPercent => string.Create(CultureInfo.InvariantCulture, $"{Progress * 100.0:F0}%");

    public bool HasDeviation => !string.IsNullOrEmpty(Deviation);

    public CalibrationItemViewModel(CalibrationStatus status)
    {
        Group = status.Group;

        this.WhenAnyValue(x => x.State).Subscribe(_ => this.RaisePropertyChanged(nameof(StateText)));
        this.WhenAnyValue(x => x.Progress).Subscribe(_ => this.RaisePropertyChanged(nameof(ProgressPercent)));
        this.WhenAnyValue(x => x.Deviation).Subscribe(_ => this.RaisePropertyChanged(nameof(HasDeviation)));

        Update(status);
    }

    public void Update(CalibrationStatus status)
    {
        State = status.State;
        Progress = Math.Clamp(status.Progress, 0.0, 1.0);
        Counts = string.Create(CultureInfo.InvariantCulture, $"{status.Samples}/{status.Required}");
        Deviation = status.DeviationM > 0.0f || status.DeviationDeg > 0.0f
            ? string.Create(CultureInfo.InvariantCulture, $"{status.DeviationM * 100.0f:F2} cm / {status.DeviationDeg:F1} deg")
            : string.Empty;
        Message = status.Message;
        IsCalibrated = status.State == "calibrated";
        IsCalibrating = status.State == "calibrating";
        IsDegraded = status.State == "degraded";
        IsFailed = status.State == "failed";
    }
}
