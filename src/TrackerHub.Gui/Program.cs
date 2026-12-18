using Avalonia;
using ReactiveUI.Avalonia;
using TrackerHub.Client;

namespace TrackerHub.Gui;

public static class Program
{
    /// <summary>Consumer socket resolved from --socket / --runtime-dir before Avalonia starts.</summary>
    public static string SocketPath { get; private set; } = "";

    [STAThread]
    public static int Main(string[] args)
    {
        string? socket = null;
        string? runtimeDir = null;

        for (var i = 0; i < args.Length; i++)
        {
            var argument = args[i];
            if (argument == "--socket" && i + 1 < args.Length)
                socket = args[++i];
            else if (argument == "--runtime-dir" && i + 1 < args.Length)
                runtimeDir = args[++i];
            else if (argument is "-h" or "--help")
            {
                Console.WriteLine("""
                    Tracker Hub desktop dashboard

                    Usage: tracker-hub-gui [OPTIONS]

                    Options:
                      --socket <SOCKET>      Consumer socket path
                      --runtime-dir <DIR>    Runtime directory containing consumer.sock
                      -h, --help             Print help
                      -V, --version          Print version
                    """);
                return 0;
            }
            else if (argument is "-V" or "--version")
            {
                Console.WriteLine("tracker-hub-gui 0.1.0");
                return 0;
            }
            else
            {
                Console.Error.WriteLine($"unknown argument: {argument}");
                return 2;
            }
        }

        SocketPath = SocketPaths.ResolveConsumerSocket(socket, runtimeDir);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .UseReactiveUI(_ => { })
            .RegisterReactiveUIViewsFromEntryAssembly()
            .LogToTrace();
}
