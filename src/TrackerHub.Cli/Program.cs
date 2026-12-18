using System.Globalization;
using TrackerHub.Cli;
using TrackerHub.Client;
using TrackerHub.Protocol;

const string ClientVersion = "0.1.0";

string? socket = null;
string? runtimeDir = null;
string? subcommand = null;
var rest = new List<string>();

static void PrintHelp()
{
    Console.WriteLine("""
        Tracker Hub command line client

        Usage: tracker-hubctl [OPTIONS] <COMMAND>

        Commands:
          status                    Show the server and tracker summary
          list                      List trackers
          set-enabled <ID> <BOOL>   Enable or disable a tracker
          set-role <ID> <ROLE>      Set a tracker role
          set-power <ID> <POWER>    Request a hardware power change
          poses                     Print live calibrated tracker poses
          calibrate <GROUP> <TRACKER>  Start a calibration
          cancel <GROUP>            Cancel a calibration

        Options:
          --socket <SOCKET>         Consumer socket path
          --runtime-dir <DIR>       Runtime directory containing consumer.sock
          -h, --help                Print help
          -V, --version             Print version
        """);
}

try
{
    var i = 0;
    while (i < args.Length)
    {
        var argument = args[i];
        if (subcommand is null)
        {
            if (argument == "--socket") socket = NextValue();
            else if (argument == "--runtime-dir") runtimeDir = NextValue();
            else if (argument is "-h" or "--help") { PrintHelp(); return 0; }
            else if (argument is "-V" or "--version") { Console.WriteLine($"tracker-hubctl {ClientVersion}"); return 0; }
            else if (argument.StartsWith('-')) throw new UsageException($"unexpected argument '{argument}' found");
            else subcommand = argument;
        }
        else
        {
            if (argument is "-h" or "--help" && !rest.Contains("--"))
            {
                PrintHelp();
                return 0;
            }

            rest.Add(argument);
        }

        i++;
    }

    string NextValue()
    {
        if (i + 1 >= args.Length)
            throw new UsageException($"a value is required for '{args[i]}' but none was supplied");
        return args[++i];
    }

    if (subcommand is null)
    {
        Console.Error.WriteLine("error: a command is required");
        PrintHelp();
        return 2;
    }

    var socketPath = SocketPaths.ResolveConsumerSocket(socket, runtimeDir);
    return await RunAsync(subcommand, rest, socketPath);
}
catch (UsageException ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

async Task<int> RunAsync(string command, List<string> commandArgs, string socketPath)
{
    switch (command)
    {
        case "status":
        {
            RequirePositionals(commandArgs, 0, 0, "status");
            await using var connection = await ConnectAsync(socketPath, poses: false);
            using var pump = new FramePump(connection);
            Console.WriteLine($"Tracker Hub {connection.Welcome.ServerVersion} (protocol {connection.Welcome.Protocol}, session {connection.Welcome.SessionId})");
            Console.WriteLine($"trackers: {connection.InitialTrackers.Trackers.Count}");
            PrintTrackers(connection.InitialTrackers.Trackers);
            foreach (var status in await pump.DrainCalibrationsAsync(TimeSpan.FromMilliseconds(300)))
                PrintCalibration(status);
            return 0;
        }
        case "list":
        {
            RequirePositionals(commandArgs, 0, 0, "list");
            await using var connection = await ConnectAsync(socketPath, poses: false);
            PrintTrackers(connection.InitialTrackers.Trackers);
            return 0;
        }
        case "set-enabled":
        {
            var positionals = RequirePositionals(commandArgs, 2, 2, "set-enabled");
            var id = positionals[0];
            if (!bool.TryParse(positionals[1], out var enabled))
                throw new UsageException($"invalid value '{positionals[1]}' for '<ENABLED>': provided string was not `true` or `false`");
            await using var connection = await ConnectAsync(socketPath, poses: false);
            using var pump = new FramePump(connection);
            await connection.SendSetEnabledAsync(id, enabled);
            await WaitForStateAsync(pump, id);
            return 0;
        }
        case "set-role":
        {
            var positionals = RequirePositionals(commandArgs, 2, 2, "set-role");
            var id = positionals[0];
            var role = positionals[1];
            await using var connection = await ConnectAsync(socketPath, poses: false);
            using var pump = new FramePump(connection);
            await connection.SendSetRoleAsync(id, role);
            await WaitForStateAsync(pump, id);
            return 0;
        }
        case "set-power":
        {
            var positionals = RequirePositionals(commandArgs, 2, 2, "set-power");
            var id = positionals[0];
            var power = positionals[1];
            await using var connection = await ConnectAsync(socketPath, poses: false);
            using var pump = new FramePump(connection);
            await connection.SendSetPowerAsync(id, power);
            var frame = await pump.ReadAsync(TimeSpan.FromMilliseconds(500));
            if (frame is { } response && response.Type == MessageType.Error)
                throw new Exception(FormatError(CborCodec.DecodeErrorPayload(response.Payload)));
            Console.WriteLine($"power command sent for {id}");
            return 0;
        }
        case "poses":
        {
            var (positionals, options) = ParseOptions(commandArgs, ["--seconds", "--interval-ms"]);
            if (positionals.Count != 0)
                throw new UsageException($"unexpected argument '{positionals[0]}' found");
            var seconds = ParseULong(options.GetValueOrDefault("--seconds", "5"), "--seconds");
            var intervalMs = ParseULong(options.GetValueOrDefault("--interval-ms", "1000"), "--interval-ms");
            await using var connection = await ConnectAsync(socketPath, poses: true);
            using var pump = new FramePump(connection);
            await PrintPosesAsync(connection.InitialTrackers.Trackers, pump, seconds, intervalMs);
            return 0;
        }
        case "calibrate":
        {
            var (positionals, options) = ParseOptions(commandArgs, ["--reference", "--mode", "--samples"]);
            if (positionals.Count != 2)
                throw new UsageException("calibrate requires <GROUP> and <TRACKER>");
            var group = positionals[0];
            var tracker = positionals[1];
            var reference = options.GetValueOrDefault("--reference", "hmd");
            var mode = options.GetValueOrDefault("--mode", "one_shot");
            int samples;
            if (options.TryGetValue("--samples", out var samplesText))
            {
                var parsed = ParseUInt(samplesText, "--samples");
                samples = SamplesSettings.Clamp((int)Math.Min(parsed, int.MaxValue));
                SamplesSettings.Save(samples);
            }
            else
            {
                samples = SamplesSettings.Load();
            }

            var request = new Calibrate
            {
                Group = group,
                Tracker = tracker,
                Reference = reference,
                Mode = mode,
                Samples = (uint)samples,
                Reset = false,
            };
            var continuous = mode == "continuous";

            await using var connection = await ConnectAsync(socketPath, poses: false);
            using var pump = new FramePump(connection);

            // The server sends existing calibration statuses right after the
            // tracker list. Drain them so the first status we read is the
            // response to this request.
            await pump.DrainCalibrationsAsync(TimeSpan.FromMilliseconds(100));
            await connection.SendCalibrateAsync(request);

            while (true)
            {
                var status = await WaitForCalibrationStatusAsync(pump, TimeSpan.FromSeconds(60));
                PrintCalibration(status);
                if (status.State != "calibrating" || continuous)
                    break;
            }

            return 0;
        }
        case "cancel":
        {
            var positionals = RequirePositionals(commandArgs, 1, 1, "cancel");
            var group = positionals[0];
            await using var connection = await ConnectAsync(socketPath, poses: false);
            using var pump = new FramePump(connection);
            await pump.DrainCalibrationsAsync(TimeSpan.FromMilliseconds(100));
            await connection.SendCancelCalibrationAsync(group);
            var status = await WaitForCalibrationStatusAsync(pump, TimeSpan.FromSeconds(10));
            Console.WriteLine($"{status.Group}: {status.State} - {status.Message}");
            return 0;
        }
        default:
            throw new UsageException($"unrecognized subcommand '{command}'");
    }
}

async Task<ConsumerConnection> ConnectAsync(string socketPath, bool poses)
{
    try
    {
        return await ConsumerConnection.ConnectAsync(socketPath, "tracker-hubctl", ClientVersion, poses);
    }
    catch (Exception ex) when (ex is not ProtocolException)
    {
        throw new Exception($"connecting to {socketPath}: {ex.Message}", ex);
    }
}

static List<string> RequirePositionals(List<string> commandArgs, int min, int max, string command)
{
    foreach (var argument in commandArgs)
    {
        if (argument.StartsWith('-'))
            throw new UsageException($"unexpected argument '{argument}' found");
    }

    if (commandArgs.Count < min)
        throw new UsageException($"{command} requires more arguments");
    if (commandArgs.Count > max)
        throw new UsageException($"unexpected argument '{commandArgs[max]}' found");
    return commandArgs;
}

static (List<string> Positionals, Dictionary<string, string> Options) ParseOptions(List<string> commandArgs, string[] valueOptions)
{
    var positionals = new List<string>();
    var options = new Dictionary<string, string>();
    var allowed = valueOptions.ToHashSet();
    for (var i = 0; i < commandArgs.Count; i++)
    {
        var argument = commandArgs[i];
        if (argument.StartsWith("--"))
        {
            if (!allowed.Contains(argument))
                throw new UsageException($"unexpected argument '{argument}' found");
            if (i + 1 >= commandArgs.Count)
                throw new UsageException($"a value is required for '{argument}' but none was supplied");
            options[argument] = commandArgs[++i];
        }
        else if (argument.StartsWith('-'))
        {
            throw new UsageException($"unexpected argument '{argument}' found");
        }
        else
        {
            positionals.Add(argument);
        }
    }

    return (positionals, options);
}

static ulong ParseULong(string text, string option)
{
    if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        throw new UsageException($"invalid value '{text}' for '{option}'");
    return value;
}

static uint ParseUInt(string text, string option)
{
    if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        throw new UsageException($"invalid value '{text}' for '{option}'");
    return value;
}

static async Task WaitForStateAsync(FramePump pump, string id)
{
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
    while (DateTime.UtcNow < deadline)
    {
        var frame = await pump.ReadAsync(deadline - DateTime.UtcNow)
            ?? throw new TimeoutException("timed out waiting for tracker state");
        if (frame.Type == MessageType.Error)
            throw new Exception(FormatError(CborCodec.DecodeErrorPayload(frame.Payload)));
        if (frame.Type == MessageType.TrackerState)
        {
            var update = CborCodec.DecodeTrackerStateUpdate(frame.Payload);
            if (update.Id is null || update.Id == id)
            {
                Console.WriteLine($"{id}: connected={OptionBool(update.Connected)} enabled={OptionBool(update.Enabled)} role={OptionString(update.Role)} battery={OptionByte(update.Battery)}");
                return;
            }
        }
    }

    throw new TimeoutException("timed out waiting for tracker state");
}

static async Task<CalibrationStatus> WaitForCalibrationStatusAsync(FramePump pump, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (true)
    {
        var remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new TimeoutException("timed out waiting for calibration status");
        var frame = await pump.ReadAsync(remaining)
            ?? throw new TimeoutException("timed out waiting for calibration status");
        if (frame.Type == MessageType.Error)
            throw new Exception(FormatError(CborCodec.DecodeErrorPayload(frame.Payload)));
        if (frame.Type == MessageType.CalibrationStatus)
            return CborCodec.DecodeCalibrationStatus(frame.Payload);
    }
}

static async Task PrintPosesAsync(IReadOnlyList<TrackerInfo> trackers, FramePump pump, ulong seconds, ulong intervalMs)
{
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
    var interval = TimeSpan.FromMilliseconds(Math.Max(intervalMs, 100UL));
    var nextPrint = DateTime.UtcNow;
    var latest = new Dictionary<ushort, TrackerPose>();

    while (DateTime.UtcNow < deadline)
    {
        var now = DateTime.UtcNow;
        var remaining = deadline - now;
        var untilPrint = nextPrint > now ? nextPrint - now : TimeSpan.Zero;
        var wait = remaining < untilPrint ? remaining : untilPrint;
        if (wait > TimeSpan.Zero)
        {
            var frame = await pump.ReadAsync(wait);
            if (frame is { Type: var type } && type == MessageType.TrackerPose)
            {
                try
                {
                    var pose = TrackerPose.Decode(frame.Payload);
                    latest[pose.TrackerIndex] = pose;
                }
                catch (ProtocolException)
                {
                    // Ignore malformed poses.
                }
            }
        }

        now = DateTime.UtcNow;
        if (now >= nextPrint)
        {
            PrintPoses(trackers, latest);
            nextPrint += interval;
            if (nextPrint <= now)
                nextPrint = now + interval;
        }
    }
}

static void PrintPoses(IReadOnlyList<TrackerInfo> trackers, Dictionary<ushort, TrackerPose> poses)
{
    if (poses.Count == 0)
    {
        Console.WriteLine("no tracker poses");
        return;
    }

    Console.WriteLine($"{"INDEX",5}  {"ID",-34}  {"X",9} {"Y",9} {"Z",9}");
    foreach (var index in poses.Keys.OrderBy(index => index))
    {
        var pose = poses[index];
        var id = trackers.FirstOrDefault(tracker => tracker.Index == index)?.Id ?? "?";
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{index,5}  {id,-34}  {pose.Pose.Position.X,9:F3} {pose.Pose.Position.Y,9:F3} {pose.Pose.Position.Z,9:F3}"));
    }
}

static void PrintTrackers(IReadOnlyList<TrackerInfo> trackers)
{
    if (trackers.Count == 0)
    {
        Console.WriteLine("no trackers");
        return;
    }

    Console.WriteLine($"{"INDEX",5}  {"STATE",-12}  {"ON",-3}  {"ROLE",-14}  {"BAT",-4}  {"SOURCE",-16}  ID");
    foreach (var tracker in trackers)
    {
        var battery = tracker.Battery?.ToString(CultureInfo.InvariantCulture) ?? "-";
        Console.WriteLine($"{tracker.Index,5}  {(tracker.Connected ? "connected" : "disconnected"),-12}  {(tracker.Enabled ? "yes" : "no"),-3}  {tracker.Role,-14}  {battery,-4}  {tracker.Source,-16}  {tracker.Id}");
    }
}

static void PrintCalibration(CalibrationStatus status)
{
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"{status.Group}: {status.State} ({status.Progress * 100:F0}%, {status.Samples}/{status.Required}) {status.DeviationM * 100:F2} cm, {status.DeviationDeg:F1} deg - {status.Message}"));
}

static string FormatError(ErrorPayload error) => $"{error.Code}: {error.Message}";

static string OptionBool(bool? value) => value is null ? "None" : $"Some({(value.Value ? "true" : "false")})";

static string OptionByte(byte? value) => value is null ? "None" : $"Some({value.Value.ToString(CultureInfo.InvariantCulture)})";

static string OptionString(string? value) => value is null ? "None" : $"Some(\"{value}\")";

internal sealed class UsageException(string message) : Exception(message);
