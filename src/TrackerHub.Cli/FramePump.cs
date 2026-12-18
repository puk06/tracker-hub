using System.Threading.Channels;
using TrackerHub.Client;
using TrackerHub.Protocol;

namespace TrackerHub.Cli;

/// <summary>Reads frames in the background so commands never block on the socket.</summary>
internal sealed class FramePump : IDisposable
{
    private readonly Channel<Frame> _frames = Channel.CreateUnbounded<Frame>();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;

    public FramePump(ConsumerConnection connection)
    {
        _task = Task.Run(async () =>
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                    _frames.Writer.TryWrite(await connection.ReadFrameAsync(_cts.Token).ConfigureAwait(false));
            }
            catch (Exception)
            {
                // Connection closed; readers see a completed channel.
            }
            finally
            {
                _frames.Writer.TryComplete();
            }
        });
    }

    /// <summary>Returns the next frame, or null when the timeout elapses.</summary>
    public async Task<Frame?> ReadAsync(TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        try
        {
            return await _frames.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ChannelClosedException)
        {
            throw new IOException("connection closed");
        }
    }

    public async Task<Frame> ReadRequiredAsync(TimeSpan timeout)
        => await ReadAsync(timeout).ConfigureAwait(false) ?? throw new TimeoutException($"timed out waiting for the hub");

    /// <summary>Reads calibration status frames for the given window, ignoring everything else.</summary>
    public async Task<List<CalibrationStatus>> DrainCalibrationsAsync(TimeSpan window)
    {
        var statuses = new List<CalibrationStatus>();
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            var frame = await ReadAsync(deadline - DateTime.UtcNow).ConfigureAwait(false);
            if (frame is null)
                break;
            if (frame.Type == MessageType.CalibrationStatus)
            {
                try
                {
                    statuses.Add(CborCodec.DecodeCalibrationStatus(frame.Payload));
                }
                catch (ProtocolException)
                {
                    // Ignore malformed frames while draining.
                }
            }
        }

        return statuses;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _task.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
            // Reader stopped with the connection.
        }

        _cts.Dispose();
    }
}
