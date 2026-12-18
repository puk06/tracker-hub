using System.Runtime.InteropServices;

namespace TrackerHub.Client;

/// <summary>Default socket and configuration locations, matching the Rust implementation.</summary>
public static class SocketPaths
{
    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint NativeGetUid();

    public static uint GetUid() => NativeGetUid();

    public static string DefaultRuntimeDir()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(runtime))
            return Path.Combine(runtime, "tracker-hub");

        return Path.Combine(Path.GetTempPath(), $"tracker-hub-{GetUid()}");
    }

    public static string ResolveConsumerSocket(string? socket, string? runtimeDir)
    {
        if (!string.IsNullOrEmpty(socket))
            return socket;

        var envSocket = Environment.GetEnvironmentVariable("TRACKER_HUB_CONSUMER_SOCKET");
        if (!string.IsNullOrEmpty(envSocket))
            return envSocket;

        return Path.Combine(ResolveRuntimeDir(runtimeDir), "consumer.sock");
    }

    public static string ResolveBackendSocket(string? socket, string? runtimeDir)
    {
        if (!string.IsNullOrEmpty(socket))
            return socket;

        var envSocket = Environment.GetEnvironmentVariable("TRACKER_HUB_BACKEND_SOCKET");
        if (!string.IsNullOrEmpty(envSocket))
            return envSocket;

        return Path.Combine(ResolveRuntimeDir(runtimeDir), "backend.sock");
    }

    public static string ResolveRuntimeDir(string? runtimeDir)
    {
        if (!string.IsNullOrEmpty(runtimeDir))
            return runtimeDir;

        var envRuntime = Environment.GetEnvironmentVariable("TRACKER_HUB_RUNTIME_DIR");
        if (!string.IsNullOrEmpty(envRuntime))
            return envRuntime;

        return DefaultRuntimeDir();
    }

    public static string DefaultConfigDir()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (!string.IsNullOrEmpty(configHome))
            return Path.Combine(configHome, "tracker-hub");

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(home))
            return Path.Combine(home, ".config", "tracker-hub");

        return Path.Combine(DefaultRuntimeDir(), "config");
    }

    public static string DefaultStateDir()
    {
        var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (!string.IsNullOrEmpty(stateHome))
            return Path.Combine(stateHome, "tracker-hub");

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(home))
            return Path.Combine(home, ".local", "state", "tracker-hub");

        return Path.Combine(DefaultRuntimeDir(), "state");
    }
}
