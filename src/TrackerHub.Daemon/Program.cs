using TrackerHub.Core;

string? configPath = null;
string? runtimeDir = null;
string? logLevel = null;

static void Usage()
{
    Console.Error.WriteLine("""
        Tracker Hub daemon

        Usage: tracker-hub [OPTIONS]

        Options:
          --config <CONFIG>        Path to a TOML configuration file
          --runtime-dir <DIR>      Override the runtime directory (sockets are created here)
          --log-level <LOG_LEVEL>  Log level (trace, debug, info, warn, error)
          -h, --help               Print help
          -V, --version            Print version
        """);
}

for (var i = 0; i < args.Length; i++)
{
    var argument = args[i];
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"a value is required for '{argument}' but none was supplied");

    try
    {
        switch (argument)
        {
            case "--config": configPath = Next(); break;
            case "--runtime-dir": runtimeDir = Next(); break;
            case "--log-level": logLevel = Next(); break;
            case "-h" or "--help":
                Usage();
                return 0;
            case "-V" or "--version":
                Console.WriteLine("tracker-hub 0.1.0");
                return 0;
            default:
                Console.Error.WriteLine($"error: unexpected argument '{argument}' found");
                Usage();
                return 2;
        }
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 2;
    }
}

try
{
    var config = Config.Load(configPath, runtimeDir, logLevel);
    Log.Init(config.LogLevel);
    var hub = new Hub(config);
    await hub.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"tracker-hub: {ex.Message}");
    return 1;
}
