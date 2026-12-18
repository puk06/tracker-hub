namespace TrackerHub.Vut;

/// <summary>Hosts the VUT SDK server and the Tracker Hub backend connection.</summary>
public sealed class VutBackend
{
    private readonly string _socketPath;
    private readonly VutSource _source;
    private readonly VutBackendClient _client;

    public VutBackend(string socketPath, string sourceId)
    {
        _socketPath = socketPath;
        _source = new VutSource(sourceId);
        _client = new VutBackendClient(socketPath, sourceId, _source);
        _source.SetClient(_client);
    }

    /// <summary>Runs until cancelled, the SDK stops the server, or the hub sends shutdown.</summary>
    public int Run(CancellationToken ct)
    {
        VutLog.Info($"VIVE Ultimate Tracker SDK {VutNative.GetVersion()} ({VutNative.GetNumTrackers()} tracker slots)");
        VutLog.Info($"backend socket: {_socketPath}");

        _client.Start();

        if (!VutNative.Start(_source.CreateCallbacks()))
        {
            VutLog.Error("failed to start the VIVE Ultimate Tracker server");
            VutLog.Error("close VIVE Hub and check that the tracker dongle is connected");
            _client.Stop();
            return 1;
        }

        try
        {
            while (!ct.IsCancellationRequested && !_source.StopRequested && !_client.ShutdownRequested)
                Thread.Sleep(100);
        }
        finally
        {
            VutLog.Info("stopping VUT backend");
            VutNative.Stop();
            _client.Stop();
        }

        return 0;
    }
}
