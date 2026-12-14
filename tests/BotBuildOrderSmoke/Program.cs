using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using tbc.Data;
using tbc.Models.Entities;
using tbc.Models.Requests;
using tbc.Services;

const string validSchema = """
    {"nodes":[{"id":"1","type":"StartNode","data":{"command":"/start"}},
              {"id":"2","type":"TextNode","data":{"label":"Hello"}}],
     "edges":[{"source":"1","target":"2"}]}
    """;
var oldId = new string('a', 64);
var newId = new string('b', 64);
var root = Path.Combine(Path.GetTempPath(), "tbc-build-smoke-" + Guid.NewGuid().ToString("N"));
var templates = Directory.CreateDirectory(Path.Combine(root, "Templates")).FullName;
try
{
    // Real BotService and schema generator, isolated test DB and fake Docker.
    File.WriteAllText(Path.Combine(templates, "Program.tpl"), "// token={{ TelegramToken }}");
    File.WriteAllText(Path.Combine(templates, "BotProj.csproj.tpl"), "test project");
    File.WriteAllText(Path.Combine(templates, "Dockerfiletpl.tpl"), "test dockerfile");

    foreach (var failure in new[]
    {
        "generation", "build", "inspect", "create", "stop", "run", "rollback",
        "cleanup", "retire", "registration", "committed", "stopped", "missing", "first", "none"
    })
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(new RegistrationFailure(failure, newId)).Options;
        await using var db = new AppDbContext(options);
        var bot = new BotInstance
        {
            Name = "old name", Token = "old token", AdminId = "1",
            Status = failure is "stopped" or "first" ? "Stopped" : "Running",
            ContainerId = failure == "first" ? null : oldId, CreatedAt = DateTime.UtcNow
        };
        db.BotInstances.Add(bot);
        await db.SaveChangesAsync();
        db.BotSchemas.Add(new BotSchema
        {
            BotInstanceId = bot.Id, Content = failure == "generation" ? "{}" : validSchema,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var docker = new FakeBuilder(failure, oldId, newId, db);
        var service = new BotService(db, docker, new TestEnvironment(root));
        var failed = false;
        try
        {
            await service.RebuildAsync(bot.Id, new UpdateBotRequest
            {
                Name = "new name", TelegramToken = "new token", AdminId = "2"
            });
        }
        catch (BotDeploymentException) { failed = true; }

        db.ChangeTracker.Clear();
        var saved = await db.BotInstances.SingleAsync();
        var shouldFail = failure is not ("retire" or "committed" or "none");
        Check(failed == shouldFail, failure + ": result");
        var expectedCalls = failure switch
        {
            "generation" => "",
            "build" => "build",
            "inspect" => "build,inspect",
            "create" => "build,inspect,create",
            "stop" => "build,inspect,create,stop-old,remove-new,start-old",
            "run" or "rollback" or "registration" => "build,inspect,create,stop-old,start-new,remove-new,start-old",
            "cleanup" => "build,inspect,create,stop-old,start-new,remove-new",
            "stopped" or "missing" => "build,inspect,create,start-new,remove-new",
            "first" => "build,create,start-new,remove-new",
            _ => "build,inspect,create,stop-old,start-new,remove-old"
        };
        Check(string.Join(",", docker.Calls) == expectedCalls, failure + ": Docker order");
        Check(saved.Name == (failed ? "old name" : "new name"), failure + ": name");
        Check(saved.Token == (failed ? "old token" : "new token"), failure + ": token");
        Check(saved.AdminId == (failed ? "1" : "2"), failure + ": admin ID");
        if (failure != "generation")
            Check(docker.GeneratedCode?.Contains("new token") == true, failure + ": requested settings used for build");

        if (!failed)
        {
            Check(saved.ContainerId == newId && saved.Status == "Running", failure + ": replacement registered");
            Check(docker.NewRunning && !docker.OldRunning, failure + ": only replacement runs");
            Check(docker.OldRemoved == (failure != "retire"), failure + ": cleanup outcome");
        }
        else if (failure is "rollback" or "cleanup" or "missing" or "first")
        {
            Check(saved.ContainerId == (failure == "first" ? null : oldId) && saved.Status == "Error", failure + ": recovery error preserves registration");
            Check(!docker.OldRunning, failure + ": no unsafe restart");
        }
        else if (failure == "stopped")
        {
            Check(saved.ContainerId == oldId && saved.Status == "Stopped", "stopped bot stays stopped");
            Check(!docker.OldRunning && !docker.NewRunning, "stopped: neither version running");
        }
        else
        {
            Check(saved.ContainerId == oldId && saved.Status == "Running", failure + ": previous registration restored");
            Check(docker.OldRunning && !docker.NewRunning, failure + ": only previous version runs");
        }
        Check(!(docker.OldRunning && docker.NewRunning), failure + ": no simultaneous polling");
    }

    // Start must not report success merely because the previous version is Running.
    var startOptions = new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
    await using var startDb = new AppDbContext(startOptions);
    var runningBot = new BotInstance
    {
        Name = "existing", Token = "token", AdminId = "1", Status = "Running",
        ContainerId = oldId, CreatedAt = DateTime.UtcNow
    };
    startDb.BotInstances.Add(runningBot);
    await startDb.SaveChangesAsync();
    startDb.BotSchemas.Add(new BotSchema
    {
        BotInstanceId = runningBot.Id, Content = validSchema, CreatedAt = DateTime.UtcNow
    });
    await startDb.SaveChangesAsync();
    var startDocker = new FakeBuilder("build", oldId, newId, startDb);
    var startService = new BotService(startDb, startDocker, new TestEnvironment(root));
    Check(!await startService.StartAsync(runningBot.Id), "start reports failed build");
    Check(runningBot.ContainerId == oldId && runningBot.Status == "Running", "start preserves old container");
    Check(string.Join(",", startDocker.Calls) == "build", "start does not stop on failed build");
    Console.WriteLine("Bot build order and rollback smoke checks passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception("Smoke check failed: " + message);
}

sealed class RegistrationFailure(string failure, string newId) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (failure == "registration" && eventData.Context!.ChangeTracker.Entries<BotInstance>()
            .Any(e => e.Entity.ContainerId == newId))
            throw new InvalidOperationException("fake database registration failure");
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
        int result, CancellationToken cancellationToken = default)
    {
        if (failure == "committed" && eventData.Context!.ChangeTracker.Entries<BotInstance>()
            .Any(e => e.Entity.ContainerId == newId))
            throw new InvalidOperationException("fake lost response after database commit");
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }
}

sealed class FakeBuilder(string failure, string oldId, string newId, AppDbContext db) : IDockerBotBuilder
{
    public List<string> Calls { get; } = new();
    public string? GeneratedCode { get; private set; }
    public bool OldRunning { get; private set; } = failure is not ("stopped" or "missing" or "first");
    public bool NewRunning { get; private set; }
    public bool OldRemoved { get; private set; }
    private bool _newExists;

    public Task<BuiltBotImage> BuildImageAsync(int botId, int schemaId, string botCode, string botProj, string botDocker)
    {
        Calls.Add("build");
        GeneratedCode = botCode;
        if (failure == "build") throw new InvalidOperationException("fake build failure");
        return Task.FromResult(new BuiltBotImage(botId, schemaId, "test-image", "test-container"));
    }

    public Task<BotDeploymentContainer?> InspectRegisteredContainerAsync(int botId, string containerId)
    {
        Calls.Add("inspect");
        if (failure == "inspect") throw new InvalidOperationException("fake ownership failure");
        if (failure == "missing") return Task.FromResult<BotDeploymentContainer?>(null);
        if (containerId != oldId) throw new Exception("Unexpected old container ID");
        return Task.FromResult<BotDeploymentContainer?>(new(botId, oldId, null, OldRunning));
    }

    public Task<BotDeploymentContainer> CreateContainerAsync(BuiltBotImage image)
    {
        Calls.Add("create");
        if (failure == "create") throw new InvalidOperationException("fake create failure");
        _newExists = true;
        return Task.FromResult(new BotDeploymentContainer(image.BotId, newId, image.SchemaId, false));
    }

    public Task StopContainerAsync(BotDeploymentContainer container)
    {
        Calls.Add("stop-old");
        if (container.ContainerId != oldId || !_newExists || NewRunning)
            throw new Exception("Previous container stopped out of order");
        OldRunning = false;
        if (failure == "stop") throw new InvalidOperationException("fake stop response failure");
        return Task.CompletedTask;
    }

    public Task StartContainerAsync(BotDeploymentContainer container)
    {
        if (container.ContainerId == oldId)
        {
            Calls.Add("start-old");
            if (_newExists || NewRunning || OldRemoved) throw new Exception("Unsafe rollback order");
            if (failure == "rollback") throw new InvalidOperationException("fake rollback failure");
            OldRunning = true;
        }
        else if (container.ContainerId == newId)
        {
            Calls.Add("start-new");
            if (OldRunning || !_newExists || OldRemoved) throw new Exception("Unsafe replacement order");
            // Simulate an ambiguous response: Docker may have started it even though the call throws.
            NewRunning = true;
            if (failure is "run" or "rollback" or "cleanup" or "stopped" or "missing" or "first")
                throw new InvalidOperationException("fake launch response failure");
        }
        else throw new Exception("Unexpected start target");
        return Task.CompletedTask;
    }

    public async Task RemoveContainerAsync(BotDeploymentContainer container, bool force)
    {
        var persistedId = await db.BotInstances.AsNoTracking().Where(b => b.Id == container.BotId)
            .Select(b => b.ContainerId).SingleAsync();
        if (container.ContainerId == newId)
        {
            Calls.Add("remove-new");
            if (!force || persistedId == newId) throw new Exception("Unsafe replacement cleanup");
            if (failure == "cleanup") throw new InvalidOperationException("fake cleanup failure");
            NewRunning = false;
            _newExists = false;
        }
        else if (container.ContainerId == oldId)
        {
            Calls.Add("remove-old");
            if (force || persistedId != newId || OldRunning || !NewRunning)
                throw new Exception("Previous container removed before successful registration");
            if (failure == "retire") throw new InvalidOperationException("fake retirement failure");
            OldRemoved = true;
        }
        else throw new Exception("Unexpected remove target");
    }

    public Task StopAndRemoveBot(int botId, string containerId) =>
        throw new Exception("Rebuild must not call StopAndRemoveBot");
}

sealed class TestEnvironment(string root) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "BotBuildOrderSmoke";
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = root;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = root;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
