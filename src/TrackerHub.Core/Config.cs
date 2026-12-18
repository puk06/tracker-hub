using Tomlyn;
using Tomlyn.Model;
using TrackerHub.Client;

namespace TrackerHub.Core;

/// <summary>A backend process that the core starts and supervises.</summary>
public sealed record BackendConfig(string Name, string Exec, IReadOnlyList<string> Args, bool Restart);

/// <summary>Runtime configuration for the daemon.</summary>
public sealed class Config
{
    public required string RuntimeDir { get; init; }
    public required string ConsumerSocket { get; init; }
    public required string BackendSocket { get; init; }
    public required string StatePath { get; init; }
    public required string CalibrationsPath { get; init; }
    public required string LogLevel { get; init; }
    public required IReadOnlyList<BackendConfig> Backends { get; init; }

    public static Config Load(string? configPath, string? runtimeDirOverride, string? logLevelOverride)
    {
        var configFile = configPath ?? DefaultConfigFile();
        TomlTable? root = null;
        if (configFile is not null)
        {
            string text;
            try
            {
                text = File.ReadAllText(configFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"reading config {configFile}: {ex.Message}", ex);
            }

            try
            {
                root = TomlSerializer.Deserialize<TomlTable>(text);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"parsing config {configFile}: {ex.Message}", ex);
            }
        }

        var hub = GetTable(root, "hub") ?? new TomlTable();
        var runtimeDir =
            NonEmpty(runtimeDirOverride) ??
            NonEmpty(Environment.GetEnvironmentVariable("TRACKER_HUB_RUNTIME_DIR")) ??
            GetString(hub, "runtime_dir") ??
            SocketPaths.DefaultRuntimeDir();

        var consumerSocket = GetString(hub, "consumer_socket") is { } cs
            ? AbsoluteIn(runtimeDir, cs)
            : Path.Combine(runtimeDir, "consumer.sock");
        var backendSocket = GetString(hub, "backend_socket") is { } bs
            ? AbsoluteIn(runtimeDir, bs)
            : Path.Combine(runtimeDir, "backend.sock");

        var statePath = GetString(hub, "state_path") ?? Path.Combine(SocketPaths.DefaultStateDir(), "state.json");
        var calibrationsPath = GetString(hub, "calibrations_path") ?? Path.Combine(SocketPaths.DefaultConfigDir(), "calibrations.json");
        var logLevel =
            NonEmpty(logLevelOverride) ??
            NonEmpty(Environment.GetEnvironmentVariable("TRACKER_HUB_LOG")) ??
            GetString(hub, "log_level") ??
            "info";

        var configBase = configFile is not null
            ? Path.GetDirectoryName(Path.GetFullPath(configFile)) ?? "."
            : ".";

        var backends = new List<BackendConfig>();
        if (GetTable(root, "backends") is { } backendTables)
        {
            foreach (var (name, value) in backendTables)
            {
                if (value is not TomlTable section)
                    throw new InvalidOperationException($"parsing config {configFile}: backend '{name}' must be a table");

                if (!GetBool(section, "enabled", false))
                    continue;

                var exec = GetString(section, "exec")
                    ?? throw new InvalidOperationException($"backend '{name}' is enabled but has no exec");

                var args = GetStringArray(section, "args");
                var restart = GetBool(section, "restart", true);
                backends.Add(new BackendConfig(name, ResolveExec(configBase, exec), args, restart));
            }
        }

        backends.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

        return new Config
        {
            RuntimeDir = runtimeDir,
            ConsumerSocket = consumerSocket,
            BackendSocket = backendSocket,
            StatePath = statePath,
            CalibrationsPath = calibrationsPath,
            LogLevel = logLevel,
            Backends = backends,
        };
    }

    private static string? DefaultConfigFile()
    {
        string configHome;
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrEmpty(xdg))
        {
            configHome = xdg;
        }
        else
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home))
                return null;
            configHome = Path.Combine(home, ".config");
        }

        var path = Path.Combine(configHome, "tracker-hub", "config.toml");
        return File.Exists(path) ? path : null;
    }

    private static string ResolveExec(string baseDir, string exec)
    {
        if (Path.IsPathRooted(exec))
            return exec;

        // A bare command name is resolved through PATH by the OS.
        return exec.Contains('/') ? Path.Combine(baseDir, exec) : exec;
    }

    private static string AbsoluteIn(string baseDir, string path)
        => Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path);

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static TomlTable? GetTable(TomlTable? table, string key)
    {
        if (table is null || !table.TryGetValue(key, out var value))
            return null;
        return value as TomlTable;
    }

    private static string? GetString(TomlTable table, string key)
        => table.TryGetValue(key, out var value) ? value as string : null;

    private static bool GetBool(TomlTable table, string key, bool fallback)
        => table.TryGetValue(key, out var value) && value is bool flag ? flag : fallback;

    private static IReadOnlyList<string> GetStringArray(TomlTable table, string key)
    {
        if (!table.TryGetValue(key, out var value) || value is not TomlArray array)
            return [];
        return array.OfType<string>().ToList();
    }
}
