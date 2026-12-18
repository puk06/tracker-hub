using System.Globalization;
using TrackerHub.Client;
using TrackerHub.FakeBackend;

var socket = (string?)null;
var runtimeDir = (string?)null;
var trackers = 3;
var rate = 50.0;
var source = "fake:default";

for (var i = 0; i < args.Length; i++)
{
    var argument = args[i];
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"missing value for {argument}");

    switch (argument)
    {
        case "--socket": socket = Next(); break;
        case "--runtime-dir": runtimeDir = Next(); break;
        case "--trackers": trackers = int.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--rate": rate = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--source": source = Next(); break;
        case "-h" or "--help":
            Console.Error.WriteLine("""
                Usage: fake-backend [OPTIONS]

                Options:
                  --socket PATH        Backend socket path
                  --runtime-dir DIR    Runtime directory containing backend.sock
                  --trackers N         Number of synthetic trackers (default: 3)
                  --rate HZ            Pose update rate in Hz (default: 50)
                  --source ID          Source ID (default: fake:default)
                  -h, --help           Show this help
                """);
            return 0;
        case "--version":
            Console.WriteLine("fake-backend 0.1.0");
            return 0;
        default:
            Console.Error.WriteLine($"unknown argument: {argument}");
            return 2;
    }
}

using var cts = new CancellationTokenSource();
using var sigint = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, context =>
{
    context.Cancel = true;
    cts.Cancel();
});
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    cts.Cancel();
});

var options = new FakeBackendOptions
{
    SocketPath = SocketPaths.ResolveBackendSocket(socket, runtimeDir),
    Trackers = trackers,
    Rate = rate,
    Source = source,
};

try
{
    return await FakeBackendApp.RunAsync(options, cts.Token);
}
catch (OperationCanceledException)
{
    return 0;
}
