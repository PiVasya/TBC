using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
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

    foreach (var failure in new[] { "generation", "build", "stop", "run", "none" })
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        await using var db = new AppDbContext(options);
        var bot = new BotInstance
        {
            Name = "old name", Token = "old token", AdminId = "1", Status = "Running",
            ContainerId = oldId, CreatedAt = DateTime.UtcNow
        };
        db.BotInstances.Add(bot);
        await db.SaveChangesAsync();
        db.BotSchemas.Add(new BotSchema
        {
            BotInstanceId = bot.Id, Content = failure == "generation" ? "{}" : validSchema,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var docker = new FakeBuilder(failure, newId);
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
        Check(failed == (failure != "none"), failure + ": result");
        var expectedCalls = failure switch
        {
            "generation" => "",
            "build" => "build",
            "stop" => "build,stop",
            _ => "build,stop,run"
        };
        Check(string.Join(",", docker.Calls) == expectedCalls, failure + ": Docker order");
        Check(saved.Name == (failed ? "old name" : "new name"), failure + ": name");
        Check(saved.Token == (failed ? "old token" : "new token"), failure + ": token");
        Check(saved.AdminId == (failed ? "1" : "2"), failure + ": admin ID");
        if (failure != "generation")
            Check(docker.GeneratedCode?.Contains("new token") == true, failure + ": requested settings used for build");

        if (failure is "generation" or "build")
        {
            Check(saved.ContainerId == oldId && saved.Status == "Running", failure + ": old container preserved");
        }
        else if (failure == "stop")
        {
            Check(saved.ContainerId == oldId && saved.Status == "Error", "stop failure preserves registration");
        }
        else if (failure == "run")
        {
            // Explicitly document current limitation; rollback is the next patch.
            Check(saved.ContainerId is null && saved.Status == "Error", "run failure after old removal");
        }
        else
        {
            Check(saved.ContainerId == newId && saved.Status == "Running", "successful replacement registered");
        }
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
    var startDocker = new FakeBuilder("build", newId);
    var startService = new BotService(startDb, startDocker, new TestEnvironment(root));
    Check(!await startService.StartAsync(runningBot.Id), "start reports failed build");
    Check(runningBot.ContainerId == oldId && runningBot.Status == "Running", "start preserves old container");
    Check(string.Join(",", startDocker.Calls) == "build", "start does not stop on failed build");
    Console.WriteLine("Bot build order smoke checks passed.");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception("Smoke check failed: " + message);
}

sealed class FakeBuilder(string failure, string newId) : IDockerBotBuilder
{
    public List<string> Calls { get; } = new();
    public string? GeneratedCode { get; private set; }

    public Task<BuiltBotImage> BuildImageAsync(int botId, int schemaId, string botCode, string botProj, string botDocker)
    {
        Calls.Add("build");
        GeneratedCode = botCode;
        if (failure == "build") throw new InvalidOperationException("fake build failure");
        return Task.FromResult(new BuiltBotImage(botId, schemaId, "test-image", "test-container"));
    }

    public Task StopAndRemoveBot(int botId, string containerId)
    {
        Calls.Add("stop");
        if (failure == "stop") throw new InvalidOperationException("fake stop failure");
        return Task.CompletedTask;
    }

    public Task<string> RunBotAsync(BuiltBotImage image)
    {
        Calls.Add("run");
        if (failure == "run") throw new InvalidOperationException("fake run failure");
        return Task.FromResult(newId);
    }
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
