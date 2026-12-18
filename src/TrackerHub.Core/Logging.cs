namespace TrackerHub.Core;

public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4,
}

/// <summary>Minimal stderr logger with the same level names as the Rust daemon.</summary>
public static class Log
{
    private static readonly object Sync = new();
    private static LogLevel _level = LogLevel.Info;

    public static LogLevel Level => _level;

    public static void Init(string level)
    {
        // Like tracing_subscriber's EnvFilter, RUST_LOG overrides the configured level.
        var env = Environment.GetEnvironmentVariable("RUST_LOG");
        _level = TryParse(env) ?? TryParse(level) ?? LogLevel.Info;
    }

    public static LogLevel? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        // Accept simple filter directives such as "tracker_hub_core=debug" or "debug".
        var candidate = text.Trim();
        var comma = candidate.LastIndexOf(',');
        if (comma >= 0)
            candidate = candidate[(comma + 1)..];
        var equals = candidate.LastIndexOf('=');
        if (equals >= 0)
            candidate = candidate[(equals + 1)..];

        return candidate.Trim().ToLowerInvariant() switch
        {
            "trace" => LogLevel.Trace,
            "debug" => LogLevel.Debug,
            "info" => LogLevel.Info,
            "warn" or "warning" => LogLevel.Warn,
            "error" => LogLevel.Error,
            _ => null,
        };
    }

    public static bool IsEnabled(LogLevel level) => level >= _level;

    public static void Write(LogLevel level, string message)
    {
        if (level < _level)
            return;

        var name = level switch
        {
            LogLevel.Trace => "TRACE",
            LogLevel.Debug => "DEBUG",
            LogLevel.Info => "INFO ",
            LogLevel.Warn => "WARN ",
            _ => "ERROR",
        };
        lock (Sync)
        {
            Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {name} {message}");
        }
    }

    public static void Trace(string message) => Write(LogLevel.Trace, message);
    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);
}
