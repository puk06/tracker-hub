using System.Runtime.InteropServices;
using TrackerHub.Client;
using TrackerHub.Vut;

var socketPath = "";
var sourceId = "vut:default";

static void Usage()
{
    Console.Error.WriteLine("""
        Usage: tracker-hub-vut [OPTIONS]

        Options:
          --hub-socket PATH   Tracker Hub backend socket
          --source-id ID      Source ID (default: vut:default)
          -h, --help          Show this help

        The backend socket defaults to
          $TRACKER_HUB_BACKEND_SOCKET
          $XDG_RUNTIME_DIR/tracker-hub/backend.sock
          /tmp/tracker-hub-<uid>/backend.sock
        """);
}

for (var i = 0; i < args.Length; i++)
{
    var argument = args[i];
    if (argument == "--hub-socket" && i + 1 < args.Length)
        socketPath = args[++i];
    else if (argument == "--source-id" && i + 1 < args.Length)
        sourceId = args[++i];
    else if (argument is "-h" or "--help")
    {
        Usage();
        return 0;
    }
    else if (argument == "--version")
    {
        Console.WriteLine("tracker-hub-vut 0.1.0");
        return 0;
    }
    else
    {
        Console.Error.WriteLine($"unknown argument: {argument}");
        Usage();
        return 2;
    }
}

if (string.IsNullOrEmpty(socketPath))
    socketPath = SocketPaths.ResolveBackendSocket(null, null);

using var cts = new CancellationTokenSource();
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
{
    context.Cancel = true;
    cts.Cancel();
});
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    cts.Cancel();
});

try
{
    var backend = new VutBackend(socketPath, sourceId);
    return backend.Run(cts.Token);
}
catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException)
{
    Console.Error.WriteLine($"vut: could not load libvutshim.so / libultimate-tracker.so: {ex.Message}");
    Console.Error.WriteLine("vut: build the native shim with tools/TrackerHub.Vut/native/build.sh against the VIVE Ultimate Tracker SDK");
    return 1;
}
