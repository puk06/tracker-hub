using System.Text.Json;
using TrackerHub.Core;
using Xunit;

namespace TrackerHub.Core.Tests;

public class ConfigAndStateTests : IDisposable
{
    private readonly string _dir;
    private readonly Dictionary<string, string?> _savedEnv = new();

    public ConfigAndStateTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "tracker-hub-config-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        foreach (var name in new[] { "TRACKER_HUB_RUNTIME_DIR", "TRACKER_HUB_LOG" })
        {
            _savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string FindRepositoryFile(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, name);
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        throw new FileNotFoundException(name);
    }

    [Fact]
    public void ExampleConfigParses()
    {
        var path = FindRepositoryFile("config.example.toml");
        var config = Config.Load(path, null, null);
        Assert.Equal("info", config.LogLevel);
        Assert.EndsWith("consumer.sock", config.ConsumerSocket);
        Assert.EndsWith("backend.sock", config.BackendSocket);
        Assert.EndsWith("state.json", config.StatePath);
        Assert.EndsWith("calibrations.json", config.CalibrationsPath);
        Assert.Empty(config.Backends);
    }

    [Fact]
    public void BackendConfigParses()
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, """
            [hub]
            log_level = "debug"

            [backends.fake]
            enabled = true
            exec = "fake-backend"
            args = ["--trackers", "2"]
            restart = false

            [backends.disabled]
            enabled = false
            exec = "not-started"
            """);

        var config = Config.Load(path, _dir, null);
        Assert.Equal("debug", config.LogLevel);
        Assert.Equal(_dir, config.RuntimeDir);
        var backend = Assert.Single(config.Backends);
        Assert.Equal("fake", backend.Name);
        Assert.Equal("fake-backend", backend.Exec);
        Assert.Equal(["--trackers", "2"], backend.Args);
        Assert.False(backend.Restart);
    }

    [Fact]
    public void BackendRelativeExecIsResolvedAgainstConfigDir()
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, """
            [backends.vut]
            enabled = true
            exec = "./bin/tracker-hub-vut"
            """);

        var config = Config.Load(path, _dir, null);
        Assert.Equal(Path.Combine(_dir, "./bin/tracker-hub-vut"), config.Backends[0].Exec);
    }

    [Fact]
    public void BackendsAreSortedAndArgumentsOverrideConfig()
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, """
            [hub]
            runtime_dir = "/from/config"
            log_level = "warn"

            [backends.zeta]
            enabled = true
            exec = "/bin/z"

            [backends.alpha]
            enabled = true
            exec = "/bin/a"
            """);

        var config = Config.Load(path, "/from/cli", "trace");
        Assert.Equal("/from/cli", config.RuntimeDir);
        Assert.Equal(Path.Combine("/from/cli", "consumer.sock"), config.ConsumerSocket);
        Assert.Equal("trace", config.LogLevel);
        Assert.Equal(["alpha", "zeta"], config.Backends.Select(b => b.Name));
        Assert.True(config.Backends[0].Restart);
    }

    [Fact]
    public void EnabledBackendWithoutExecFails()
    {
        var path = Path.Combine(_dir, "config.toml");
        File.WriteAllText(path, """
            [backends.broken]
            enabled = true
            """);
        var error = Assert.Throws<InvalidOperationException>(() => Config.Load(path, null, null));
        Assert.Contains("has no exec", error.Message);
    }

    [Fact]
    public void MissingExplicitConfigFails()
    {
        Assert.Throws<InvalidOperationException>(() => Config.Load(Path.Combine(_dir, "missing.toml"), null, null));
    }

    [Fact]
    public void StateStorePersistsAndReloads()
    {
        var path = Path.Combine(_dir, "nested", "state.json");
        var store = StateStore.Load(path);
        Assert.Equal(TrackerPrefs.Default, store.Prefs("x/y"));

        store.SetRole("x/y", "left_foot");
        store.SetEnabled("x/y", false);

        var json = JsonDocument.Parse(File.ReadAllText(path));
        var entry = json.RootElement.GetProperty("trackers").GetProperty("x/y");
        Assert.False(entry.GetProperty("enabled").GetBoolean());
        Assert.Equal("left_foot", entry.GetProperty("role").GetString());

        var reloaded = StateStore.Load(path);
        Assert.Equal(new TrackerPrefs(false, "left_foot"), reloaded.Prefs("x/y"));
        Assert.False(File.Exists(Path.ChangeExtension(path, ".json.tmp")));
    }

    [Fact]
    public void StateStoreRejectsBrokenJson()
    {
        var path = Path.Combine(_dir, "state.json");
        File.WriteAllText(path, "{ not json");
        var error = Assert.Throws<InvalidOperationException>(() => StateStore.Load(path));
        Assert.Contains("parsing state", error.Message);
    }
}
