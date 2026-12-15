namespace tbc.Services;

// Durable queue, event-driven wakeup. The LISTEN connection is shared across
// consumers. There are no periodic SELECTs when the queue is empty.
public sealed class BotBuildWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<BotBuildWorker> logger, BuildWakeSignal signal, PostgresBotOperationGate gate) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("BuildWorker:Enabled", true))
        {
            logger.LogInformation("Bot build worker disabled");
            return Task.CompletedTask;
        }
        var parallelism = Math.Clamp(configuration.GetValue("BuildWorker:Parallelism", 1), 1, 8);
        logger.LogInformation("Bot build worker started with {Parallelism} event-driven consumer(s)", parallelism);
        return Task.WhenAll(Enumerable.Range(0, parallelism).Select(_ => ConsumeAsync(stoppingToken)));
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var wake = signal.Next; // subscribe before reading the queue
                bool processed;
                int? busyBotId;
                bool sawCandidates;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var runner = scope.ServiceProvider.GetRequiredService<BotBuildJobRunner>();
                    processed = await runner.RunNextAsync(stoppingToken);
                    busyBotId = runner.BusyBotId;
                    sawCandidates = runner.SawCandidates;
                }
                if (processed) continue;
                if (busyBotId is int botId)
                {
                    // A publication can commit just before releasing its gate.
                    // Wait for that lock OR newly queued work, whichever arrives
                    // first. This also handles a crashed lock owner: PostgreSQL
                    // releases the session lock, without any recovery/replay.
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    var available = gate.WaitForAvailabilityAsync(botId, wait.Token);
                    var winner = await Task.WhenAny(wake, available);
                    if (winner == wake) wait.Cancel();
                    try { await available; }
                    catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
                }
                else if (!sawCandidates) await wake.WaitAsync(stoppingToken);
                // A stale candidate batch may have been claimed by other
                // consumers. Rescan once rather than sleeping on that snapshot.
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Bot build worker failed ({ErrorType}); retrying after infrastructure failure", ex.GetType().Name);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }
}
