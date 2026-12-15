using Microsoft.EntityFrameworkCore;
using Npgsql;
using tbc.Data;
using tbc.Models.DTO;
using tbc.Models.Entities;
using tbc.Models.Requests;

namespace tbc.Services;

// PostgreSQL-backed queue storage. Use a fresh DI scope for each worker operation.
// Enqueue is a storage primitive: production callers must hold the bot operation gate
// through publication. The worker claims only after acquiring the same gate.
public sealed class BotBuildQueue(AppDbContext db)
{
    public async Task<BotBuildJobDto> EnqueueAsync(int botId, int schemaId, string kind,
        UpdateBotRequest? settings = null, CancellationToken cancellationToken = default)
    {
        if (!BotBuildJobKind.IsValid(kind))
            throw new ArgumentException("Unknown build job kind.", nameof(kind));

        // Read a specific version belonging to this bot, never 'latest' at execution time.
        var source = await (from bot in db.BotInstances.AsNoTracking()
                            join schema in db.BotSchemas.AsNoTracking() on bot.Id equals schema.BotInstanceId
                            where bot.Id == botId && schema.Id == schemaId
                            select new { bot.Name, bot.Token, bot.AdminId, schema.Content })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("Bot or requested schema version not found.");

        var now = DateTime.UtcNow;
        var job = new BotBuildJob
        {
            BotId = botId, SchemaId = schemaId, SchemaJson = source.Content,
            Name = settings?.Name ?? source.Name,
            TelegramToken = settings?.TelegramToken ?? source.Token,
            AdminId = settings?.AdminId ?? source.AdminId,
            Kind = kind, Status = BotBuildJobStatus.Queued, CreatedAt = now, UpdatedAt = now
        };
        if (string.IsNullOrWhiteSpace(job.Name) || string.IsNullOrWhiteSpace(job.TelegramToken)
            || string.IsNullOrWhiteSpace(job.AdminId))
            throw new ArgumentException("Build settings must not be empty.");

        // SaveChanges can participate in the caller's transaction (e.g. creating a bot,
        // its first schema and its job together). The unique index handles enqueue races.
        // NOTIFY is transactional. A worker must never wake for a partially
        // published job, and an accepted job must not be committed without its
        // wakeup. Create/Rebuild already own a transaction; Start may not.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        db.BotBuildJobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync("SELECT pg_notify('tbc_build_queue', '')", cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg
            && pg.SqlState == PostgresErrorCodes.UniqueViolation
            && pg.ConstraintName == BotBuildJobStatus.ActiveBotIndex)
        {
            throw new BotOperationBusyException(botId);
        }
        finally
        {
            db.Entry(job).State = EntityState.Detached;
        }
        return ToDto(job);
    }

    public Task<BotBuildJobDto?> GetAsync(long id, CancellationToken cancellationToken = default) =>
        db.BotBuildJobs.AsNoTracking().Where(j => j.Id == id)
            .Select(j => new BotBuildJobDto(j.Id, j.BotId, j.SchemaId, j.Kind, j.Status,
                j.CreatedAt, j.UpdatedAt, j.StartedAt, j.FinishedAt, j.FailedStage, j.Error))
            .SingleOrDefaultAsync(cancellationToken);

    internal static async Task ThrowIfActiveAsync(AppDbContext db, int botId)
    {
        if (await db.BotBuildJobs.AsNoTracking().AnyAsync(j => j.BotId == botId &&
            (j.Status == BotBuildJobStatus.Queued || j.Status == BotBuildJobStatus.Generating ||
             j.Status == BotBuildJobStatus.Building || j.Status == BotBuildJobStatus.Deploying)))
            throw new BotOperationBusyException(botId);
    }

    internal Task<List<QueuedBotBuild>> PeekQueuedAsync(int limit, CancellationToken cancellationToken) =>
        db.BotBuildJobs.AsNoTracking().Where(j => j.Status == BotBuildJobStatus.Queued)
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)
            .Take(limit).Select(j => new QueuedBotBuild(j.Id, j.BotId))
            .ToListAsync(cancellationToken);

    internal async Task<BotBuildJob?> TryClaimAsync(QueuedBotBuild candidate, CancellationToken cancellationToken)
    {
        var claimId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();
        var changed = await db.BotBuildJobs.Where(j => j.Id == candidate.Id && j.BotId == candidate.BotId
                && j.Status == BotBuildJobStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.Status, BotBuildJobStatus.Generating)
                .SetProperty(j => j.ClaimId, (Guid?)claimId)
                .SetProperty(j => j.StartedAt, (DateTime?)now)
                .SetProperty(j => j.UpdatedAt, now), CancellationToken.None);
        if (changed == 0) return null;

        // After the compare-and-set, finish reading the claim even during shutdown.
        // If the DB connection fails here, leave the executing row for reconciliation.
        return await db.BotBuildJobs.AsNoTracking()
            .SingleAsync(j => j.Id == candidate.Id && j.ClaimId == claimId, CancellationToken.None);
    }

    // Low-level queue smoke checks use this method to exercise atomic claims.
    // The production runner uses PeekQueuedAsync/TryClaimAsync under the bot gate.
    public async Task<BotBuildJob?> ClaimNextAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var candidates = await PeekQueuedAsync(1, cancellationToken);
            if (candidates.Count == 0) return null;
            var job = await TryClaimAsync(candidates[0], cancellationToken);
            if (job is not null) return job;
        }
    }

    public async Task<bool> TryAdvanceAsync(long id, Guid claimId, string expected, string next,
        CancellationToken cancellationToken = default)
    {
        if (!BotBuildJobStatus.CanAdvance(expected, next))
            throw new ArgumentException("Invalid build job transition.");
        var now = DateTime.UtcNow;
        DateTime? finishedAt = next == BotBuildJobStatus.Completed ? now : null;
        return await db.BotBuildJobs.Where(j => j.Id == id && j.ClaimId == claimId && j.Status == expected)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.Status, next)
                .SetProperty(j => j.UpdatedAt, now)
                .SetProperty(j => j.FinishedAt, finishedAt), cancellationToken) == 1;
    }

    // Pass a safe, concise error message, not raw commands, build logs or credentials.
    public async Task<bool> TryFailAsync(long id, Guid claimId, string expected, string safeError,
        CancellationToken cancellationToken = default)
    {
        if (!BotBuildJobStatus.IsExecuting(expected))
            throw new ArgumentException("Only executing jobs can fail.", nameof(expected));
        if (string.IsNullOrWhiteSpace(safeError) || safeError.Length > 2000)
            throw new ArgumentException("An error description of 1-2000 characters is required.", nameof(safeError));
        var now = DateTime.UtcNow;
        return await db.BotBuildJobs.Where(j => j.Id == id && j.ClaimId == claimId && j.Status == expected)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.Status, BotBuildJobStatus.Failed)
                .SetProperty(j => j.FailedStage, expected)
                .SetProperty(j => j.Error, safeError)
                .SetProperty(j => j.UpdatedAt, now)
                .SetProperty(j => j.FinishedAt, (DateTime?)now), cancellationToken) == 1;
    }

    // Cancellation while Docker work is in flight needs worker/rollback coordination.
    // Until then only a job that has not been claimed may be cancelled.
    public async Task<bool> TryCancelQueuedAsync(long id, CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        return await db.BotBuildJobs.Where(j => j.Id == id && j.Status == BotBuildJobStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(j => j.Status, BotBuildJobStatus.Cancelled)
                .SetProperty(j => j.UpdatedAt, now)
                .SetProperty(j => j.FinishedAt, (DateTime?)now), cancellationToken) == 1;
    }

    private static BotBuildJobDto ToDto(BotBuildJob j) => new(j.Id, j.BotId, j.SchemaId, j.Kind,
        j.Status, j.CreatedAt, j.UpdatedAt, j.StartedAt, j.FinishedAt, j.FailedStage, j.Error);
}

internal sealed record QueuedBotBuild(long Id, int BotId);
