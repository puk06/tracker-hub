using Avalonia.Controls;
using Avalonia.Input;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels;

namespace TrackerHub.Gui.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(string socketPath) : this()
    {
        var viewModel = new MainWindowViewModel(new HubConnectionService(socketPath));
        DataContext = viewModel;
        viewModel.CloseRequested += Close;
        Closed += (_, _) => viewModel.Dispose();
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Keyboard shortcuts are handled by the ViewModel.
        if (DataContext is MainWindowViewModel viewModel)
            viewModel.HandleKeyDown(e);
    }
}
