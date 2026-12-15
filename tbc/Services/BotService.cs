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
        private readonly OperationTrace? _trace;

        public BotService(AppDbContext db,
                          IDockerBotBuilder builder,
                          IWebHostEnvironment env,
                          IBotOperationGate gate, OperationTrace? trace = null)
        {
            _db = db;
            _builder = builder;
            _gate = gate;
            _trace = trace;
            _templatesPath = Path.Combine(env.ContentRootPath, "Templates");
        }

        // A single query returns the registration and its latest job together.
        // The job DTO contains no token, schema payload or internal claim ID.
        private IQueryable<BotDto> BotViews(int? id = null)
        {
            var latestJobs = _db.BotBuildJobs.AsNoTracking().Where(job =>
                !_db.BotBuildJobs.Any(newer => newer.BotId == job.BotId && newer.Id > job.Id));
            var bots = _db.BotInstances.AsNoTracking();
            if (id is int botId) bots = bots.Where(bot => bot.Id == botId);
            return from bot in bots
                   join job in latestJobs on bot.Id equals job.BotId into jobs
                   from job in jobs.DefaultIfEmpty()
                   orderby bot.Id
                   select new BotDto(bot.Id, bot.Name, bot.Token, bot.AdminId, bot.ContainerId,
                       bot.Status, bot.CreatedAt, job == null ? null : new BotBuildJobDto(
                           job.Id, job.BotId, job.SchemaId, job.Kind, job.Status, job.CreatedAt,
                           job.UpdatedAt, job.StartedAt, job.FinishedAt, job.FailedStage, job.Error));
        }

        public async Task<IEnumerable<BotDto>> ListAsync() =>
            await BotViews().ToListAsync();

        public async Task<BotDto?> UpdateAsync(int id, UpdateBotRequest req)
        {
            await using var lease = await _gate.AcquireAsync(id);
            await BotBuildQueue.ThrowIfActiveAsync(_db, id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return null;

            bot.Name = req.Name;
            bot.Token = req.TelegramToken;
            bot.AdminId = req.AdminId;
            await _db.SaveChangesAsync();
            return await GetByIdAsync(bot.Id);
        }

        public Task<BotDto?> GetByIdAsync(int id) =>
            BotViews(id).SingleOrDefaultAsync();

        public async Task<bool> DeleteAsync(int id)
        {
            await using var lease = await _gate.AcquireAsync(id);
            await BotBuildQueue.ThrowIfActiveAsync(_db, id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return false;
            _trace?.Advance(1);

            if (!string.IsNullOrEmpty(bot.ContainerId))
            {
                try { await _builder.StopAndRemoveBot(bot.Id, bot.ContainerId); }
                catch (Exception ex)
                {
                    Console.WriteLine($"[BotService] Delete refused or failed for BotId={bot.Id}: {ex.Message}");
                    return false;
                }
            }

            _trace?.Advance(3); // no registered container, or it was removed
            _db.BotInstances.Remove(bot);
            await _db.SaveChangesAsync();
            _trace?.Advance(4);
            await TryCleanupAsync(id, deleted: true);
            _trace?.Advance(5);
            return true;
        }

        public async Task<bool> StopAsync(int id)
        {
            await using var lease = await _gate.AcquireAsync(id);
            await BotBuildQueue.ThrowIfActiveAsync(_db, id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null || string.IsNullOrEmpty(bot.ContainerId)) return false;
            _trace?.Advance(1);

            try
            {
                // Capture the image of bots deployed before the history migration.
                var registered = await _builder.InspectRegisteredContainerAsync(bot.Id, bot.ContainerId);
                await _builder.StopAndRemoveBot(bot.Id, bot.ContainerId);
                _trace?.Advance(3);
                if (DockerCleanupPolicy.IsFullImageId(registered?.ImageId))
                    bot.CurrentImageId ??= registered!.ImageId;
                bot.Status = "Stopped";
                bot.ContainerId = null;
                await _db.SaveChangesAsync();
                _trace?.Advance(4);
                await TryCleanupAsync(id);
                _trace?.Advance(5);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] Stop refused or failed for BotId={bot.Id}: {ex.Message}");
                return false;
            }
        }

        // Synchronous entry points retained for the existing deployment smoke tests.
        // HTTP uses BotBuildSubmission exclusively.
        public async Task<bool> StartAsync(int id)
        {
            await using var lease = await _gate.AcquireAsync(id);
            await BotBuildQueue.ThrowIfActiveAsync(_db, id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return false;

            return (await RestartContainerAsync(bot)).Error is null;
        }

        public async Task<BotDto?> RebuildAsync(int id, UpdateBotRequest req)
        {
            await using var lease = await _gate.AcquireAsync(id);
            await BotBuildQueue.ThrowIfActiveAsync(_db, id);
            var bot = await _db.BotInstances.FindAsync(id);
            if (bot is null) return null;

            // Apply the requested settings only if the new version is successfully started.
            var result = await RestartContainerAsync(bot, req);
            if (result.Error is not null)
                throw new BotDeploymentException(result.Error);
            return ToDto(bot);
        }


        private BotDto ToDto(BotInstance b)
            => new BotDto(b.Id, b.Name, b.Token, b.AdminId, b.ContainerId, b.Status, b.CreatedAt);

        // Internal worker entry point: the runner holds the bot gate from before
        // claim until after the terminal status is written. Do not reacquire it.
        internal async Task<BotDeploymentOutcome> ExecuteClaimedBuildAsync(
            BotBuildJob job, Func<string, Task> advanceStage)
        {
            if (job.Status != BotBuildJobStatus.Generating || job.ClaimId is null ||
                !BotBuildJobKind.IsValid(job.Kind))
                throw new InvalidOperationException("Invalid claimed build job.");

            var bot = await _db.BotInstances.FindAsync(job.BotId)
                ?? throw new InvalidOperationException("Claimed bot not found.");
            var settings = new UpdateBotRequest
            {
                Name = job.Name, TelegramToken = job.TelegramToken, AdminId = job.AdminId
            };
            return await RestartContainerAsync(bot, settings, job, advanceStage);
        }

        /// <summary>
        /// The currently registered container and its settings are unchanged if preparation fails.
        /// A queued build uses its immutable snapshot, not the current bot settings or latest schema.
        /// </summary>
        private async Task<BotDeploymentOutcome> RestartContainerAsync(BotInstance bot,
            UpdateBotRequest? settings = null, BotBuildJob? job = null, Func<string, Task>? advanceStage = null)
        {
            Console.WriteLine($"[BotService] === Prepare build for BotId={bot.Id} ===");
            var oldId = bot.ContainerId;
            int schemaId;
            string generatedCode, generatedProj, generatedDocker;

            async Task<BotDeploymentOutcome> PreparationFailedAsync(Exception ex, string phase)
            {
                Console.WriteLine($"[BotService] ERROR: {phase} failed for BotId={bot.Id}: {ex.Message}");
                if (string.IsNullOrEmpty(oldId))
                {
                    bot.Status = "Error";
                    await _db.SaveChangesAsync();
                }
                return new($"{phase} failed; the previous container was not changed. See API logs.");
            }

            try
            {
                string schemaJson;
                if (job is not null)
                {
                    schemaId = job.SchemaId;
                    schemaJson = job.SchemaJson;
                }
                else
                {
                    // Only the legacy synchronous path selects the latest saved schema.
                    var schema = await _db.BotSchemas.AsNoTracking()
                        .Where(s => s.BotInstanceId == bot.Id)
                        .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
                        .Select(s => new { s.Id, s.Content }).FirstOrDefaultAsync()
                        ?? throw new InvalidOperationException("Schema not found");
                    schemaId = schema.Id;
                    schemaJson = schema.Content;
                }
                Console.WriteLine($"[BotService] Loaded schema ID={schemaId}, JSON length={schemaJson.Length}");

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
                (generatedCode, generatedProj, generatedDocker) =
                    SchemaCodeGenerator.GenerateCode(
                        schemaJson: cleanJson,
                        telegramToken: settings?.TelegramToken ?? bot.Token,
                        BotId : bot.Id,
                        adminChatId: Convert.ToInt64(settings?.AdminId ?? bot.AdminId),
                        templatesPath: _templatesPath,
                        schemaId: schemaId);
                Console.WriteLine($"[BotService] GeneratedCode length={generatedCode.Length}");
                Console.WriteLine($"[BotService] GeneratedProj length={generatedProj.Length}");
                Console.WriteLine($"[BotService] GeneratedDocker length={generatedDocker.Length}");
                _trace?.Advance(3);
            }
            catch (Exception ex)
            {
                return await PreparationFailedAsync(ex, "Bot generation");
            }

            // Persist each stage before beginning its side effects. A lost claim or
            // failed stage update must not be interpreted as permission to deploy.
            if (advanceStage is not null)
                await advanceStage(BotBuildJobStatus.Building);
            BuiltBotImage image;
            try
            {
                image = await _builder.BuildImageAsync(bot.Id, schemaId, generatedCode, generatedProj, generatedDocker);
                _trace?.Advance(5);
            }
            catch (Exception ex)
            {
                return await PreparationFailedAsync(ex, "Image build");
            }

            try
            {
                if (advanceStage is not null)
                    await advanceStage(BotBuildJobStatus.Deploying);
            }
            catch
            {
                // The build succeeded, but no deployment is authorized yet.
                await TryCleanupAsync(bot.Id, failedImage: image);
                throw;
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
                _trace?.Advance(6);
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
                return new("Container preparation failed; the previous container was not stopped. See API logs.");
            }

            try
            {
                if (previous is { WasRunning: true })
                    await _builder.StopContainerAsync(previous);
                _trace?.Advance(7);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] ERROR: Previous container stop failed: {ex.Message}");
                return await RollbackAsync(bot, previous, candidate, image, "Previous container stop failed.");
            }

            try
            {
                await _builder.StartContainerAsync(candidate);
                _trace?.Advance(8);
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
                        return new("Container registration is uncertain; previous container retained. See API logs.", RequiresReconciliation: true);
                    // The save committed despite the reported failure. Accept the
                    // current values explicitly rather than reverting tracked settings.
                    _db.Entry(bot).OriginalValues.SetValues(_db.Entry(bot).CurrentValues);
                    _db.Entry(bot).State = EntityState.Unchanged;
                }
                catch (Exception verificationError)
                {
                    Console.WriteLine($"[BotService] ERROR: Registration/rollback could not be confirmed: {verificationError.Message}");
                    return new("Container registration or rollback is uncertain; inspect Docker and PostgreSQL. See API logs.", RequiresReconciliation: true);
                }
            }

            _trace?.Advance(9);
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
            return new(null);
        }

        private async Task TryCleanupAsync(int botId, BuiltBotImage? failedImage = null, bool deleted = false)
        {
            try { await _builder.CleanupBotResourcesAsync(botId, failedImage, deleted); }
            catch (Exception ex)
            {
                Console.WriteLine($"[BotService] WARNING: Docker cleanup deferred for BotId={botId}: {ex.Message}");
            }
        }

        private async Task<BotDeploymentOutcome> RollbackAsync(BotInstance bot, BotDeploymentContainer? previous,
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
                return new(reason + " Rollback blocked: replacement cleanup failed. Previous registration retained. See API logs.", RequiresReconciliation: true);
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
                        return new(reason + " Previous container restored. See API logs.");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[BotService] ERROR: Rollback could not restore {previous.ContainerId}: {ex.Message}");
                        bot.Status = "Error";
                        await _db.SaveChangesAsync();
                        return new(reason + " Previous container could not be restored; its registration was retained. See API logs.");
                    }
                }

                // Never turn a previously stopped container into a running one as a
                // side effect of a failed deployment. Keep its original registration.
                bot.Status = previous is null ? "Error" : "Stopped";
                await _db.SaveChangesAsync();
                return new(reason + " Replacement removed; no previously running container to restore. See API logs.");
            }
            finally
            {
                // Try to restore service before best-effort cleanup of the failed image.
                await TryCleanupAsync(bot.Id, failedImage: image);
            }
        }
    }

    internal sealed record BotDeploymentOutcome(string? Error, bool RequiresReconciliation = false);

    public sealed class BotDeploymentException : Exception
    {
        public BotDeploymentException(string message) : base(message) { }
    }
}
