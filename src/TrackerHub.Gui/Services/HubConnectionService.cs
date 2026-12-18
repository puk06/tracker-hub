using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Threading;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.Services;

/// <summary>
/// Owns the reconnecting hub client and turns its polled state into a
/// snapshot stream on the UI thread. ViewModels subscribe to <see cref="Snapshots"/>
/// and forward user actions through the Set/Calibrate methods.
/// </summary>
public sealed class HubConnectionService : IDisposable
{
    private readonly HubClient _client;
    private readonly DispatcherTimer _timer;
    private readonly Subject<HubSnapshot> _snapshots = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _runTask;

    public HubConnectionService(string socketPath)
    {
        _client = new HubClient(socketPath, "tracker-hub-gui", "0.1.0", poses: true, features: ["reference_frames"]);
        _runTask = Task.Run(() => _client.RunAsync(_cts.Token));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    /// <summary>Latest hub state, pushed on the UI thread every 50 ms.</summary>
    public IObservable<HubSnapshot> Snapshots => _snapshots.AsObservable();

    public void Calibrate(Calibrate request) => _client.Calibrate(request);

    public void CancelCalibration(string group) => _client.CancelCalibration(group);

    public void SetEnabled(string id, bool enabled) => _client.SetEnabled(id, enabled);

    public void SetRole(string id, string role) => _client.SetRole(id, role);

    public void SetPower(string id, string power) => _client.SetPower(id, power);

    private void OnTick(object? sender, EventArgs e) => _snapshots.OnNext(_client.Snapshot());

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= OnTick;
        _cts.Cancel();
        try
        {
            _runTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Client stopped.
        }

        _snapshots.OnCompleted();
        _snapshots.Dispose();
        _cts.Dispose();
        _client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
