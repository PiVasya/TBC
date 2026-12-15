using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using tbc.Controllers;
using tbc.Data;
using tbc.Models.DTO;
using tbc.Models.Entities;
using tbc.Models.Requests;
using tbc.Services;
using static tbc.Models.Entities.BotBuildJobStatus;

// Exercises the actual submission service, controller return values and read
// projection on PostgreSQL. No Docker builder is needed to accept a request.
internal static class SubmissionSmoke
{
    public static async Task RunAsync(Func<AppDbContext> openDb)
    {
        var gate = new WorkerSmoke.MemoryGate();
        var env = new WorkerSmoke.TestEnvironment(Path.GetTempPath());
        BotsController Controller(AppDbContext db) => new(
            new BotService(db, null!, env, gate), new BotBuildSubmission(db, new BotBuildQueue(db), gate),
            new BotBuildQueue(db));
        using var firstDoc = JsonDocument.Parse("""
            {"nodes":[{"id":"1","type":"StartNode","data":{"command":"/start"}},
                      {"id":"2","type":"TextNode","data":{"label":"first"}}],
             "edges":[{"source":"1","target":"2"}]}
            """);
        using var secondDoc = JsonDocument.Parse(firstDoc.RootElement.GetRawText().Replace("first", "second"));
        CreateBotRequest CreateRequest(string name) => new()
        {
            Name = name, TelegramToken = "submission-token", AdminId = "123", Schema = firstDoc.RootElement
        };
        RebuildBotRequest RebuildRequest(JsonElement? schema = null, int? schemaId = null, string name = "new-settings") => new()
        {
            Name = name, TelegramToken = "new-token", AdminId = "456", Schema = schema, SchemaId = schemaId
        };

        BotBuildJobDto created;
        await using (var db = openDb())
        {
            created = Accepted(await Controller(db).Create(CreateRequest("submission-smoke")), BotBuildJobKind.Create);
            Check(!gate.IsHeld(created.BotId), "Acceptance did not release its gate.");
        }
        // A separate request can see all three records immediately after 202.
        await using (var db = openDb())
        {
            var bot = await db.BotInstances.AsNoTracking().SingleAsync(b => b.Id == created.BotId);
            Check(bot.ContainerId is null && bot.Status == "Creating", "Create touched deployment state.");
            Check(await db.BotSchemas.CountAsync(s => s.BotInstanceId == bot.Id) == 1, "First schema missing.");
            Check(await db.BotBuildJobs.CountAsync(j => j.BotId == bot.Id) == 1, "First job missing.");
            var controller = Controller(db);
            Check(await controller.GetBuildJob(bot.Id, created.Id) is OkObjectResult { Value: BotBuildJobDto { Status: Queued } }, "Status route does not return the job.");
            Check(await controller.GetBuildJob(0, created.Id) is NotFoundResult, "Status route accepted another bot ID.");
            var view = (await controller.Get(bot.Id) as OkObjectResult)?.Value as BotDto;
            Check(view?.LatestBuild?.Id == created.Id, "Bot detail did not include the latest job.");
            var list = (await controller.List() as OkObjectResult)?.Value as IEnumerable<BotDto>;
            Check(list?.Single(b => b.Id == bot.Id).LatestBuild?.Status == Queued, "Bot list lost queued state.");
            await ExpectAsync<BotOperationBusyException>(() => controller.Start(bot.Id));
            await ExpectAsync<BotOperationBusyException>(() => controller.Rebuild(bot.Id, RebuildRequest(secondDoc.RootElement)));
            await ExpectAsync<BotOperationBusyException>(() => controller.Update(bot.Id, RebuildRequest()));
            await ExpectAsync<BotOperationBusyException>(() => controller.Delete(bot.Id));
            await ExpectAsync<BotOperationBusyException>(() => controller.Stop(bot.Id));
            await ExpectAsync<BotOperationBusyException>(() => new SchemasController(db, gate).PostSchema(bot.Id, secondDoc));
            Check(await db.BotSchemas.CountAsync(s => s.BotInstanceId == bot.Id) == 1, "Conflict leaked an extra schema.");
            Check(await new BotBuildQueue(db).TryCancelQueuedAsync(created.Id), "Could not cancel fixture job.");
        }
        // A second version can be saved without deploying it, and start selects latest.
        int latestSchema;
        await using (var db = openDb())
        {
            var controller = Controller(db);
            Check(await controller.Start(0) is NotFoundObjectResult, "Missing bot start was accepted.");
            Check(await controller.Rebuild(0, RebuildRequest()) is NotFoundObjectResult, "Missing bot rebuild was accepted.");
            await ExpectAsync<InvalidBuildRequestException>(() => controller.Rebuild(created.BotId, RebuildRequest(schemaId: int.MaxValue)));
            await ExpectAsync<InvalidBuildRequestException>(() => controller.Rebuild(created.BotId, RebuildRequest(secondDoc.RootElement, created.SchemaId)));
            var schemaResult = await new SchemasController(db, gate).PostSchema(created.BotId, secondDoc);
            Check(schemaResult is CreatedAtActionResult, "Independent schema save failed.");
            latestSchema = await db.BotSchemas.Where(s => s.BotInstanceId == created.BotId)
                .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Select(s => s.Id).FirstAsync();
        }
        async Task<BotBuildJobDto?> RaceStartAsync()
        {
            await using var db = openDb();
            try { return Accepted(await Controller(db).Start(created.BotId), BotBuildJobKind.Start); }
            catch (BotOperationBusyException) { return null; }
        }
        var starts = await Task.WhenAll(RaceStartAsync(), RaceStartAsync());
        Check(starts.Count(job => job is not null) == 1, "Duplicate start requests were accepted.");
        var start = starts.Single(job => job is not null)!;
        Check(start.SchemaId == latestSchema, "Start selected an outdated version.");
        await using (var db = openDb())
        {
            Check(await new BotBuildQueue(db).TryCancelQueuedAsync(start.Id), "Start fixture could not be cancelled.");
            var controller = Controller(db);
            var explicitVersion = Accepted(await controller.Rebuild(created.BotId, RebuildRequest(schemaId: created.SchemaId)), BotBuildJobKind.Rebuild);
            Check(explicitVersion.SchemaId == created.SchemaId, "Explicit schema was ignored.");
            Check(await new BotBuildQueue(db).TryCancelQueuedAsync(explicitVersion.Id), "Explicit-version fixture could not be cancelled.");
        }
        BotBuildJobDto rebuild;
        await using (var db = openDb())
        {
            // Pretend the old version is registered/running; submission must not change it.
            var bot = await db.BotInstances.SingleAsync(b => b.Id == created.BotId);
            bot.ContainerId = new string('f', 64);
            bot.Status = "Running";
            await db.SaveChangesAsync();
            rebuild = Accepted(await Controller(db).Rebuild(bot.Id, RebuildRequest(secondDoc.RootElement)), BotBuildJobKind.Rebuild);
            Check(rebuild.SchemaId != created.SchemaId && rebuild.SchemaId != latestSchema, "Inline schema was not versioned.");
        }
        await using (var db = openDb())
        {
            var view = (await Controller(db).Get(created.BotId) as OkObjectResult)?.Value as BotDto;
            Check(view is { Status: "Running", TelegramToken: "submission-token" } && view.LatestBuild?.Id == rebuild.Id,
                "Rebuild acceptance changed the old registration or hid the new job.");
            var snapshot = await db.BotBuildJobs.AsNoTracking().SingleAsync(j => j.Id == rebuild.Id);
            Check(snapshot.Name == "new-settings" && snapshot.TelegramToken == "new-token" && snapshot.AdminId == "456",
                "Rebuild did not snapshot requested settings.");
            Check(await db.BotSchemas.AnyAsync(s => s.Id == snapshot.SchemaId && s.BotInstanceId == created.BotId), "Snapshot references missing schema.");
            using var json = JsonDocument.Parse(snapshot.SchemaJson);
            Check(json.RootElement.GetProperty("nodes")[1].GetProperty("data").GetProperty("label").GetString() == "second", "Wrong inline schema snapshot.");
            Check(await new BotBuildQueue(db).TryCancelQueuedAsync(rebuild.Id), "Rebuild fixture could not be cancelled.");
        }
        // Force PostgreSQL to reject the final job INSERT, after the bot/schema
        // were inserted. Both acceptance transactions must roll back in full.
        int botCount, schemaCount, jobCount;
        await using (var db = openDb())
        {
            botCount = await db.BotInstances.CountAsync();
            schemaCount = await db.BotSchemas.CountAsync();
            jobCount = await db.BotBuildJobs.CountAsync();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "BotBuildJobs" ADD CONSTRAINT "CK_SubmissionSmokeReject"
                CHECK ("Name" <> 'submission-rejected')
                """);
        }
        try
        {
            await using (var db = openDb())
                await ExpectAsync<DbUpdateException>(() => Controller(db).Create(CreateRequest("submission-rejected")));
            await using (var db = openDb())
                await ExpectAsync<DbUpdateException>(() => Controller(db).Rebuild(created.BotId, RebuildRequest(secondDoc.RootElement, name: "submission-rejected")));
            await using var verify = openDb();
            Check(await verify.BotInstances.CountAsync() == botCount && await verify.BotSchemas.CountAsync() == schemaCount &&
                await verify.BotBuildJobs.CountAsync() == jobCount, "Rejected job leaked a bot, schema or job.");
        }
        finally
        {
            await using var db = openDb();
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE "BotBuildJobs" DROP CONSTRAINT "CK_SubmissionSmokeReject"
                """);
        }
        Console.WriteLine("BotBuildSubmission smoke checks passed.");
    }

    private static BotBuildJobDto Accepted(IActionResult result, string kind)
    {
        if (result is not AcceptedAtActionResult { StatusCode: 202, Value: BotBuildJobDto job } accepted)
            throw new Exception("Expected HTTP 202 and a job DTO.");
        Check(accepted.ActionName == nameof(BotsController.GetBuildJob) &&
            Equals(accepted.RouteValues?["id"], job.BotId) && Equals(accepted.RouteValues?["jobId"], job.Id),
            "HTTP 202 must link to the job status route.");
        Check(job.Kind == kind && job.Status == Queued && job.StartedAt is null, "Submission returned a wrong job state.");
        Check(!JsonSerializer.Serialize(job).Contains("submission-token") && !JsonSerializer.Serialize(job).Contains("new-token"), "Job DTO leaked build input.");
        return job;
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Submission smoke check failed: " + message);
    }
}
