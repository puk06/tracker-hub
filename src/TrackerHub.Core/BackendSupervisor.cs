using System.Diagnostics;

namespace TrackerHub.Core;

/// <summary>Starts a backend process and restarts it with exponential backoff.</summary>
public sealed class BackendSupervisor
{
    private readonly BackendConfig _config;
    private readonly string _backendSocket;

    public BackendSupervisor(BackendConfig config, string backendSocket)
    {
        _config = config;
        _backendSocket = backendSocket;
    }

    public async Task RunAsync(CancellationToken shutdown)
    {
        var backoff = TimeSpan.FromSeconds(1);

        while (!shutdown.IsCancellationRequested)
        {
            Log.Info($"backend={_config.Name} starting backend exec={_config.Exec}");
            var started = Stopwatch.GetTimestamp();
            Process? process = null;
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = _config.Exec,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                };
                foreach (var argument in _config.Args)
                    startInfo.ArgumentList.Add(argument);
                startInfo.Environment["TRACKER_HUB_BACKEND_SOCKET"] = _backendSocket;
                startInfo.Environment["TRACKER_HUB_BACKEND_NAME"] = _config.Name;

                process = Process.Start(startInfo) ?? throw new InvalidOperationException("process did not start");
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // Ignore: the backend may have exited immediately.
                }

                try
                {
                    await process.WaitForExitAsync(shutdown).ConfigureAwait(false);
                    Log.Warn($"backend={_config.Name} backend exited code={process.ExitCode}");
                }
                catch (OperationCanceledException)
                {
                    Log.Info($"backend={_config.Name} stopping backend");
                    await TerminateAsync(process).ConfigureAwait(false);
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warn($"backend={_config.Name} could not start backend: {ex.Message}");
            }
            finally
            {
                process?.Dispose();
            }

            if (!_config.Restart)
                break;

            var elapsed = Stopwatch.GetElapsedTime(started);
            if (elapsed >= TimeSpan.FromSeconds(30))
                backoff = TimeSpan.FromSeconds(1);

            Log.Info($"backend={_config.Name} restarting backend delay_ms={(long)backoff.TotalMilliseconds}");

            try
            {
                await Task.Delay(backoff, shutdown).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }

        Log.Info($"backend={_config.Name} backend supervisor stopped");
    }

    private async Task TerminateAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                Native.TryKill(process.Id, Native.SigTerm);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log.Warn($"backend={_config.Name} backend did not stop after SIGTERM; killing it");
            try
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.Warn($"backend={_config.Name} could not kill backend: {ex.Message}");
            }
        }
    }
}
