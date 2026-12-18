using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TrackerHub.Gui.ViewModels;

namespace TrackerHub.Gui;

public partial class MainWindow : Window
{
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(string socketPath) : this()
    {
        DataContext = new MainWindowViewModel(socketPath);
        Closed += (_, _) => ViewModel?.Dispose();
    }

    private void OnCalibrateHmd(object? sender, RoutedEventArgs e) => ViewModel?.CalibrateHmd();

    private void OnCalibrateLeft(object? sender, RoutedEventArgs e) => ViewModel?.CalibrateLeft();

    private void OnCalibrateRight(object? sender, RoutedEventArgs e) => ViewModel?.CalibrateRight();

    private void OnRefineOffset(object? sender, RoutedEventArgs e) => ViewModel?.RefineOffset();

    private void OnToggleEnabled(object? sender, RoutedEventArgs e) => ViewModel?.ToggleEnabled();

    private void OnCancelCalibration(object? sender, RoutedEventArgs e) => ViewModel?.CancelCalibration();

    private void OnPowerOff(object? sender, RoutedEventArgs e) => ViewModel?.PowerOff();

    private void OnRoleChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: string role })
            ViewModel?.ApplyRole(role);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || ViewModel is not { } vm)
            return;

        // Let the samples field handle its own typing.
        if (e.Source is TextBox or NumericUpDown)
            return;

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Q:
                Close();
                break;
            case Key.C when shift:
                vm.Continuous = !vm.Continuous;
                break;
            case Key.H:
                vm.CalibrateHmd();
                break;
            case Key.L:
                vm.CalibrateLeft();
                break;
            case Key.R:
                vm.CalibrateRight();
                break;
            case Key.T:
                vm.RefineOffset();
                break;
            case Key.E:
                vm.ToggleEnabled();
                break;
            case Key.C:
                vm.CancelCalibration();
                break;
            case Key.J:
                vm.SelectRelative(1);
                break;
            case Key.K:
                vm.SelectRelative(-1);
                break;
            case Key.OemPlus or Key.Add:
                vm.AdjustSamples(50);
                break;
            case Key.OemMinus or Key.Subtract:
                vm.AdjustSamples(-50);
                break;
            default:
                return;
        }

        e.Handled = true;
    }
}
