using System.Diagnostics;

namespace tbc.Services;

// Docker's own event stream replaces browser-side polling of container state.
// The API already uses the Docker CLI for image builds; no new dependency.
public sealed class DockerEventsWorker(LiveEvents live, ILogger<DockerEventsWorker> logger) : BackgroundService
{
    private static readonly HashSet<string> Relevant = new(StringComparer.Ordinal)
    { "create", "start", "stop", "die", "destroy", "restart", "pause", "unpause", "kill", "rename", "oom" };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var start = new ProcessStartInfo("docker")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                    CreateNoWindow = true
                };
                // Replay events since just before connecting, so the first
                // snapshot and subscription cannot leave a startup gap.
                foreach (var arg in new[] { "events", "--since", DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--filter", "type=container", "--format", "{{.Action}}" }) start.ArgumentList.Add(arg);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker event stream did not start.");
                using var registration = stoppingToken.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } });
                var stderr = process.StandardError.ReadToEndAsync(stoppingToken);
                try
                {
                    live.Invalidate("containers");
                    string? line;
                    while ((line = await process.StandardOutput.ReadLineAsync(stoppingToken)) is not null)
                        if (Relevant.Contains(line.Trim())) live.Invalidate("containers");
                    await process.WaitForExitAsync(stoppingToken);
                    await stderr;
                }
                finally
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Docker event stream unavailable ({ErrorType})", ex.GetType().Name); }
            if (stoppingToken.IsCancellationRequested) break;
            live.Invalidate("containers");
            // Reconnection backoff only. No recurring Docker list request.
            try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
