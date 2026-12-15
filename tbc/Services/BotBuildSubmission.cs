using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using tbc.Data;
using tbc.Models.DTO;
using tbc.Models.Entities;
using tbc.Models.Requests;

namespace tbc.Services;

public sealed class InvalidBuildRequestException(string message) : Exception(message) { }

// HTTP acceptance only: no code generation, Docker or waiting for the worker.
// Every accepted job is committed before the per-bot gate is released.
public sealed class BotBuildSubmission(AppDbContext db, BotBuildQueue queue, IBotOperationGate gate)
{
    public async Task<BotBuildJobDto> CreateAsync(CreateBotRequest req)
    {
        ValidateSettings(req.Name, req.TelegramToken, req.AdminId);
        ValidateSchema(req.Schema);
        await using var tx = await db.Database.BeginTransactionAsync();
        var bot = new BotInstance
        {
            Name = req.Name, Token = req.TelegramToken, AdminId = req.AdminId,
            Status = "Creating", CreatedAt = DateTime.UtcNow
        };
        db.BotInstances.Add(bot);
        await db.SaveChangesAsync();
        await using var lease = await gate.AcquireAsync(bot.Id);
        var schemaId = await SaveSchemaAsync(bot.Id, req.Schema);
        var job = await queue.EnqueueAsync(bot.Id, schemaId, BotBuildJobKind.Create);
        await tx.CommitAsync();
        return job;
    }

    public async Task<BotBuildJobDto?> StartAsync(int botId)
    {
        await using var lease = await gate.AcquireAsync(botId);
        await BotBuildQueue.ThrowIfActiveAsync(db, botId);
        var bot = await db.BotInstances.AsNoTracking().SingleOrDefaultAsync(b => b.Id == botId);
        if (bot is null) return null;
        ValidateSettings(bot.Name, bot.Token, bot.AdminId);
        var schemaId = await ResolveSchemaAsync(botId, null);
        // The bot's registered container and state stay unchanged until deployment.
        return await queue.EnqueueAsync(botId, schemaId, BotBuildJobKind.Start);
    }

    public async Task<BotBuildJobDto?> RebuildAsync(int botId, RebuildBotRequest req)
    {
        ValidateSettings(req.Name, req.TelegramToken, req.AdminId);
        if (req.Schema.HasValue && req.SchemaId.HasValue)
            throw new InvalidBuildRequestException("Specify either Schema or SchemaId, not both.");
        if (req.Schema is JsonElement draft) ValidateSchema(draft);
        if (req.SchemaId is <= 0)
            throw new InvalidBuildRequestException("SchemaId must be positive.");

        await using var lease = await gate.AcquireAsync(botId);
        await BotBuildQueue.ThrowIfActiveAsync(db, botId);
        if (!await db.BotInstances.AnyAsync(b => b.Id == botId)) return null;

        await using var tx = await db.Database.BeginTransactionAsync();
        var schemaId = req.Schema is JsonElement schema
            ? await SaveSchemaAsync(botId, schema)
            : await ResolveSchemaAsync(botId, req.SchemaId);
        var job = await queue.EnqueueAsync(botId, schemaId, BotBuildJobKind.Rebuild, req);
        await tx.CommitAsync();
        return job;
    }

    private async Task<int> ResolveSchemaAsync(int botId, int? requestedId)
    {
        var schemas = db.BotSchemas.AsNoTracking().Where(s => s.BotInstanceId == botId);
        if (requestedId is int schemaId) schemas = schemas.Where(s => s.Id == schemaId);
        var id = await schemas
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .Select(s => (int?)s.Id).FirstOrDefaultAsync();
        return id ?? throw new InvalidBuildRequestException("Requested schema was not found for this bot.");
    }

    private async Task<int> SaveSchemaAsync(int botId, JsonElement schema)
    {
        var entity = new BotSchema
        {
            BotInstanceId = botId, Content = schema.GetRawText(), CreatedAt = DateTime.UtcNow
        };
        db.BotSchemas.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    private static void ValidateSettings(string? name, string? token, string? adminId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidBuildRequestException("Name is required.");
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidBuildRequestException("TelegramToken is required.");
        if (!long.TryParse(adminId, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            throw new InvalidBuildRequestException("AdminId must be a valid Telegram chat ID (integer).");
    }

    private static void ValidateSchema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array ||
            !schema.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array)
            throw new InvalidBuildRequestException("Schema must contain nodes and edges arrays.");
    }
}
