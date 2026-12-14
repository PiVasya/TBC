using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using tbc.Data;
using tbc.Models.DTO;
using tbc.Models.Entities;
using tbc.Models.Requests;
using tbc.Services.CodeGen;

namespace tbc.Services
{
    public class BotService : IBotService
    {
        private readonly AppDbContext _db;
        private readonly IDockerBotBuilder _builder;
        private readonly string _templatesPath;
        private readonly IBotOperationGate _gate;

        public BotService(AppDbContext db,
                          IDockerBotBuilder builder,
                          IWebHostEnvironment env,
                          IBotOperationGate gate)
        {
            _db = db;
            _builder = builder;
            _gate = gate;
            _templatesPath = Path.Combine(env.ContentRootPath, "Templates");
        }

        public Task<IEnumerable<BotDto>> ListAsync() =>
            _db.BotInstances
               .AsNoTracking()
               .OrderBy(b => b.Id)
               .Select(b => new BotDto(b.Id, b.Name, b.Token, b.AdminId, b.ContainerId, b.Status, b.CreatedAt))
               .ToListAsync()
               .ContinueWith(t => (IEnumerable<BotDto>)t.Result);

        public async Task<BotDto> CreateAsync(CreateBotRequest req)
        {
            // Publish the bot and schema only after the operation gate is acquired.
            // Other requests must not see a half-created bot without the gate.
            await using var transaction = await _db.Database.BeginTransactionAsync();
            var bot = new BotInstance
            {
                Name = req.Name,
                Token = req.TelegramToken,
                AdminId = req.AdminId,
                Status = "Creating",
                CreatedAt = DateTime.UtcNow
            };
            _db.BotInstances.Add(bot);
            await _db.SaveChangesAsync();  // bot.Id появился

            await using var lease = await _gate.AcquireAsync(bot.Id);
            // 2) сохраняем схему
            _db.BotSchemas.Add(new BotSchema
            {
                BotInstanceId = bot.Id,
                Content = req.Schema.GetRawText(),
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();

            await transaction.CommitAsync();

            // 3) стартуем контейнер
            await RestartContainerAsync(bot);

            return ToDto(bot);
        }

        public async Task<BotDto?> UpdateAsync(int id, UpdateBotRequest req)
        {
            await using var lease = await _gate.AcquireAsync(id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return null;

            bot.Name = req.Name;
            bot.Token = req.TelegramToken;
            bot.AdminId = req.AdminId;
            await _db.SaveChangesAsync();
            return ToDto(bot);
        }

        public Task<BotDto?> GetByIdAsync(int id) =>
            _db.BotInstances
               .AsNoTracking()
               .Where(b => b.Id == id)
               .Select(b => new BotDto(b.Id, b.Name, b.Token, b.AdminId, b.ContainerId, b.Status, b.CreatedAt))
               .FirstOrDefaultAsync();

        public async Task<bool> DeleteAsync(int id)
        {
            await using var lease = await _gate.AcquireAsync(id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return false;

            if (!string.IsNullOrEmpty(bot.ContainerId))
            {
                try { await _builder.StopAndRemoveBot(bot.Id, bot.ContainerId); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BotService] Delete refused or failed for BotId={bot.Id}: {ex.Message}");
                    return false;
                }
            }

            _db.BotInstances.Remove(bot);
            await _db.SaveChangesAsync();
            await TryCleanupAsync(id, deleted: true);
            return true;
        }

        public async Task<bool> StopAsync(int id)
        {
            await using var lease = await _gate.AcquireAsync(id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null || string.IsNullOrEmpty(bot.ContainerId)) return false;

            try
            {
                // Capture the image of bots deployed before the history migration.
                var registered = await _builder.InspectRegisteredContainerAsync(bot.Id, bot.ContainerId);
                await _builder.StopAndRemoveBot(bot.Id, bot.ContainerId);
                if (DockerCleanupPolicy.IsFullImageId(registered?.ImageId))
                    bot.CurrentImageId ??= registered!.ImageId;
                bot.Status = "Stopped";
                bot.ContainerId = null;
                await _db.SaveChangesAsync();
                await TryCleanupAsync(id);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] Stop refused or failed for BotId={bot.Id}: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> StartAsync(int id)
        {
            await using var lease = await _gate.AcquireAsync(id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return false;

            return (await RestartContainerAsync(bot)) is null;
        }

        public async Task<BotDto?> RebuildAsync(int id, UpdateBotRequest req)
        {
            await using var lease = await _gate.AcquireAsync(id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return null;

            // Apply the requested settings only if the new version is successfully started.
            var error = await RestartContainerAsync(bot, req);
            if (error is not null)
                throw new BotDeploymentException(error);
            return ToDto(bot);
        }


        private BotDto ToDto(BotInstance b)
            => new BotDto(b.Id, b.Name, b.Token, b.AdminId, b.ContainerId, b.Status, b.CreatedAt);

        /// <summary>
        /// Returns null on success, otherwise a safe error message for the caller.
        /// The currently registered container and its settings are unchanged if preparation fails.
        /// </summary>
        private async Task<string?> RestartContainerAsync(BotInstance bot, UpdateBotRequest? settings = null)
        {
            Console.WriteLine($"[BotService] === Prepare build for BotId={bot.Id} ===");
            var oldId = bot.ContainerId;
            BuiltBotImage image;

            try
            {
                // Load the latest saved schema before touching the active container.
                var schema = await _db.BotSchemas
                    .AsNoTracking()
                    .Where(s => s.BotInstanceId == bot.Id)
                    .OrderByDescending(s => s.CreatedAt)
                    .ThenByDescending(s => s.Id)
                    .Select(s => new { s.Id, s.Content })
                    .FirstOrDefaultAsync()
                    ?? throw new InvalidOperationException("Schema not found");
                var schemaJson = schema.Content;
                Console.WriteLine($"[BotService] Loaded schema ID={schema.Id}, JSON length={schemaJson.Length}");

                // Normalize schema for the existing generator.
                var root = JToken.Parse(schemaJson);
                var clean = new JObject(
                    new JProperty("nodes", new JArray(root["nodes"]!
                        .Select(n => new JObject(
                            new JProperty("id", n["id"]!),
                            new JProperty("type", n["type"]!),
                            new JProperty("data", n["data"]!)
                        )))),
                    new JProperty("edges", new JArray(root["edges"]!
                        .Select(e => new JObject(
                            new JProperty("source", e["source"]!),
                            new JProperty("target", e["target"]!)
                        ))))
                );
                var cleanJson = clean.ToString(Formatting.None);
                Console.WriteLine($"[BotService] Clean JSON length={cleanJson.Length}");
                // Generate the new source files.
                Console.WriteLine($"[BotService] Calling SchemaCodeGenerator.GenerateCode...");
                var (generatedCode, generatedProj, generatedDocker) =
                    SchemaCodeGenerator.GenerateCode(
                        schemaJson: cleanJson,
                        telegramToken: settings?.TelegramToken ?? bot.Token,
                        BotId : bot.Id,
                        adminChatId: Convert.ToInt64(settings?.AdminId ?? bot.AdminId),
                        templatesPath: _templatesPath);
                Console.WriteLine($"[BotService] GeneratedCode length={generatedCode.Length}");
                Console.WriteLine($"[BotService] GeneratedProj length={generatedProj.Length}");
                Console.WriteLine($"[BotService] GeneratedDocker length={generatedDocker.Length}");

                image = await _builder.BuildImageAsync(
                    bot.Id, schema.Id, generatedCode, generatedProj, generatedDocker);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] ERROR: Preparation/build failed for BotId={bot.Id}: {ex.Message}");
                if (string.IsNullOrEmpty(oldId))
                {
                    bot.Status = "Error";
                    await _db.SaveChangesAsync();
                }
                // No Docker operation on the old container has occurred. Keep its ID,
                // status and active configuration rather than reporting a successful rebuild.
                return "Bot generation or image build failed; the previous container was not changed. See API logs.";
            }

            // The new image is ready. Create a stopped replacement before touching
            // the active container; keep the latter until the new ID is committed.
            BotDeploymentContainer? previous = null;
            BotDeploymentContainer candidate;
            var oldValues = _db.Entry(bot).CurrentValues.Clone();
            try
            {
                if (!string.IsNullOrEmpty(oldId))
                    previous = await _builder.InspectRegisteredContainerAsync(bot.Id, oldId);
                candidate = await _builder.CreateContainerAsync(image);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] ERROR: Container preparation failed for BotId={bot.Id}: {ex.Message}");
                if (string.IsNullOrEmpty(oldId))
                {
                    bot.Status = "Error";
                    await _db.SaveChangesAsync();
                }
                await TryCleanupAsync(bot.Id, failedImage: image);
                return "Container preparation failed; the previous container was not stopped. See API logs.";
            }

            try
            {
                if (previous is { WasRunning: true })
                    await _builder.StopContainerAsync(previous);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] ERROR: Previous container stop failed: {ex.Message}");
                return await RollbackAsync(bot, previous, candidate, image, "Previous container stop failed.");
            }

            try
            {
                await _builder.StartContainerAsync(candidate);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] ERROR: New container launch failed: {ex.Message}");
                return await RollbackAsync(bot, previous, candidate, image, "New container launch failed.");
            }

            // The image history is committed atomically with the new container ID.
            var priorImageId = DockerCleanupPolicy.IsFullImageId(previous?.ImageId)
                ? previous!.ImageId : bot.CurrentImageId;
            if (DockerCleanupPolicy.IsFullImageId(priorImageId) && priorImageId != image.ImageId)
                bot.PreviousImageId = priorImageId;
            bot.CurrentImageId = image.ImageId;
            bot.ContainerId = candidate.ContainerId;
            bot.Status = "Running";
            if (settings is not null)
            {
                bot.Name = settings.Name;
                bot.Token = settings.TelegramToken;
                bot.AdminId = settings.AdminId;
            }

            try
            {
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                // A connection failure can happen after PostgreSQL commits. Do not
                // destroy the candidate until we know which ID was committed.
                Console.WriteLine($"[BotService] ERROR: Could not confirm new registration: {ex.Message}");
                try
                {
                    var persisted = await _db.BotInstances.AsNoTracking()
                        .Where(b => b.Id == bot.Id).Select(b => new { b.ContainerId }).SingleOrDefaultAsync();
                    if (persisted is not null && persisted.ContainerId == oldId)
                    {
                        _db.Entry(bot).CurrentValues.SetValues(oldValues);
                        _db.Entry(bot).State = EntityState.Unchanged;
                        return await RollbackAsync(bot, previous, candidate, image, "New container registration failed.");
                    }
                    if (persisted is null || persisted.ContainerId != candidate.ContainerId)
                        return "Container registration is uncertain; previous container retained. See API logs.";
                    // The save committed despite the reported failure. Accept the
                    // current values explicitly rather than reverting tracked settings.
                    _db.Entry(bot).OriginalValues.SetValues(_db.Entry(bot).CurrentValues);
                    _db.Entry(bot).State = EntityState.Unchanged;
                }
                catch (Exception verificationError)
                {
                    Console.WriteLine($"[BotService] ERROR: Registration/rollback could not be confirmed: {verificationError.Message}");
                    return "Container registration or rollback is uncertain; inspect Docker and PostgreSQL. See API logs.";
                }
            }

            Console.WriteLine($"[BotService] === New container registered: {candidate.ContainerId} ===");
            // Cleanup is intentionally after the database commit. If removal
            // fails, keep the new registration and report the leftover in logs.
            if (previous is not null)
            {
                try { await _builder.RemoveContainerAsync(previous, force: false); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BotService] WARNING: Retired container {previous.ContainerId} cleanup failed: {ex.Message}");
                }
            }
            await TryCleanupAsync(bot.Id);
            return null;
        }

        private async Task TryCleanupAsync(int botId, BuiltBotImage? failedImage = null, bool deleted = false)
        {
            try { await _builder.CleanupBotResourcesAsync(botId, failedImage, deleted); }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] WARNING: Docker cleanup deferred for BotId={botId}: {ex.Message}");
            }
        }

        private async Task<string> RollbackAsync(BotInstance bot, BotDeploymentContainer? previous,
            BotDeploymentContainer candidate, BuiltBotImage image, string reason)
        {
            // A failed start can still leave a running container (for example if
            // the Docker response was lost). Never restart the previous version
            // unless removal of the replacement has been confirmed.
            try
            {
                await _builder.RemoveContainerAsync(candidate, force: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] ERROR: Rollback blocked; candidate {candidate.ContainerId} could not be removed: {ex.Message}");
                bot.Status = "Error";
                await _db.SaveChangesAsync();
                return reason + " Rollback blocked: replacement cleanup failed. Previous registration retained. See API logs.";
            }

            try
            {
                if (previous is { WasRunning: true })
                {
                    try
                    {
                        await _builder.StartContainerAsync(previous);
                        bot.Status = "Running";
                        await _db.SaveChangesAsync();
                        Console.WriteLine($"[BotService] Restored previous container {previous.ContainerId}");
                        return reason + " Previous container restored. See API logs.";
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[BotService] ERROR: Rollback could not restore {previous.ContainerId}: {ex.Message}");
                        bot.Status = "Error";
                        await _db.SaveChangesAsync();
                        return reason + " Previous container could not be restored; its registration was retained. See API logs.";
                    }
                }

                // Never turn a previously stopped container into a running one as a
                // side effect of a failed deployment. Keep its original registration.
                bot.Status = previous is null ? "Error" : "Stopped";
                await _db.SaveChangesAsync();
                return reason + " Replacement removed; no previously running container to restore. See API logs.";
            }
            finally
            {
                // Try to restore service before best-effort cleanup of the failed image.
                await TryCleanupAsync(bot.Id, failedImage: image);
            }
        }
    }

    public sealed class BotDeploymentException : Exception
    {
        public BotDeploymentException(string message) : base(message) { }
    }
}
