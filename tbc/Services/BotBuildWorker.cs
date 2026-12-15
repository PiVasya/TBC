namespace tbc.Services;

// Polls the durable PostgreSQL queue. Each iteration gets a fresh DbContext and
// Docker service scope. Parallelism is bounded per API process; claims and bot
// gates coordinate different replicas sharing the same database.
public sealed class BotBuildWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<BotBuildWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("BuildWorker:Enabled", true))
        {
            logger.LogInformation("Bot build worker disabled");
            return Task.CompletedTask;
        }
        var parallelism = Math.Clamp(configuration.GetValue("BuildWorker:Parallelism", 1), 1, 8);
        logger.LogInformation("Bot build worker started with {Parallelism} consumer(s)", parallelism);
        return Task.WhenAll(Enumerable.Range(0, parallelism).Select(_ => ConsumeAsync(stoppingToken)));
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool processed;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var runner = scope.ServiceProvider.GetRequiredService<BotBuildJobRunner>();
                    processed = await runner.RunNextAsync(stoppingToken);
                }
                if (!processed)
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Bot build worker polling failed ({ErrorType}); will poll again", ex.GetType().Name);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }
}
