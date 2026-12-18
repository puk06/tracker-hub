using System.Windows.Input;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ReactiveUI;
using ReactiveUI.Avalonia;
using TrackerHub.Client;
using TrackerHub.Core;
using TrackerHub.FakeBackend;
using TrackerHub.Gui;
using TrackerHub.Gui.ViewModels;
using TrackerHub.Gui.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(TrackerHub.Gui.Tests.TestAppBuilder))]

namespace TrackerHub.Gui.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions())
        .UseReactiveUI(_ => { });
}

public class MainWindowTests
{
    private static async Task PumpUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Execute(IReactiveCommand command)
        => ((ICommand)command).Execute(null);

    [AvaloniaFact]
    public async Task WindowShowsFakeTrackersAndDrivesCalibration()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tracker-hub-gui-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var config = new Config
        {
            RuntimeDir = directory,
            ConsumerSocket = Path.Combine(directory, "consumer.sock"),
            BackendSocket = Path.Combine(directory, "backend.sock"),
            StatePath = Path.Combine(directory, "state.json"),
            CalibrationsPath = Path.Combine(directory, "calibrations.json"),
            LogLevel = "warn",
            Backends = [],
        };

        var hub = new Hub(config);
        using var hubCts = new CancellationTokenSource();
        var hubTask = hub.RunUntilAsync(hubCts.Token);
        await hub.Listening.WaitAsync(TimeSpan.FromSeconds(5));

        using var fakeCts = new CancellationTokenSource();
        var fakeTask = FakeBackendApp.RunAsync(new FakeBackendOptions
        {
            SocketPath = config.BackendSocket,
            Trackers = 2,
            Rate = 50,
            Source = "fake:default",
        }, fakeCts.Token);

        var oldConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(directory, "config"));

        var window = new MainWindow(config.ConsumerSocket);
        window.Show();
        var vm = Assert.IsType<MainWindowViewModel>(window.DataContext);

        try
        {
            await PumpUntilAsync(() => vm.IsConnected && vm.TrackerListVM.Items.Count == 2 && vm.PoseVM.HasPose, TimeSpan.FromSeconds(10));
            Assert.True(vm.IsConnected, $"hub message: {vm.HubMessage}");
            Assert.Equal("connected", vm.ConnectionText);
            Assert.Equal(2, vm.TrackerListVM.Items.Count);
            Assert.NotNull(vm.TrackerListVM.SelectedTracker);
            Assert.Equal("FAKE000", vm.TrackerListVM.SelectedTracker!.ShortId);
            Assert.True(vm.DetailVM.HasTracker);
            Assert.Same(vm.TrackerListVM.SelectedTracker, vm.DetailVM.Tracker);
            Assert.True(vm.PoseVM.HasPose);
            Assert.Contains("x", vm.PoseVM.PositionText);
            Assert.True(vm.DetailVM.CanEdit);
            Assert.False(vm.DetailVM.CanPowerOff);
            Assert.True(vm.CalibrationVM.CanCalibrate);
            Assert.Equal(1500m, vm.CalibrationVM.Samples);
            Assert.Equal("none", vm.DetailVM.SelectedRole);

            // Calibration buttons start a one-shot calibration; the status comes back via the hub.
            Execute(vm.CalibrationVM.CalibrateHmdCommand);
            await PumpUntilAsync(
                () => vm.CalibrationGroupsVM.Items.Count == 1 && vm.CalibrationGroupsVM.Items[0].State == "calibrating",
                TimeSpan.FromSeconds(5));

            var calibration = Assert.Single(vm.CalibrationGroupsVM.Items);
            Assert.Equal("fake:default", calibration.Group);
            Assert.Equal("CALIBRATING", calibration.StateText);
            Assert.Equal("0/1500", calibration.Counts);
            Assert.Contains("Calibrating", vm.StatusMessage);

            Execute(vm.CalibrationVM.CancelCommand);
            await PumpUntilAsync(() => vm.CalibrationGroupsVM.Items[0].State == "uncalibrated", TimeSpan.FromSeconds(5));
            Assert.Contains("cancelled", vm.CalibrationGroupsVM.Items[0].Message);

            // Role selection (same path as the ComboBox two-way binding).
            vm.DetailVM.SelectedRole = "left_foot";
            await PumpUntilAsync(() => vm.TrackerListVM.SelectedTracker!.Role == "left_foot", TimeSpan.FromSeconds(5));
            Assert.Equal("left_foot", vm.DetailVM.Tracker!.Role);
            Assert.Equal("left_foot", vm.DetailVM.SelectedRole);
            Assert.Contains("Setting role", vm.StatusMessage);

            // Enable/disable through the ReactiveCommand.
            Execute(vm.DetailVM.ToggleEnabledCommand);
            await PumpUntilAsync(() => !vm.TrackerListVM.SelectedTracker!.Enabled, TimeSpan.FromSeconds(5));
            Assert.False(vm.DetailVM.Tracker!.Enabled);

            // Samples are clamped to 50..5000 and persisted.
            vm.CalibrationVM.Samples = 200;
            Assert.Equal(200m, vm.CalibrationVM.Samples);
            Assert.Equal(200, SamplesSettings.Load());
            vm.CalibrationVM.Samples = 99999;
            Assert.Equal(5000m, vm.CalibrationVM.Samples);
            Assert.Equal(5000, SamplesSettings.Load());
            vm.CalibrationVM.Samples = null;
            Assert.Equal(1500m, vm.CalibrationVM.Samples);

            // Selection navigation used by j/k; the detail panel follows the selection.
            vm.TrackerListVM.SelectRelative(1);
            Assert.Equal("FAKE001", vm.TrackerListVM.SelectedTracker!.ShortId);
            await PumpUntilAsync(() => ReferenceEquals(vm.DetailVM.Tracker, vm.TrackerListVM.Items[1]), TimeSpan.FromSeconds(5));
            Assert.Same(vm.TrackerListVM.Items[1], vm.DetailVM.Tracker);
            Assert.Equal("none", vm.DetailVM.SelectedRole);
            Assert.True(vm.PoseVM.HasPose);
        }
        finally
        {
            window.Close();
            fakeCts.Cancel();
            hubCts.Cancel();
            await Task.WhenAll(fakeTask, hubTask).WaitAsync(TimeSpan.FromSeconds(10));
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", oldConfigHome);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
