using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrackerHub.Core;

public sealed record TrackerPrefs(bool Enabled, string Role)
{
    public static TrackerPrefs Default => new(true, "none");
}

/// <summary>Persisted per-tracker preferences (enabled and role).</summary>
public sealed class StateStore
{
    private sealed class TrackerPrefsDto
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("role")]
        public string? Role { get; set; } = "none";
    }

    private sealed class StateDataDto
    {
        [JsonPropertyName("trackers")]
        public Dictionary<string, TrackerPrefsDto>? Trackers { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, TrackerPrefs> _trackers = new();

    private StateStore(string path) => _path = path;

    public static StateStore Load(string path)
    {
        var store = new StateStore(path);
        if (!File.Exists(path))
            return store;

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"reading state {path}: {ex.Message}", ex);
        }

        StateDataDto? data;
        try
        {
            data = JsonSerializer.Deserialize<StateDataDto>(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"parsing state {path}: {ex.Message}", ex);
        }

        if (data?.Trackers is not null)
        {
            foreach (var (id, prefs) in data.Trackers)
            {
                if (prefs is null)
                    continue;
                var role = string.IsNullOrEmpty(prefs.Role) ? "none" : prefs.Role;
                store._trackers[id] = new TrackerPrefs(prefs.Enabled, role);
            }
        }

        return store;
    }

    public TrackerPrefs Prefs(string id)
    {
        lock (_lock)
            return _trackers.TryGetValue(id, out var prefs) ? prefs : TrackerPrefs.Default;
    }

    public void SetEnabled(string id, bool enabled)
    {
        lock (_lock)
        {
            _trackers[id] = (_trackers.TryGetValue(id, out var prefs) ? prefs : TrackerPrefs.Default) with { Enabled = enabled };
            SaveLocked();
        }
    }

    public void SetRole(string id, string role)
    {
        lock (_lock)
        {
            _trackers[id] = (_trackers.TryGetValue(id, out var prefs) ? prefs : TrackerPrefs.Default) with { Role = role };
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        var data = new StateDataDto
        {
            Trackers = _trackers.ToDictionary(
                pair => pair.Key,
                pair => new TrackerPrefsDto { Enabled = pair.Value.Enabled, Role = pair.Value.Role }),
        };
        var json = JsonSerializer.Serialize(data, JsonOptions);

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tmp = Path.ChangeExtension(_path, ".json.tmp");
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
