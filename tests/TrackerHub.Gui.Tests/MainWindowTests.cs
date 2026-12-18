using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrackerHub.Client;
using TrackerHub.Core;
using TrackerHub.FakeBackend;
using TrackerHub.Gui;
using TrackerHub.Gui.ViewModels;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(TrackerHub.Gui.Tests.TestAppBuilder))]

namespace TrackerHub.Gui.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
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
            await PumpUntilAsync(() => vm.IsConnected && vm.Trackers.Count == 2 && vm.HasPose, TimeSpan.FromSeconds(10));
            Assert.True(vm.IsConnected, $"hub message: {vm.HubMessage}");
            Assert.Equal(2, vm.Trackers.Count);
            Assert.NotNull(vm.SelectedTracker);
            Assert.Equal("FAKE000", vm.SelectedTracker!.ShortId);
            Assert.True(vm.HasPose);
            Assert.Contains("x", vm.PosePositionText);
            Assert.True(vm.CanAct);
            Assert.False(vm.CanPowerOff);

            // Calibration buttons start a one-shot calibration; the status comes back via the hub.
            vm.CalibrateHmd();
            await PumpUntilAsync(() => vm.Calibrations.Count == 1 && vm.Calibrations[0].State == "calibrating", TimeSpan.FromSeconds(5));
            var calibration = Assert.Single(vm.Calibrations);
            Assert.Equal("fake:default", calibration.Group);
            Assert.Equal(1500u, ParseRequired(calibration.Counts));

            vm.CancelCalibration();
            await PumpUntilAsync(() => vm.Calibrations[0].State == "uncalibrated", TimeSpan.FromSeconds(5));
            Assert.Contains("cancelled", vm.Calibrations[0].Message);

            // Role and enable changes round-trip through the hub.
            vm.ApplyRole("left_foot");
            await PumpUntilAsync(() => vm.SelectedTracker!.Role == "left_foot", TimeSpan.FromSeconds(5));
            Assert.Equal("left_foot", vm.SelectedTracker!.Role);

            vm.ToggleEnabled();
            await PumpUntilAsync(() => !vm.SelectedTracker!.Enabled, TimeSpan.FromSeconds(5));
            Assert.False(vm.SelectedTracker!.Enabled);

            // Samples setting is clamped and persisted.
            vm.SamplesValue = 200;
            Assert.Equal(200m, vm.SamplesValue);
            Assert.Equal(200, SamplesSettings.Load());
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

        static uint ParseRequired(string counts) => uint.Parse(counts.Split('/')[1]);
    }
}
