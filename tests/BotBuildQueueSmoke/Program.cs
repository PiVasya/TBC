using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using tbc.Data;
using tbc.Models.DTO;
using tbc.Models.Entities;
using tbc.Models.Requests;
using tbc.Services;
using static tbc.Models.Entities.BotBuildJobStatus;

// Real PostgreSQL is required: EF InMemory cannot check partial unique indexes,
// concurrent UPDATE or actual migrations. All data is in a new random schema.
var connectionString = Environment.GetEnvironmentVariable("TBC_TEST_POSTGRES");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Set TBC_TEST_POSTGRES to a test PostgreSQL connection string.");
var schemaName = "tbc_queue_smoke_" + Guid.NewGuid().ToString("N");
var isolated = new NpgsqlConnectionStringBuilder(connectionString)
{
    SearchPath = schemaName,
    Pooling = false,
    Multiplexing = false
};
var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseNpgsql(isolated.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", schemaName))
    .Options;
AppDbContext OpenDb() => new(options);

await using var admin = new NpgsqlConnection(connectionString);
await admin.OpenAsync();
await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schemaName}\"", admin))
    await create.ExecuteNonQueryAsync();
try
{
    int bot1, bot2, schema1, schema2, newerSchema;
    await using (var db = OpenDb())
    {
        // Apply the current migration chain to an empty isolated schema.
        await db.Database.MigrateAsync();
        (bot1, schema1) = await SeedAsync(db, "first", "test-token-1");
        (bot2, schema2) = await SeedAsync(db, "second", "test-token-2");
        await db.Database.MigrateAsync();
        Require(!db.Database.HasPendingModelChanges(), "Migration snapshot does not match model.");
        Require(await db.BotInstances.CountAsync() == 2, "Reapplying migrations lost existing bots.");
        Require(await db.BotBuildJobs.CountAsync() == 0, "New queue must be empty.");
    }

    async Task<BotBuildJobDto?> RaceEnqueueAsync()
    {
        await using var db = OpenDb();
        try
        {
            return await new BotBuildQueue(db).EnqueueAsync(bot1, schema1, BotBuildJobKind.Rebuild,
                new UpdateBotRequest { Name = "requested", TelegramToken = "test-requested-token", AdminId = "456" });
        }
        catch (BotOperationBusyException) { return null; }
    }
    var outcomes = await Task.WhenAll(RaceEnqueueAsync(), RaceEnqueueAsync());
    Require(outcomes.Count(j => j is not null) == 1, "Two active jobs for one bot were accepted.");
    var first = outcomes.Single(j => j is not null)!;
    BotBuildJobDto second;
    await using (var db = OpenDb())
    {
        var queue = new BotBuildQueue(db);
        var rejected = false;
        try { await queue.EnqueueAsync(bot2, schema1, BotBuildJobKind.Start); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "Schema belonging to another bot was accepted.");
        second = await queue.EnqueueAsync(bot2, schema2, BotBuildJobKind.Start);
        var bot = await db.BotInstances.FindAsync(bot1) ?? throw new Exception("Bot missing.");
        bot.Name = "changed after enqueue";
        bot.Token = "changed after enqueue";
        var version = new BotSchema { BotInstanceId = bot1, Content = "{\"version\":2}", CreatedAt = DateTime.UtcNow };
        db.BotSchemas.Add(version);
        await db.SaveChangesAsync();
        newerSchema = version.Id;
        Require(await queue.GetAsync(first.Id) is { Status: Queued, StartedAt: null }, "Queued state not persisted.");
        // A later schema and a config update must not change accepted inputs.
        var payload = await db.BotBuildJobs.AsNoTracking().SingleAsync(j => j.Id == first.Id);
        Require(payload.Name == "requested" && payload.TelegramToken == "test-requested-token" && payload.AdminId == "456",
            "Build settings were not snapshotted.");
        using var json = JsonDocument.Parse(payload.SchemaJson);
        Require(payload.SchemaId == schema1 && json.RootElement.GetProperty("version").GetInt32() == 1,
            "Schema version was not snapshotted.");
        Require(!JsonSerializer.Serialize(first).Contains("test-requested-token"), "Job status DTO includes token.");
    }
    // New scopes simulate independent worker replicas, including a restart before claim.
    async Task<BotBuildJob?> ClaimAsync()
    {
        await using var db = OpenDb();
        return await new BotBuildQueue(db).ClaimNextAsync();
    }
    var claimed = await Task.WhenAll(ClaimAsync(), ClaimAsync(), ClaimAsync());
    Require(claimed.Count(j => j is not null) == 2, "Claimed an incorrect number of jobs.");
    Require(claimed.Where(j => j is not null).Select(j => j!.Id).Distinct().Count() == 2, "Job claimed twice.");
    var job1 = claimed.Single(j => j?.Id == first.Id)!;
    var job2 = claimed.Single(j => j?.Id == second.Id)!;
    Require(job1.Status == Generating && job1.ClaimId.HasValue && job1.StartedAt.HasValue, "Claim metadata missing.");
    await using (var db = OpenDb())
    {
        var queue = new BotBuildQueue(db);
        var claim = job1.ClaimId!.Value;
        Require(!await queue.TryAdvanceAsync(first.Id, Guid.NewGuid(), Generating, Building), "Wrong claim accepted.");
        Require(!await queue.TryCancelQueuedAsync(first.Id), "Claimed job cancelled without rollback.");
        var busy = false;
        try { await queue.EnqueueAsync(bot1, newerSchema, BotBuildJobKind.Rebuild); }
        catch (BotOperationBusyException) { busy = true; }
        Require(busy, "Executing job did not block a second queued job.");
        var badTransition = false;
        try { await queue.TryAdvanceAsync(first.Id, claim, Generating, Completed); }
        catch (ArgumentException) { badTransition = true; }
        Require(badTransition, "Illegal state transition accepted.");
        Require(await queue.TryAdvanceAsync(first.Id, claim, Generating, Building), "Cannot begin build.");
        Require(!await queue.TryAdvanceAsync(first.Id, claim, Generating, Building), "Stale transition accepted.");
        Require(await queue.TryAdvanceAsync(first.Id, claim, Building, Deploying), "Cannot deploy.");
        Require(await queue.TryAdvanceAsync(first.Id, claim, Deploying, Completed), "Cannot complete.");
        Require(await queue.GetAsync(first.Id) is { Status: Completed, FinishedAt: not null }, "Completion not persisted.");
        Require(await queue.TryFailAsync(second.Id, job2.ClaimId!.Value, Generating, "Test generation error"), "Cannot fail job.");
        Require(await queue.GetAsync(second.Id) is { Status: Failed, FailedStage: Generating, Error: "Test generation error", FinishedAt: not null },
            "Failure metadata not persisted.");
        var retry = await queue.EnqueueAsync(bot1, newerSchema, BotBuildJobKind.Rebuild);
        Require(retry.SchemaId == newerSchema, "New version not accepted after completion.");
        Require(await queue.TryCancelQueuedAsync(retry.Id), "Cannot cancel unclaimed job.");
        Require(await queue.GetAsync(retry.Id) is { Status: Cancelled, StartedAt: null, FinishedAt: not null }, "Cancellation not persisted.");
        Require(!await queue.TryCancelQueuedAsync(retry.Id), "Cancelled job cancelled twice.");
        Require(await queue.ClaimNextAsync() is null, "Terminal job claimed again.");
    }
    // Enqueue must participate in the surrounding transaction. On rollback there
    // must not be a durable job without the corresponding accepted request.
    await using (var db = OpenDb())
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await new BotBuildQueue(db).EnqueueAsync(bot2, schema2, BotBuildJobKind.Start);
        await tx.RollbackAsync();
    }
    await using (var db = OpenDb())
    {
        Require(await new BotBuildQueue(db).ClaimNextAsync() is null, "Rolled-back job was published.");
        Require(await db.BotBuildJobs.CountAsync() == 3, "Unexpected job history.");
        // Explicit deletion policy: job history belongs to the bot and cascades.
        var bot = await db.BotInstances.FindAsync(bot1) ?? throw new Exception("Bot missing.");
        db.Remove(bot);
        await db.SaveChangesAsync();
        Require(!await db.BotBuildJobs.AnyAsync(j => j.BotId == bot1), "Deleted bot left queue rows.");
        Require(await db.BotInstances.CountAsync() == 1, "Deleting one bot removed another bot.");
    }
    // Verify a real PostgreSQL wakeup is delivered only after transaction commit.
    await using (var listener = new NpgsqlConnection(isolated.ConnectionString))
    {
        await listener.OpenAsync();
        var notifications = 0;
        listener.Notification += (_, notification) => { if (notification.Channel == BuildWakeSignal.Channel) notifications++; };
        await using (var listen = new NpgsqlCommand("LISTEN tbc_build_queue", listener)) await listen.ExecuteNonQueryAsync();
        await using (var db = OpenDb())
        {
            var (bot, schema) = await SeedAsync(db, "notification", "test-notification-token");
            await using var transaction = await db.Database.BeginTransactionAsync();
            await new BotBuildQueue(db).EnqueueAsync(bot, schema, BotBuildJobKind.Start);
            Require(!await listener.WaitAsync(TimeSpan.FromMilliseconds(150)), "Notification escaped before transaction commit.");
            await transaction.CommitAsync();
            Require(await listener.WaitAsync(TimeSpan.FromSeconds(5)) && notifications == 1, "No PostgreSQL wakeup after commit.");
            await using var cancelDb = OpenDb();
            var jobId = await cancelDb.BotBuildJobs.Where(j => j.BotId == bot).Select(j => j.Id).SingleAsync();
            Require(await new BotBuildQueue(cancelDb).TryCancelQueuedAsync(jobId), "Cannot cancel wakeup fixture.");
        }
        var wake = new BuildWakeSignal();
        var before = wake.Next;
        wake.Pulse();
        Require(before.IsCompleted && !wake.Next.IsCompleted, "Queue wakeup must not be lost during a scan.");
    }
    Console.WriteLine("PostgreSQL transactional notification and queue wakeup smoke checks passed.");
    await WorkerSmoke.RunAsync(OpenDb);
    await SubmissionSmoke.RunAsync(OpenDb);

    // The squashed initial migration creates all tables. A downgrade to zero
    // intentionally drops them, so run this only in the isolated test schema.
    await using (var db = OpenDb())
    {
        await db.GetService<IMigrator>().MigrateAsync(Migration.InitialDatabase);
        Require(!(await db.Database.GetAppliedMigrationsAsync()).Any(), "Downgrade did not remove migration history entries.");
        await db.Database.MigrateAsync();
        Require(!db.Database.HasPendingModelChanges(), "Recreated migration snapshot does not match model.");
        Require(await db.BotInstances.CountAsync() == 0, "Recreated bot table is not empty.");
        Require(await db.BotBuildJobs.CountAsync() == 0, "Recreated queue is not empty.");
    }
    Console.WriteLine("BotBuildQueue smoke checks passed.");
}
finally
{
    // Only the random schema created by this process is removed; no other schema or database.
    await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schemaName}\" CASCADE", admin);
    await drop.ExecuteNonQueryAsync();
}

static async Task<(int BotId, int SchemaId)> SeedAsync(AppDbContext db, string name, string token)
{
    var bot = new BotInstance { Name = name, Token = token, AdminId = "123", Status = "Stopped", CreatedAt = DateTime.UtcNow };
    db.BotInstances.Add(bot);
    await db.SaveChangesAsync();
    var schema = new BotSchema { BotInstanceId = bot.Id, Content = "{\"version\":1}", CreatedAt = DateTime.UtcNow };
    db.BotSchemas.Add(schema);
    await db.SaveChangesAsync();
    return (bot.Id, schema.Id);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
