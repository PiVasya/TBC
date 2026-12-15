using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using tbc.Data;
using tbc.Models.Entities;
using tbc.Models.Requests;
using tbc.Services;
using static tbc.Models.Entities.BotBuildJobStatus;

// Real queue storage and real BotService; Docker is replaced by a deterministic
// fake. Uses the random PostgreSQL schema already owned by BotBuildQueueSmoke.
internal static class WorkerSmoke
{
    private const string Schema = """
        {"nodes":[{"id":"1","type":"StartNode","data":{"command":"/start"}},
                  {"id":"2","type":"TextNode","data":{"label":"snapshot-label"}}],
         "edges":[{"source":"1","target":"2"}]}
        """;
    private static readonly string OldId = new('a', 64);
    private static readonly string NewId = new('b', 64);
    private static readonly string OldImage = "sha256:" + new string('c', 64);
    private static readonly string NewImage = "sha256:" + new string('d', 64);

    public static async Task RunAsync(Func<AppDbContext> openDb)
    {
        var root = Path.Combine(Path.GetTempPath(), "tbc-worker-smoke-" + Guid.NewGuid().ToString("N"));
        var templates = Directory.CreateDirectory(Path.Combine(root, "Templates")).FullName;
        try
        {
            File.WriteAllText(Path.Combine(templates, "Program.tpl"),
                "// {{ TelegramToken }} / {{ AdminChatId }} / {{ for node in Nodes }}{{ node.ConstructorArgs }}{{ end }}");
            File.WriteAllText(Path.Combine(templates, "BotProj.csproj.tpl"), "test project");
            File.WriteAllText(Path.Combine(templates, "Dockerfiletpl.tpl"), "test dockerfile");
            var gate = new MemoryGate();

            async Task<(int BotId, int SchemaId, long JobId)> SeedAsync(string failure, string kind)
            {
                await using var db = openDb();
                var hasOld = kind == BotBuildJobKind.Rebuild;
                var bot = new BotInstance
                {
                    Name = "old name", Token = "old token", AdminId = "1", CreatedAt = DateTime.UtcNow,
                    Status = hasOld ? "Running" : "Stopped", ContainerId = hasOld ? OldId : null,
                    CurrentImageId = hasOld ? OldImage : null
                };
                db.BotInstances.Add(bot);
                await db.SaveChangesAsync();
                var schema = new BotSchema
                {
                    BotInstanceId = bot.Id, Content = failure == "generation" ? "{}" : Schema,
                    CreatedAt = DateTime.UtcNow
                };
                db.BotSchemas.Add(schema);
                await db.SaveChangesAsync();
                await using var lease = await gate.AcquireAsync(bot.Id);
                var job = await new BotBuildQueue(db).EnqueueAsync(bot.Id, schema.Id, kind,
                    new UpdateBotRequest { Name = "snapshot name", TelegramToken = "snapshot-token", AdminId = "456" });
                // Simulate a later saved version and changed configuration; neither
                // may affect the accepted inputs. Schema saving stays independent.
                db.BotSchemas.Add(new BotSchema
                {
                    BotInstanceId = bot.Id, Content = Schema.Replace("snapshot-label", "newer-label"),
                    CreatedAt = DateTime.UtcNow.AddSeconds(1)
                });
                bot.Token = "later-token";
                await db.SaveChangesAsync();
                return (bot.Id, schema.Id, job.Id);
            }

            foreach (var (failure, kind) in new[]
            {
                ("none", BotBuildJobKind.Rebuild), ("generation", BotBuildJobKind.Rebuild),
                ("build", BotBuildJobKind.Rebuild), ("launch", BotBuildJobKind.Rebuild),
                ("uncertain", BotBuildJobKind.Rebuild), ("none", BotBuildJobKind.Create),
                ("none", BotBuildJobKind.Start)
            })
            {
                var (botId, schemaId, jobId) = await SeedAsync(failure, kind);
                var hasOld = kind == BotBuildJobKind.Rebuild;
                await using var db = openDb();
                var fake = new WorkerDocker(db, gate, botId, jobId, failure, hasOld);
                var service = new BotService(db, fake, new TestEnvironment(root), gate);
                var queue = new BotBuildQueue(db);
                var runner = new BotBuildJobRunner(queue, () => service, gate, NullLogger<BotBuildJobRunner>.Instance);

                // Synchronous deployment smoke entry points must reject even a queued job.
                await ExpectBusyAsync(() => service.StartAsync(botId));
                await ExpectBusyAsync(() => service.StopAsync(botId));
                await ExpectBusyAsync(() => service.DeleteAsync(botId));
                await ExpectBusyAsync(() => service.RebuildAsync(botId, new UpdateBotRequest()));
                await ExpectBusyAsync(() => service.UpdateAsync(botId, new UpdateBotRequest()));
                Check(fake.Calls.Count == 0, "Synchronous path touched Docker for queued bot.");
                await using (await gate.AcquireAsync(botId))
                {
                    Check(!await runner.RunNextAsync(), "Busy bot was claimed.");
                    Check(await queue.GetAsync(jobId) is { Status: Queued, StartedAt: null }, "Busy job was changed.");
                }
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    try { await runner.RunNextAsync(cancelled.Token); }
                    catch (OperationCanceledException) { }
                    Check(await queue.GetAsync(jobId) is { Status: Queued }, "Shutdown claimed a queued job.");
                }

                Check(await runner.RunNextAsync(), "Worker did not process the queued job.");
                Check(!gate.IsHeld(botId), "Worker did not release its operation gate.");
                var job = await queue.GetAsync(jobId) ?? throw new Exception("Job missing.");
                var bot = await db.BotInstances.AsNoTracking().SingleAsync(b => b.Id == botId);
                var expected = failure switch
                {
                    "none" => Completed,
                    "uncertain" => Deploying,
                    _ => Failed
                };
                Check(job.Status == expected && job.StartedAt.HasValue, failure + ": worker status");
                Check(job.FinishedAt.HasValue == (expected is Completed or Failed), failure + ": terminal time");
                if (expected == Failed)
                {
                    var stage = failure switch { "generation" => Generating, "build" => Building, _ => Deploying };
                    Check(job.FailedStage == stage && !string.IsNullOrEmpty(job.Error), failure + ": failed stage");
                }
                if (failure != "generation")
                {
                    Check(fake.BuiltSchemaId == schemaId, "Worker used the latest schema ID instead of the snapshot.");
                    var code = fake.Code;
                    Check(code is not null && code.Contains("snapshot-label") && code.Contains("snapshot-token")
                        && code.Contains("456") && !code.Contains("newer-label") && !code.Contains("later-token"),
                        "Generated code does not match the accepted snapshot.");
                    Check(fake.BuildStage == Building, "Docker build started before the stage was persisted.");
                }
                if (failure is "none" or "launch" or "uncertain")
                    Check(fake.CreateStage == Deploying, "Docker create started before the stage was persisted.");
                if (failure == "none")
                {
                    Check(bot.ContainerId == NewId && bot.Name == "snapshot name" && bot.Token == "snapshot-token"
                        && bot.AdminId == "456" && bot.CurrentImageId == NewImage && bot.Status == "Running", "Wrong deployed registration.");
                    Check(fake.NewRunning && !fake.OldRunning, "Wrong running container after success.");
                }
                else
                {
                    Check(bot.ContainerId == OldId && bot.Token == "later-token", "Failed job changed previous registration/settings.");
                    if (failure == "uncertain")
                    {
                        Check(fake.NewRunning && !fake.OldRunning, "Uncertain rollback started a second container.");
                        await ExpectBusyAsync(() => service.StartAsync(botId));
                    }
                    else
                        Check(fake.OldRunning && !fake.NewRunning, "Old bot not preserved/restored.");
                }
                Check(!(fake.OldRunning && fake.NewRunning), "Two versions are running.");
                Check(!await runner.RunNextAsync(), "Terminal or interrupted job was claimed again.");
            }
            Console.WriteLine("BotBuildWorker smoke checks passed.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task ExpectBusyAsync(Func<Task> action)
    {
        try { await action(); }
        catch (BotOperationBusyException) { return; }
        throw new Exception("Expected bot operation conflict.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Worker smoke check failed: " + message);
    }

    // Test scope isolates gate IDs from any real deployment in the same DB.
    internal sealed class MemoryGate : IBotOperationGate
    {
        private readonly ConcurrentDictionary<int, byte> held = new();
        public bool IsHeld(int botId) => held.ContainsKey(botId);
        public Task<IAsyncDisposable> AcquireAsync(int botId)
        {
            if (!held.TryAdd(botId, 0)) throw new BotOperationBusyException(botId);
            return Task.FromResult<IAsyncDisposable>(new Lease(held, botId));
        }
        private sealed class Lease(ConcurrentDictionary<int, byte> held, int botId) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() { held.TryRemove(botId, out _); return ValueTask.CompletedTask; }
        }
    }

    private sealed class WorkerDocker(AppDbContext db, MemoryGate gate, int botId, long jobId,
        string failure, bool hasOld) : IDockerBotBuilder
    {
        public List<string> Calls { get; } = new();
        private readonly bool _hasOld = hasOld;
        public bool OldRunning { get; private set; } = hasOld;
        public bool NewRunning { get; private set; }
        public int? BuiltSchemaId { get; private set; }
        public string? Code { get; private set; }
        public string? BuildStage { get; private set; }
        public string? CreateStage { get; private set; }
        private async Task<string> StageAsync(string call)
        {
            Check(gate.IsHeld(botId), "Docker outside operation gate.");
            Calls.Add(call);
            return await db.BotBuildJobs.AsNoTracking().Where(j => j.Id == jobId).Select(j => j.Status).SingleAsync();
        }
        public async Task<BuiltBotImage> BuildImageAsync(int id, int schemaId, string code, string proj, string docker)
        {
            BuildStage = await StageAsync("build");
            BuiltSchemaId = schemaId;
            Code = code;
            if (failure == "build") throw new InvalidOperationException("fake build failure");
            return new(id, schemaId, "fake-image", "fake-container", NewImage);
        }
        public Task<BotDeploymentContainer?> InspectRegisteredContainerAsync(int id, string containerId) =>
            Task.FromResult<BotDeploymentContainer?>(new(id, OldId, 1, OldRunning, OldImage));
        public async Task<BotDeploymentContainer> CreateContainerAsync(BuiltBotImage image)
        {
            CreateStage = await StageAsync("create");
            Check(!NewRunning && (!_hasOld || OldRunning), "Old bot stopped before create.");
            return new(image.BotId, NewId, image.SchemaId, false, NewImage);
        }
        public async Task StopContainerAsync(BotDeploymentContainer container)
        {
            await StageAsync("stop");
            Check(container.ContainerId == OldId && !NewRunning, "Invalid stop order.");
            OldRunning = false;
        }
        public async Task StartContainerAsync(BotDeploymentContainer container)
        {
            await StageAsync("start");
            if (container.ContainerId == OldId)
            {
                Check(!NewRunning, "Rollback started old bot while new bot was running.");
                OldRunning = true;
                return;
            }
            Check(!OldRunning, "New bot started while old bot was running.");
            NewRunning = true;
            if (failure is "launch" or "uncertain") throw new InvalidOperationException("fake lost start response");
        }
        public async Task RemoveContainerAsync(BotDeploymentContainer container, bool force)
        {
            await StageAsync("remove");
            if (container.ContainerId == NewId)
            {
                if (failure == "uncertain") throw new InvalidOperationException("fake failed candidate cleanup");
                NewRunning = false;
            }
            else Check(!OldRunning && NewRunning && !force, "Invalid retirement order.");
        }
        public Task StopAndRemoveBot(int id, string containerId) => throw new Exception("Unexpected legacy removal.");
        public async Task CleanupBotResourcesAsync(int id, BuiltBotImage? failedImage = null, bool deleted = false)
        {
            await StageAsync("cleanup");
        }
    }

    internal sealed class TestEnvironment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "BotBuildQueueSmoke";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
