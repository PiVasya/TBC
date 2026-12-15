using tbc.Models.Entities;
using static tbc.Models.Entities.BotBuildJobStatus;

namespace tbc.Services;

// One scoped runner processes at most one job. All Docker operations and status
// transitions share the existing per-bot advisory lock. Never call this from HTTP.
public sealed class BotBuildJobRunner(BotBuildQueue queue, Func<BotService> getBots,
    IBotOperationGate gate, ILogger<BotBuildJobRunner> logger, LiveEvents? live = null, OperationTrace? trace = null)
{
    public int? BusyBotId { get; private set; }
    public bool SawCandidates { get; private set; }

    public async Task<bool> RunNextAsync(CancellationToken stoppingToken = default)
    {
        BusyBotId = null;
        // Skip a bounded batch of busy bots rather than claiming jobs that cannot run.
        var candidates = await queue.PeekQueuedAsync(32, stoppingToken);
        SawCandidates = candidates.Count != 0;
        foreach (var candidate in candidates)
        {
            stoppingToken.ThrowIfCancellationRequested();
            IAsyncDisposable lease;
            try { lease = await gate.AcquireAsync(candidate.BotId); }
            catch (BotOperationBusyException) { BusyBotId ??= candidate.BotId; continue; }

            await using (lease)
            {
                var job = await queue.TryClaimAsync(candidate, stoppingToken);
                if (job is null) continue; // cancelled or taken since the peek

                // Once claimed, finish the operation and rollback if needed. Do not
                // abandon Docker mid-switch merely because host shutdown was requested.
                await ExecuteClaimedAsync(job);
                return true;
            }
        }
        return false;
    }

    private async Task ExecuteClaimedAsync(BotBuildJob job)
    {
        var claim = job.ClaimId!.Value;
        var stage = Generating;
        trace?.BeginBuild(job.Id, job.BotId, job.Kind);
        live?.Invalidate("bots");
        async Task AdvanceAsync(string next)
        {
            if (!await queue.TryAdvanceAsync(job.Id, claim, stage, next))
                throw new InvalidOperationException("Build claim or expected stage was lost.");
            stage = next;
            live?.Invalidate(next == Completed ? "all" : "bots");
            logger.LogInformation("Build job {JobId} for bot {BotId}: {Stage}", job.Id, job.BotId, stage);
        }

        logger.LogInformation("Claimed build job {JobId} for bot {BotId}, schema {SchemaId}",
            job.Id, job.BotId, job.SchemaId);
        try
        {
            var result = await getBots().ExecuteClaimedBuildAsync(job, AdvanceAsync);
            if (result.RequiresReconciliation)
            {
                // Do not release the active-job interlock on an ambiguous Docker/DB
                // outcome. A later recovery step must reconcile it before replay.
                trace?.Finish("unknown");
                live?.Invalidate();
                logger.LogError("Build job {JobId} for bot {BotId} needs reconciliation: {Error}",
                    job.Id, job.BotId, result.Error);
                return;
            }
            if (result.Error is null)
            {
                await AdvanceAsync(Completed);
                trace?.Advance(10);
                trace?.Finish("succeeded");
                return;
            }
            if (!await queue.TryFailAsync(job.Id, claim, stage, result.Error))
                throw new InvalidOperationException("Could not record build failure for this claim.");
            trace?.Finish("failed");
            live?.Invalidate();
            logger.LogWarning("Build job {JobId} for bot {BotId} failed during {Stage}: {Error}",
                job.Id, job.BotId, stage, result.Error);
        }
        catch (Exception ex)
        {
            // Infrastructure/claim failures can have an ambiguous outcome. Leave the
            // row in its recorded stage; never retry an executing job automatically.
            // Avoid copying exception details or build inputs into the job record.
            trace?.Finish("unknown");
            live?.Invalidate();
            logger.LogError("Build job {JobId} for bot {BotId} interrupted at {Stage} ({ErrorType}); reconciliation required",
                job.Id, job.BotId, stage, ex.GetType().Name);
        }
    }
}
