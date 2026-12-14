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

        public BotService(AppDbContext db,
                          IDockerBotBuilder builder,
                          IWebHostEnvironment env)
        {
            _db = db;
            _builder = builder;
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

            // 2) сохраняем схему
            _db.BotSchemas.Add(new BotSchema
            {
                BotInstanceId = bot.Id,
                Content = req.Schema.GetRawText(),
                CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();

            // 3) стартуем контейнер
            await RestartContainerAsync(bot);

            return ToDto(bot);
        }

        public async Task<BotDto?> UpdateAsync(int id, UpdateBotRequest req)
        {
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
            return true;
        }

        public async Task<bool> StopAsync(int id)
        {
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null || string.IsNullOrEmpty(bot.ContainerId)) return false;

            try
            {
                await _builder.StopAndRemoveBot(bot.Id, bot.ContainerId);
                bot.Status = "Stopped";
                bot.ContainerId = null;
                await _db.SaveChangesAsync();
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
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return false;

            return (await RestartContainerAsync(bot)) is null;
        }

        public async Task<BotDto?> RebuildAsync(int id, UpdateBotRequest req)
        {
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

            // Commit point for this stage: the new image is ready. Only now may we
            // stop/remove the old container. Rollback after a launch failure is a later patch.
            if (!string.IsNullOrEmpty(oldId))
            {
                try
                {
                    Console.WriteLine($"[BotService] Build succeeded. Removing old container: {oldId}");
                    await _builder.StopAndRemoveBot(bot.Id, oldId);
                }
                catch (Exception ex)
                {
                    // Preserve registration and do not start a duplicate if removal failed.
                    Console.WriteLine($"[BotService] ERROR: StopAndRemove failed: {ex.Message}");
                    bot.Status = "Error";
                    await _db.SaveChangesAsync();
                    return "New image built, but the previous container could not be removed. See API logs.";
                }

                bot.ContainerId = null;
                bot.Status = "Stopped";
                await _db.SaveChangesAsync();
            }

            string newId;
            try
            {
                newId = await _builder.RunBotAsync(image);
            }
            catch (Exception ex)
            {
                bot.Status = "Error";
                await _db.SaveChangesAsync();
                Console.WriteLine($"[BotService] ERROR: New container launch failed: {ex.Message}");
                return "New image built, but container launch failed. See API logs.";
            }

            bot.ContainerId = newId;
            bot.Status = "Running";
            if (settings is not null)
            {
                bot.Name = settings.Name;
                bot.Token = settings.TelegramToken;
                bot.AdminId = settings.AdminId;
            }
            await _db.SaveChangesAsync();
            Console.WriteLine($"[BotService] === New container registered: {newId} ===");
            return null;
        }
    }

    public sealed class BotDeploymentException : Exception
    {
        public BotDeploymentException(string message) : base(message) { }
    }
}
