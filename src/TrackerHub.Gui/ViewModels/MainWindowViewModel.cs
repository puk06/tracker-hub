using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Client;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Panels;

namespace TrackerHub.Gui.ViewModels;

/// <summary>
/// Window-level ViewModel: connection header, status/footer text, keyboard
/// shortcuts, and the child ViewModels for each panel.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly HubConnectionService _hub;
    private readonly CompositeDisposable _subscriptions = new();

    [Reactive] public partial string VersionText { get; private set; } = string.Empty;
    [Reactive] public partial string SessionText { get; private set; } = string.Empty;
    [Reactive] public partial bool IsConnected { get; private set; }
    [Reactive] public partial string ConnectionText { get; private set; } = "disconnected";
    [Reactive] public partial string HubMessage { get; private set; } = string.Empty;
    [Reactive] public partial string StatusMessage { get; private set; } = "ready";

    public TrackerListViewModel TrackerListVM { get; }
    public CalibrationControlViewModel CalibrationVM { get; }
    public TrackerDetailViewModel DetailVM { get; }
    public PoseViewModel PoseVM { get; }
    public ReferenceViewModel ReferenceVM { get; }
    public CalibrationGroupsViewModel CalibrationGroupsVM { get; }

    /// <summary>Raised when the user presses q; the window closes itself.</summary>
    public event Action? CloseRequested;

    public MainWindowViewModel(HubConnectionService hub)
    {
        _hub = hub;

        // Child ViewModels share the same snapshot stream and the tracker selection.
        TrackerListVM = new TrackerListViewModel(hub);
        CalibrationVM = new CalibrationControlViewModel(hub, TrackerListVM, SetStatus);
        DetailVM = new TrackerDetailViewModel(hub, TrackerListVM, SetStatus);
        PoseVM = new PoseViewModel(hub, TrackerListVM);
        ReferenceVM = new ReferenceViewModel(hub, TrackerListVM);
        CalibrationGroupsVM = new CalibrationGroupsViewModel(hub);

        _subscriptions.Add(hub.Snapshots.Subscribe(OnSnapshot));
        _subscriptions.Add(this.WhenAnyValue(x => x.IsConnected)
            .Subscribe(connected => ConnectionText = connected ? "connected" : "disconnected"));
    }

    private void SetStatus(string message) => StatusMessage = message;

    private void OnSnapshot(HubSnapshot snapshot)
    {
        IsConnected = snapshot.Connected;

        if (snapshot.Welcome is { } welcome)
        {
            VersionText = $"v{welcome.ServerVersion}";
            var shortSession = welcome.SessionId.Split('-')[0];
            SessionText = $"session {shortSession}";
        }

        HubMessage = snapshot.Message;
    }

    /// <summary>Keyboard shortcuts for the main window (called from the view's KeyDown handler).</summary>
    public void HandleKeyDown(KeyEventArgs e)
    {
        if (e.Handled)
            return;

        // Let the samples field handle its own typing.
        if (e.Source is TextBox or NumericUpDown)
            return;

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Q:
                CloseRequested?.Invoke();
                break;
            case Key.C when shift:
                CalibrationVM.Continuous = !CalibrationVM.Continuous;
                break;
            case Key.H:
                Execute(CalibrationVM.CalibrateHmdCommand);
                break;
            case Key.L:
                Execute(CalibrationVM.CalibrateLeftCommand);
                break;
            case Key.R:
                Execute(CalibrationVM.CalibrateRightCommand);
                break;
            case Key.T:
                Execute(CalibrationVM.RefineOffsetCommand);
                break;
            case Key.E:
                Execute(DetailVM.ToggleEnabledCommand);
                break;
            case Key.C:
                Execute(CalibrationVM.CancelCommand);
                break;
            case Key.J:
                TrackerListVM.SelectRelative(1);
                break;
            case Key.K:
                TrackerListVM.SelectRelative(-1);
                break;
            case Key.OemPlus or Key.Add:
                CalibrationVM.AdjustSamples(50);
                break;
            case Key.OemMinus or Key.Subtract:
                CalibrationVM.AdjustSamples(-50);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private static void Execute(IReactiveCommand command)
    {
        // IReactiveCommand does not expose ICommand directly, but every ReactiveCommand implements it.
        if (command is ICommand legacy && legacy.CanExecute(null))
            legacy.Execute(null);
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        TrackerListVM.Dispose();
        CalibrationVM.Dispose();
        DetailVM.Dispose();
        PoseVM.Dispose();
        ReferenceVM.Dispose();
        CalibrationGroupsVM.Dispose();
        _hub.Dispose();
    }
}
