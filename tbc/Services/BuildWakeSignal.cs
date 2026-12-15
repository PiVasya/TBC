using Npgsql;

namespace tbc.Services;

// Captured before each scan, so a notification arriving during the scan cannot
// be lost between an empty SELECT and going to sleep. All consumers wake up.
public sealed class BuildWakeSignal
{
    public const string Channel = "tbc_build_queue";
    private readonly object _gate = new();
    private TaskCompletionSource _next = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Next { get { lock (_gate) return _next.Task; } }
    public void Pulse()
    {
        TaskCompletionSource previous;
        lock (_gate) { previous = _next; _next = NewSignal(); }
        previous.TrySetResult();
    }
}

public sealed class PostgresQueueListener(IConfiguration configuration, BuildWakeSignal signal,
    LiveEvents live, ILogger<PostgresQueueListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default")
                    ?? throw new InvalidOperationException("Default connection string is missing."))
                { Pooling = false, Multiplexing = false, KeepAlive = 30 };
                await using var connection = new NpgsqlConnection(settings.ConnectionString);
                await connection.OpenAsync(stoppingToken);
                connection.Notification += (_, notification) =>
                {
                    if (notification.Channel != BuildWakeSignal.Channel) return;
                    signal.Pulse();
                    live.Invalidate("bots");
                };
                await using (var listen = new NpgsqlCommand("LISTEN tbc_build_queue", connection))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                // LISTEN is installed before scanning the durable queue, including
                // work committed during a connection outage or before startup.
                signal.Pulse();
                live.Invalidate("bots");
                logger.LogInformation("Listening for PostgreSQL build queue notifications");
                while (!stoppingToken.IsCancellationRequested)
                    await connection.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Build queue notification connection lost ({ErrorType}); reconnecting", ex.GetType().Name);
                try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }
}
