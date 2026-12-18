using System.Diagnostics;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.FakeBackend;

public sealed record FakeBackendOptions
{
    public string SocketPath { get; init; } = "";
    public int Trackers { get; init; } = 3;
    public double Rate { get; init; } = 50.0;
    public string Source { get; init; } = "fake:default";
}

/// <summary>Synthetic Tracker Hub backend for development and tests.</summary>
public static class FakeBackendApp
{
    private const int ClockMonotonic = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clockId, out Timespec time);

    private static long MonotonicNs()
    {
        ClockGetTime(ClockMonotonic, out var time);
        return time.Seconds * 1_000_000_000L + time.Nanoseconds;
    }

    private static byte Battery(int index) => (byte)Math.Max(0, 90 - index * 5);

    public static async Task<int> RunAsync(FakeBackendOptions options, CancellationToken ct = default)
    {
        BackendConnection connection;
        try
        {
            connection = await ConnectWithRetryAsync(options.SocketPath, options.Source, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"connecting to {options.SocketPath}: {ex.Message}");
            return 1;
        }

        await using (connection)
        {
            Console.Error.WriteLine($"connected to tracker-hub session {connection.Welcome.SessionId} (protocol {connection.Welcome.Protocol})");

            var trackers = Math.Max(1, options.Trackers);
            var enabled = Enumerable.Repeat(true, trackers).ToArray();
            var connected = Enumerable.Repeat(true, trackers).ToArray();

            for (var index = 0; index < trackers; index++)
            {
                await connection.SendTrackerAddedAsync(new TrackerAdded
                {
                    Source = options.Source,
                    BackendTrackerId = (uint)index,
                    Serial = $"FAKE{index:D3}",
                    Name = $"Fake Tracker {index}",
                    Model = "Fake Tracker",
                    Battery = Battery(index),
                    Capabilities = ["battery", "identify"],
                }, ct).ConfigureAwait(false);
            }

            Console.Error.WriteLine($"emitting {trackers} fake trackers from source {options.Source} at {options.Rate:F0} Hz");

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var started = Stopwatch.GetTimestamp();
            var period = TimeSpan.FromSeconds(1.0 / Math.Max(options.Rate, 1.0));

            async Task TickLoopAsync()
            {
                using var timer = new PeriodicTimer(period);
                try
                {
                    while (await timer.WaitForNextTickAsync(linked.Token).ConfigureAwait(false))
                    {
                        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                        var now = MonotonicNs();
                        for (var index = 0; index < trackers; index++)
                        {
                            var angle = elapsed * 0.8 + index * 0.7;
                            var half = angle * 0.5;
                            var pose = new Pose(
                                new Vector3((float)(Math.Cos(angle) * 0.6), 1.0f + index * 0.15f, (float)(Math.Sin(angle) * 0.6 - 1.0)),
                                new Quaternion(0.0f, (float)Math.Sin(half), 0.0f, (float)Math.Cos(half)),
                                PoseFlags.OrientationValid | PoseFlags.PositionValid | PoseFlags.OrientationTracked |
                                PoseFlags.PositionTracked | PoseFlags.LinearVelocityValid | PoseFlags.AngularVelocityValid);

                            await connection.SendPoseAsync(new BackendTrackerPose(
                                (uint)index,
                                now,
                                pose,
                                new Vector3((float)(-Math.Sin(angle) * 0.48), 0.0f, (float)(Math.Cos(angle) * 0.48)),
                                new Vector3(0.0f, 0.4f, 0.0f),
                                Battery(index),
                                connected[index],
                                enabled[index]), linked.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopping.
                }
                catch (ProtocolException)
                {
                    // Hub went away.
                }
            }

            async Task ReadLoopAsync()
            {
                try
                {
                    while (!linked.IsCancellationRequested)
                    {
                        var frame = await connection.ReadFrameAsync(linked.Token).ConfigureAwait(false);
                        if (frame.Type == MessageType.BackendControl)
                        {
                            var control = CborCodec.DecodeBackendControl(frame.Payload);
                            var index = (int)control.BackendTrackerId;
                            if (index >= enabled.Length)
                                continue;

                            if (control.Enabled is { } value)
                            {
                                enabled[index] = value;
                                Console.Error.WriteLine($"tracker {index}: enabled={value.ToString().ToLowerInvariant()}");
                                await SendStateAsync(connection, options.Source, index, connected[index], linked.Token).ConfigureAwait(false);
                            }

                            if (control.Power is { } power)
                            {
                                var on = power != "off";
                                enabled[index] = on;
                                connected[index] = on;
                                Console.Error.WriteLine($"tracker {index}: power={power}");
                                await SendStateAsync(connection, options.Source, index, on, linked.Token).ConfigureAwait(false);
                            }

                            if (control.Identify is { } duration)
                                Console.Error.WriteLine($"tracker {index}: identify for {duration} ms");

                            if (control.Pair == true)
                                Console.Error.WriteLine($"tracker {index}: pair (fake backend does nothing)");
                        }
                        else if (frame.Type == MessageType.BackendShutdown || frame.Type == MessageType.BackendBye)
                        {
                            break;
                        }
                        else
                        {
                            Console.Error.WriteLine($"ignoring message {frame.Type}");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Stopping.
                }
                catch (ProtocolException)
                {
                    // Hub went away.
                }
                finally
                {
                    linked.Cancel();
                }
            }

            var tickTask = TickLoopAsync();
            var readTask = ReadLoopAsync();
            await Task.WhenAny(tickTask, readTask).ConfigureAwait(false);
            linked.Cancel();
            try
            {
                await Task.WhenAll(tickTask, readTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }

        Console.Error.WriteLine("fake backend stopping");
        return 0;
    }

    private static async Task SendStateAsync(BackendConnection connection, string source, int index, bool connected, CancellationToken ct)
    {
        await connection.SendTrackerStateAsync(new BackendTrackerState
        {
            Source = source,
            BackendTrackerId = (uint)index,
            Connected = connected,
            Battery = Battery(index),
            State = connected ? "connected" : "disconnected",
        }, ct).ConfigureAwait(false);
    }

    private static async Task<BackendConnection> ConnectWithRetryAsync(string socketPath, string source, CancellationToken ct)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(10.0 * Stopwatch.Frequency);
        var hello = new BackendHello
        {
            Protocol = ProtocolRange.Current,
            Backend = "fake-backend",
            BackendVersion = "0.1.0",
            Sources =
            [
                new SourceInfo
                {
                    Id = source,
                    Kind = "fake",
                    DisplayName = "Fake Tracker Source",
                    Capabilities = ["battery", "identify"],
                },
            ],
        };

        while (true)
        {
            try
            {
                return await BackendConnection.ConnectAsync(socketPath, hello, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException && Stopwatch.GetTimestamp() < deadline && !ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"waiting for tracker-hub at {socketPath}: {ex.Message}");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }
}
