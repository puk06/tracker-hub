using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.Core.Calibration;

public enum CalibrationMode
{
    None,
    OneShot,
    Continuous,
    TranslationOnly,
}

public enum CalibrationState
{
    Uncalibrated,
    Calibrating,
    Calibrated,
    Degraded,
    Failed,
}

public enum ReferenceDevice
{
    Hmd,
    LeftController,
    RightController,
}

/// <summary>
/// Owns calibration groups, reference history, and the one-shot/continuous
/// solvers.
/// </summary>
public sealed class CalibrationManager
{
    private const long ReferenceHistoryNs = 2_000_000_000L;
    private const long PairingToleranceNs = 50_000_000L;
    private const float ContinuousAlpha = 0.02f;
    private const long ContinuousSaveIntervalMs = 5_000;
    private const long ContinuousReportIntervalMs = 1_000;
    private const long AnomalyTimeoutMs = 5_000;

    private sealed class TransformDto
    {
        [JsonPropertyName("position")]
        public float[]? Position { get; set; }

        [JsonPropertyName("orientation")]
        public float[]? Orientation { get; set; }
    }

    private sealed class PersistedGroupDto
    {
        [JsonPropertyName("mode")]
        public string? Mode { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("calibration_tracker")]
        public string? CalibrationTracker { get; set; }

        [JsonPropertyName("space_fingerprint")]
        public string? SpaceFingerprint { get; set; }

        [JsonPropertyName("transform")]
        public TransformDto? Transform { get; set; }

        [JsonPropertyName("deviation_m")]
        public float DeviationM { get; set; }

        [JsonPropertyName("deviation_deg")]
        public float DeviationDeg { get; set; }
    }

    private sealed class CalibrationFileDto
    {
        [JsonPropertyName("version")]
        public uint Version { get; set; }

        [JsonPropertyName("groups")]
        public Dictionary<string, PersistedGroupDto>? Groups { get; set; }
    }

    private sealed class GroupCalibration
    {
        public CalibrationMode Mode = CalibrationMode.None;
        public CalibrationState State = CalibrationState.Uncalibrated;
        public Transform Transform = Transform.Identity;
        public ReferenceDevice Reference = ReferenceDevice.Hmd;
        public string CalibrationTracker = "";
        public List<CalibrationSample> Samples = [];
        public int RequiredSamples = 1500;
        public long? StartedAtMs;
        public float DeviationM;
        public float DeviationDeg;
        public string Message = "";
        public bool Dirty;
        public long LastSaveMs;
        public long? AnomalyStartedMs;
        public int LastProgressReport;
        public long LastContinuousReportMs;
    }

    private sealed record ReferenceEntry(long TimeNs, ReferenceFrame Frame);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, GroupCalibration> _groups = new();
    private readonly LinkedList<ReferenceEntry> _references = new();
    private (long TimeNs, Pose Pose)? _lastHmd;
    private long _referenceLogSecond = long.MinValue;

    private CalibrationManager(string path) => _path = path;

    /// <summary>Creates an empty manager that persists to the given path.</summary>
    public static CalibrationManager Empty(string path) => new(path);

    public static CalibrationManager Load(string path)
    {
        var manager = new CalibrationManager(path);
        if (!File.Exists(path))
            return manager;

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"reading calibrations {path}: {ex.Message}", ex);
        }

        CalibrationFileDto? file;
        try
        {
            file = JsonSerializer.Deserialize<CalibrationFileDto>(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"parsing calibrations {path}: {ex.Message}", ex);
        }

        if (file?.Groups is not null)
        {
            foreach (var (id, dto) in file.Groups)
            {
                if (dto?.Transform?.Position is not { Length: 3 } position ||
                    dto.Transform.Orientation is not { Length: 4 } orientation)
                {
                    throw new InvalidOperationException($"parsing calibrations {path}: group '{id}' has an invalid transform");
                }

                var transform = new Transform(
                    new System.Numerics.Vector3(position[0], position[1], position[2]),
                    new System.Numerics.Quaternion(orientation[0], orientation[1], orientation[2], orientation[3]));
                var state = ParseState(dto.State ?? "uncalibrated");
                state = state switch
                {
                    CalibrationState.Calibrating => CalibrationState.Uncalibrated,
                    CalibrationState.Failed => transform != Transform.Identity ? CalibrationState.Degraded : CalibrationState.Uncalibrated,
                    _ => state,
                };

                manager._groups[id] = new GroupCalibration
                {
                    Mode = ParseMode(dto.Mode ?? "none"),
                    State = state,
                    Transform = transform,
                    Reference = ParseReference(dto.Reference ?? "hmd"),
                    CalibrationTracker = dto.CalibrationTracker ?? "",
                    DeviationM = dto.DeviationM,
                    DeviationDeg = dto.DeviationDeg,
                    Message = state == CalibrationState.Degraded
                        ? "previous calibration loaded; last recalibration failed"
                        : "",
                    Dirty = false,
                    LastSaveMs = NowMs(),
                    LastContinuousReportMs = NowMs(),
                };
            }
        }

        return manager;
    }

    private static long NowMs() => MonotonicClock.NowMs();

    public Transform? GetTransform(string groupId)
    {
        lock (_lock)
            return _groups.TryGetValue(groupId, out var group) ? group.Transform : null;
    }

    public Pose ApplyPose(string groupId, Pose pose)
    {
        lock (_lock)
            return _groups.TryGetValue(groupId, out var group) ? group.Transform.ApplyPose(pose) : pose;
    }

    public CalibrationStatus Start(Calibrate request)
    {
        lock (_lock)
        {
            if (!_groups.TryGetValue(request.Group, out var group))
            {
                group = new GroupCalibration { LastSaveMs = NowMs(), LastContinuousReportMs = NowMs() };
                _groups[request.Group] = group;
            }

            if (request.Reset)
            {
                group.Transform = Transform.Identity;
                group.State = CalibrationState.Uncalibrated;
                group.Mode = CalibrationMode.None;
                group.Samples.Clear();
                group.DeviationM = 0.0f;
                group.DeviationDeg = 0.0f;
                group.Message = "calibration reset";
                group.Dirty = true;
            }

            group.Reference = ReferenceFromRequest(request.Reference);
            group.CalibrationTracker = request.Tracker;
            group.Samples.Clear();
            group.AnomalyStartedMs = null;
            group.LastProgressReport = 0;
            group.StartedAtMs = NowMs();

            switch (request.Mode)
            {
                case "one_shot":
                    group.Mode = CalibrationMode.OneShot;
                    group.State = CalibrationState.Calibrating;
                    group.RequiredSamples = (int)Math.Clamp(request.Samples ?? 1500, 50u, 5000u);
                    group.DeviationM = 0.0f;
                    group.DeviationDeg = 0.0f;
                    group.Message = "Hold the calibration tracker and the reference device together and move slowly.";
                    break;
                case "continuous":
                    if (group.Transform == Transform.Identity &&
                        group.State is not (CalibrationState.Calibrated or CalibrationState.Degraded))
                    {
                        group.State = CalibrationState.Failed;
                        group.Message = "run a one-shot calibration first";
                        return ToStatus(request.Group, group);
                    }

                    group.Mode = CalibrationMode.Continuous;
                    group.State = CalibrationState.Calibrating;
                    group.Message = "Continuous calibration active. Keep the tracker firmly attached.";
                    break;
                case "translation_only" or "translation" or "position":
                    if (group.Transform == Transform.Identity)
                    {
                        group.State = CalibrationState.Failed;
                        group.Message = "run a full one-shot calibration first; translation-only keeps its rotation";
                        return ToStatus(request.Group, group);
                    }

                    group.Mode = CalibrationMode.TranslationOnly;
                    group.State = CalibrationState.Calibrating;
                    group.RequiredSamples = (int)Math.Clamp(request.Samples ?? 1500, 50u, 5000u);
                    group.DeviationM = 0.0f;
                    group.DeviationDeg = 0.0f;
                    group.Message = "Hold the calibration tracker and the reference device together; only the offset is updated.";
                    break;
                default:
                    group.State = CalibrationState.Failed;
                    group.Message = $"unknown calibration mode '{request.Mode}'";
                    break;
            }

            return ToStatus(request.Group, group);
        }
    }

    public CalibrationStatus Cancel(string groupId)
    {
        CalibrationStatus status;
        lock (_lock)
        {
            if (!_groups.TryGetValue(groupId, out var group))
            {
                group = new GroupCalibration { LastSaveMs = NowMs(), LastContinuousReportMs = NowMs() };
                _groups[groupId] = group;
            }

            group.Mode = CalibrationMode.None;
            group.Samples.Clear();
            group.AnomalyStartedMs = null;
            group.Message = "calibration cancelled";
            group.State = group.Transform == Transform.Identity ? CalibrationState.Uncalibrated : CalibrationState.Calibrated;
            group.Dirty = true;
            status = ToStatus(groupId, group);
        }

        Save();
        return status;
    }

    /// <summary>Store a reference frame and return statuses for groups invalidated by a large reference discontinuity.</summary>
    public List<CalibrationStatus> OnReferenceFrame(ReferenceFrame frame)
    {
        var changed = new List<CalibrationStatus>();
        lock (_lock)
        {
            if (_lastHmd is { } last && frame.TimeNs > last.TimeNs && frame.TimeNs - last.TimeNs < 200_000_000 &&
                (frame.Flags & ReferenceConstants.ReferenceFlagHmd) != 0)
            {
                var previous = Transform.FromPose(last.Pose);
                var current = Transform.FromPose(frame.Hmd);
                var (positionError, angleError) = previous.Deviation(current);
                if (positionError > 5.0f || angleError > 120.0f)
                {
                    foreach (var (id, group) in _groups)
                    {
                        if (group.State is CalibrationState.Calibrated or CalibrationState.Degraded)
                        {
                            group.State = CalibrationState.Degraded;
                            group.Message = "reference discontinuity detected; recalibrate";
                            group.Dirty = true;
                            changed.Add(ToStatus(id, group));
                        }
                    }
                }
            }

            _lastHmd = (frame.Flags & ReferenceConstants.ReferenceFlagHmd) != 0 ? (frame.TimeNs, frame.Hmd) : null;

            var cutoff = frame.TimeNs - ReferenceHistoryNs;
            var second = frame.TimeNs / 1_000_000_000L;
            if (_referenceLogSecond != second)
            {
                _referenceLogSecond = second;
                if (Log.IsEnabled(LogLevel.Debug))
                {
                    Log.Debug(string.Create(CultureInfo.InvariantCulture,
                        $"reference frame: hmd=({frame.Hmd.Position.X:F3}, {frame.Hmd.Position.Y:F3}, {frame.Hmd.Position.Z:F3}) flags=0x{frame.Flags:x}"));
                }
            }

            _references.AddLast(new ReferenceEntry(frame.TimeNs, frame));
            while (_references.First is { Value.TimeNs: var frontTime } && frontTime < cutoff)
                _references.RemoveFirst();
        }

        return changed;
    }

    /// <summary>Observe a native tracker pose. Returns a calibration status update when progress or the result is worth reporting.</summary>
    public async Task<CalibrationStatus?> OnTrackerPoseAsync(string groupId, string trackerId, Pose pose, long timeNs)
    {
        if (!pose.IsValid || !pose.HasPosition || !pose.HasOrientation)
            return null;

        CalibrationMode mode;
        ReferenceDevice referenceDevice;
        Transform referencePose;
        Transform trackerTransform;

        lock (_lock)
        {
            if (!_groups.TryGetValue(groupId, out var group))
                return null;

            if (trackerId != group.CalibrationTracker ||
                group.State is not (CalibrationState.Calibrating or CalibrationState.Calibrated or CalibrationState.Degraded))
            {
                return null;
            }

            mode = group.Mode;
            referenceDevice = group.Reference;
            if (mode == CalibrationMode.None)
                return null;

            // Pair with the closest reference frame within the tolerance window.
            ReferenceEntry? closest = null;
            var closestDelta = long.MaxValue;
            foreach (var entry in _references)
            {
                var delta = Math.Abs(entry.TimeNs - timeNs);
                if (delta < closestDelta)
                {
                    closestDelta = delta;
                    closest = entry;
                }
            }

            if (closest is null)
                return null;

            var pairDeltaNs = closest.TimeNs - timeNs;
            if (Math.Abs(pairDeltaNs) > PairingToleranceNs)
                return null;

            if (!TrySelectPose(closest.Frame, referenceDevice, out referencePose))
                return null;

            trackerTransform = Transform.FromPose(pose);
        }

        switch (mode)
        {
            case CalibrationMode.OneShot or CalibrationMode.TranslationOnly:
                return await HandleSampledAsync(groupId, referencePose, trackerTransform, timeNs).ConfigureAwait(false);
            case CalibrationMode.Continuous:
                return HandleContinuous(groupId, referencePose, trackerTransform);
            default:
                return null;
        }
    }

    private async Task<CalibrationStatus?> HandleSampledAsync(string groupId, Transform referencePose, Transform trackerTransform, long timeNs)
    {
        List<CalibrationSample> samples;
        int required;
        bool shouldSolve;
        bool report;
        bool translationOnly;
        Transform rotation;

        lock (_lock)
        {
            if (!_groups.TryGetValue(groupId, out var group))
                return null;
            if (group.Mode is not (CalibrationMode.OneShot or CalibrationMode.TranslationOnly) ||
                group.State != CalibrationState.Calibrating)
            {
                return null;
            }

            group.Samples.Add(new CalibrationSample(referencePose, trackerTransform, timeNs));
            if (group.Samples.Count % 50 == 0)
                Log.Debug($"group={groupId} samples={group.Samples.Count}");

            shouldSolve = group.Samples.Count >= group.RequiredSamples;
            report = group.Samples.Count - group.LastProgressReport >= 25;
            if (report)
                group.LastProgressReport = group.Samples.Count;

            samples = group.Samples.ToList();
            required = group.RequiredSamples;
            translationOnly = group.Mode == CalibrationMode.TranslationOnly;
            rotation = group.Transform;
        }

        if (!shouldSolve)
        {
            if (!report)
                return null;
            lock (_lock)
                return _groups.TryGetValue(groupId, out var group) ? ToStatus(groupId, group) : null;
        }

        var (result, error, usedFallback) = await Task.Run(() =>
        {
            SolveResult? solved;
            SolverException? failure;
            try
            {
                solved = translationOnly ? Solver.SolveTranslation(samples, rotation) : Solver.Solve(samples);
                return (solved, (SolverException?)null, false);
            }
            catch (SolverException ex)
            {
                failure = ex;
            }

            // A controller reference often has good positions but noisy
            // orientation while the tracker is held against it. Keep the
            // rotation from the previous calibration and update only the offset.
            if (!translationOnly &&
                failure.Kind == SolverErrorKind.LargeDeviation &&
                failure.DeviationM <= 0.25f &&
                failure.DeviationDeg > 60.0f &&
                rotation.AngleTo(Transform.Identity) > 1.0f)
            {
                try
                {
                    return (Solver.SolveTranslation(samples, rotation), (SolverException?)null, true);
                }
                catch (SolverException)
                {
                    // Keep the original failure.
                }
            }

            return ((SolveResult?)null, failure, false);
        }).ConfigureAwait(false);

        lock (_lock)
        {
            if (!_groups.TryGetValue(groupId, out var group))
                return null;

            group.RequiredSamples = required;
            if (result is not null)
            {
                group.Transform = result.Value.Transform;
                group.State = CalibrationState.Calibrated;
                group.DeviationM = result.Value.DeviationM;
                group.DeviationDeg = result.Value.DeviationDeg;
                if (translationOnly)
                {
                    group.Message = Format(
                        $"Offset updated: {result.Value.DeviationM * 100.0f:F2} cm (rotation kept from the previous calibration)");
                }
                else if (usedFallback)
                {
                    group.Message = Format(
                        $"Calibration complete: {result.Value.DeviationM * 100.0f:F2} cm; orientation was unreliable, kept the previous rotation");
                }
                else
                {
                    var mount = result.Value.MountOffsetDeg > 5.0f
                        ? Format($", mount offset {result.Value.MountOffsetDeg:F0} deg ignored")
                        : "";
                    group.Message = Format(
                        $"Calibration complete: {result.Value.DeviationM * 100.0f:F2} cm, {result.Value.DeviationDeg:F1} deg{mount}");
                }

                group.Dirty = true;
                group.LastSaveMs = NowMs();
            }
            else if (error is not null)
            {
                if (group.Transform == Transform.Identity)
                {
                    group.State = CalibrationState.Failed;
                    group.Message = $"Calibration failed: {error.Message}";
                    group.DeviationM = 0.0f;
                    group.DeviationDeg = 0.0f;
                }
                else
                {
                    // The previous calibration is still applied; mark it degraded until a retry succeeds.
                    group.State = CalibrationState.Degraded;
                    group.Message = $"Recalibration failed: {error.Message}; keeping the previous calibration";
                }
            }
        }

        Save();

        lock (_lock)
            return _groups.TryGetValue(groupId, out var updated) ? ToStatus(groupId, updated) : null;
    }

    private CalibrationStatus? HandleContinuous(string groupId, Transform referencePose, Transform trackerTransform)
    {
        bool shouldReport;
        bool shouldSave;
        lock (_lock)
        {
            if (!_groups.TryGetValue(groupId, out var group))
                return null;

            var now = NowMs();
            shouldReport = now - group.LastContinuousReportMs >= ContinuousReportIntervalMs;
            shouldSave = false;

            var (updated, deviationM, deviationDeg) = Solver.ContinuousUpdate(group.Transform, referencePose, trackerTransform, ContinuousAlpha);
            if (deviationM > 2.0f || deviationDeg > 90.0f)
            {
                if (group.AnomalyStartedMs is { } started)
                {
                    if (now - started > AnomalyTimeoutMs)
                    {
                        group.State = CalibrationState.Degraded;
                        group.Message = "tracking anomaly detected; recalibrate";
                        group.AnomalyStartedMs = null;
                    }
                }
                else
                {
                    group.AnomalyStartedMs = now;
                }
            }
            else
            {
                group.AnomalyStartedMs = null;
                group.Transform = updated;
                group.State = CalibrationState.Calibrated;
                group.DeviationM = deviationM;
                group.DeviationDeg = deviationDeg;
                group.Message = "continuous calibration active";
                group.Dirty = true;

                if (now - group.LastSaveMs >= ContinuousSaveIntervalMs)
                {
                    group.LastSaveMs = now;
                    shouldSave = true;
                }
            }

            if (shouldReport)
                group.LastContinuousReportMs = now;
        }

        if (shouldSave || shouldReport)
            Save();

        if (!shouldReport)
            return null;

        lock (_lock)
            return _groups.TryGetValue(groupId, out var group) ? ToStatus(groupId, group) : null;
    }

    public List<CalibrationStatus> Statuses()
    {
        lock (_lock)
            return _groups.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => ToStatus(pair.Key, pair.Value)).ToList();
    }

    public CalibrationStatus? Status(string groupId)
    {
        lock (_lock)
            return _groups.TryGetValue(groupId, out var group) ? ToStatus(groupId, group) : null;
    }

    private void Save()
    {
        CalibrationFileDto file;
        lock (_lock)
        {
            var groups = new Dictionary<string, PersistedGroupDto>();
            foreach (var (id, group) in _groups)
            {
                if (!group.Dirty && group.Transform == Transform.Identity &&
                    group.State is not (CalibrationState.Calibrated or CalibrationState.Degraded))
                {
                    continue;
                }

                groups[id] = new PersistedGroupDto
                {
                    Mode = ModeName(group.Mode),
                    State = StateName(group.State),
                    Reference = ReferenceName(group.Reference),
                    CalibrationTracker = group.CalibrationTracker,
                    SpaceFingerprint = null,
                    Transform = new TransformDto
                    {
                        Position = [group.Transform.Position.X, group.Transform.Position.Y, group.Transform.Position.Z],
                        Orientation =
                        [
                            group.Transform.Orientation.X, group.Transform.Orientation.Y,
                            group.Transform.Orientation.Z, group.Transform.Orientation.W,
                        ],
                    },
                    DeviationM = group.DeviationM,
                    DeviationDeg = group.DeviationDeg,
                };
            }

            file = new CalibrationFileDto { Version = 1, Groups = groups };
        }

        string json;
        try
        {
            json = JsonSerializer.Serialize(file, JsonOptions);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not serialise calibrations: {ex.Message}");
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var tmp = Path.ChangeExtension(_path, ".json.tmp");
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"could not write calibrations {_path}: {ex.Message}");
        }
    }

    private static bool TrySelectPose(ReferenceFrame frame, ReferenceDevice reference, out Transform transform)
    {
        Pose pose;
        uint flag;
        switch (reference)
        {
            case ReferenceDevice.LeftController:
                pose = frame.Left;
                flag = ReferenceConstants.ReferenceFlagLeft;
                break;
            case ReferenceDevice.RightController:
                pose = frame.Right;
                flag = ReferenceConstants.ReferenceFlagRight;
                break;
            default:
                pose = frame.Hmd;
                flag = ReferenceConstants.ReferenceFlagHmd;
                break;
        }

        if ((frame.Flags & flag) == 0 || !pose.IsValid || !pose.HasPosition || !pose.HasOrientation)
        {
            transform = default;
            return false;
        }

        transform = Transform.FromPose(pose);
        return true;
    }

    private static CalibrationStatus ToStatus(string groupId, GroupCalibration group)
    {
        float progress;
        if (group.State is CalibrationState.Calibrated or CalibrationState.Degraded)
            progress = 1.0f;
        else if (group.RequiredSamples > 0)
            progress = Math.Min(1.0f, group.Samples.Count / (float)group.RequiredSamples);
        else
            progress = 0.0f;

        return new CalibrationStatus
        {
            Group = groupId,
            State = StateName(group.State),
            Progress = progress,
            Samples = (uint)group.Samples.Count,
            Required = (uint)group.RequiredSamples,
            DeviationM = group.DeviationM,
            DeviationDeg = group.DeviationDeg,
            Message = group.Message,
        };
    }

    private static string Format(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    private static ReferenceDevice ReferenceFromRequest(string value) => value switch
    {
        "left_controller" or "left" => ReferenceDevice.LeftController,
        "right_controller" or "right" => ReferenceDevice.RightController,
        _ => ReferenceDevice.Hmd,
    };

    public static string ModeName(CalibrationMode mode) => mode switch
    {
        CalibrationMode.None => "none",
        CalibrationMode.OneShot => "one_shot",
        CalibrationMode.Continuous => "continuous",
        CalibrationMode.TranslationOnly => "translation_only",
        _ => "none",
    };

    public static string StateName(CalibrationState state) => state switch
    {
        CalibrationState.Uncalibrated => "uncalibrated",
        CalibrationState.Calibrating => "calibrating",
        CalibrationState.Calibrated => "calibrated",
        CalibrationState.Degraded => "degraded",
        CalibrationState.Failed => "failed",
        _ => "uncalibrated",
    };

    public static string ReferenceName(ReferenceDevice reference) => reference switch
    {
        ReferenceDevice.LeftController => "left_controller",
        ReferenceDevice.RightController => "right_controller",
        _ => "hmd",
    };

    private static CalibrationMode ParseMode(string value) => value switch
    {
        "none" => CalibrationMode.None,
        "one_shot" => CalibrationMode.OneShot,
        "continuous" => CalibrationMode.Continuous,
        "translation_only" => CalibrationMode.TranslationOnly,
        _ => throw new InvalidOperationException($"unknown calibration mode '{value}'"),
    };

    private static CalibrationState ParseState(string value) => value switch
    {
        "uncalibrated" => CalibrationState.Uncalibrated,
        "calibrating" => CalibrationState.Calibrating,
        "calibrated" => CalibrationState.Calibrated,
        "degraded" => CalibrationState.Degraded,
        "failed" => CalibrationState.Failed,
        _ => throw new InvalidOperationException($"unknown calibration state '{value}'"),
    };

    private static ReferenceDevice ParseReference(string value) => value switch
    {
        "hmd" => ReferenceDevice.Hmd,
        "left_controller" => ReferenceDevice.LeftController,
        "right_controller" => ReferenceDevice.RightController,
        _ => throw new InvalidOperationException($"unknown reference device '{value}'"),
    };
}
