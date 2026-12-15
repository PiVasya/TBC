using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.EntityFrameworkCore;
using tbc.Data;
using tbc.Models.DTO;

namespace tbc.Services
{
    public class ContainerService : IContainerService, IDisposable
    {
        private readonly DockerClient _client;
        private readonly AppDbContext _db;
        private readonly DockerResourceIdentity _identity;
        private readonly IBotOperationGate _gate;
        private readonly OperationTrace? _trace;
        // A legacy container may be retired after its registration moves to the
        // replacement, but only if this scoped service verified it beforehand.
        private readonly HashSet<BotDeploymentContainer> _verifiedLegacyContainers = new();

        public ContainerService(AppDbContext db, DockerResourceIdentity identity, IBotOperationGate gate, OperationTrace? trace = null)
        {
            _db = db;
            _identity = identity;
            _gate = gate;
            _trace = trace;

            var dockerUri = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? new Uri("npipe://./pipe/docker_engine")
                : new Uri("unix:///var/run/docker.sock");

            _client = new DockerClientConfiguration(dockerUri).CreateClient();
        }

        public async Task<IEnumerable<ContainerDto>> GetContainersAsync()
        {
            var registrations = await _db.BotInstances.AsNoTracking()
                .Where(b => b.ContainerId != null)
                .Select(b => new { b.Id, ContainerId = b.ContainerId! })
                .ToListAsync();

            // Ambiguous registrations must not authorize any operation.
            var registeredBots = registrations
                .Where(b => DockerResourceIdentity.IsFullContainerId(b.ContainerId))
                .GroupBy(b => b.ContainerId, StringComparer.Ordinal)
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single().Id, StringComparer.Ordinal);

            if (registeredBots.Count == 0)
                return Array.Empty<ContainerDto>();

            var list = await _client.Containers.ListContainersAsync(
                new ContainersListParameters { All = true });

            return list.Where(c => registeredBots.TryGetValue(c.ID, out var botId)
                    && _identity.MatchesRegisteredContainer(c.Labels, botId))
                .Select(c => new ContainerDto
                {
                    Id = c.ID,
                    Name = c.Names?.FirstOrDefault()?.TrimStart('/') ?? c.ID,
                    Image = c.Image,
                    Status = c.State
                }).ToList();
        }

        public Task<bool> StartContainerAsync(string id) =>
            ExecuteIfRegisteredAsync(id, () =>
                _client.Containers.StartContainerAsync(id, new ContainerStartParameters()));

        public Task<bool> StopContainerAsync(string id) =>
            ExecuteIfRegisteredAsync(id, () =>
                _client.Containers.StopContainerAsync(id, new ContainerStopParameters
                {
                    WaitBeforeKillSeconds = 5
                }));

        public Task<bool> RemoveContainerAsync(string id) =>
            ExecuteIfRegisteredAsync(id, () =>
                _client.Containers.RemoveContainerAsync(id,
                    new ContainerRemoveParameters { Force = true }));

        // Used by BotService through DockerBotBuilder, so lifecycle operations
        // cannot bypass the registry and ownership checks of the container API.
        public async Task StopAndRemoveBotAsync(int botId, string id)
        {
            if (await GetRegisteredBotIdAsync(id) != botId)
                throw new InvalidOperationException("Container is not uniquely registered to this bot.");

            try
            {
                if (!await MatchesDockerContainerAsync(id, botId))
                    throw new InvalidOperationException("Container ownership check failed.");

                await _client.Containers.StopContainerAsync(id, new ContainerStopParameters
                {
                    WaitBeforeKillSeconds = 10
                });
                if (_trace?.IsDirect == true) _trace.Advance(2);
                await _client.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters());
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The exact registered container is already absent; cleanup is idempotent.
            }
        }

        public async Task<BotDeploymentContainer?> InspectRegisteredContainerAsync(int botId, string id)
        {
            if (await GetRegisteredBotIdAsync(id) != botId)
                throw new InvalidOperationException("Container is not uniquely registered to this bot.");

            try
            {
                var inspected = await _client.Containers.InspectContainerAsync(id);
                var labels = inspected.Config?.Labels;
                if (inspected.ID != id || inspected.Config is null ||
                    !_identity.MatchesRegisteredContainer(labels, botId))
                    throw new InvalidOperationException("Container ownership check failed.");

                int? schemaId = labels is not null &&
                    labels.TryGetValue(DockerResourceIdentity.VersionLabel, out var version)
                    ? int.Parse(version, System.Globalization.CultureInfo.InvariantCulture) : null;
                var container = new BotDeploymentContainer(botId, id, schemaId, inspected.State?.Running == true, inspected.Image);
                if (schemaId is null)
                    _verifiedLegacyContainers.Add(container);
                return container;
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // A stale registration does not prevent deployment of a new version.
                return null;
            }
        }

        // New containers are not yet registered. Retired containers are no longer
        // registered. In both cases require their exact ID and expected ownership.
        private async Task VerifyDeploymentContainerAsync(BotDeploymentContainer container)
        {
            if (!DockerResourceIdentity.IsFullContainerId(container.ContainerId) || container.BotId <= 0)
                throw new InvalidOperationException("Invalid deployment container reference.");
            if (await _db.BotInstances.AsNoTracking().AnyAsync(b =>
                b.ContainerId == container.ContainerId && b.Id != container.BotId))
                throw new InvalidOperationException("Deployment container belongs to another bot registration.");

            var inspected = await _client.Containers.InspectContainerAsync(container.ContainerId);
            var labels = inspected.Config?.Labels;
            if (inspected.ID != container.ContainerId || inspected.Config is null)
                throw new InvalidOperationException("Deployment container ID check failed.");

            if (container.SchemaId is int schemaId)
            {
                var expected = _identity.CreateLabels(container.BotId, schemaId);
                if (labels is null || !expected.All(label =>
                    labels.TryGetValue(label.Key, out var value) && value == label.Value))
                    throw new InvalidOperationException("Deployment container labels do not match.");
            }
            else if (!_verifiedLegacyContainers.Contains(container) ||
                !_identity.AllowLegacyContainers ||
                (labels is not null && labels.Keys.Any(key => key.StartsWith("tbc.", StringComparison.Ordinal))))
            {
                throw new InvalidOperationException("Legacy deployment container was not verified.");
            }
        }

        public async Task StopDeploymentContainerAsync(BotDeploymentContainer container)
        {
            await VerifyDeploymentContainerAsync(container);
            Console.WriteLine($"[ContainerService] Stopping deployment container {container.ContainerId}");
            await _client.Containers.StopContainerAsync(container.ContainerId,
                new ContainerStopParameters { WaitBeforeKillSeconds = 10 });
        }

        public async Task StartDeploymentContainerAsync(BotDeploymentContainer container)
        {
            await VerifyDeploymentContainerAsync(container);
            Console.WriteLine($"[ContainerService] Starting deployment container {container.ContainerId}");
            // Docker.DotNet returns false for an already started container (HTTP 304).
            // This is also a successful outcome when restoring the previous version.
            await _client.Containers.StartContainerAsync(container.ContainerId, new ContainerStartParameters());
        }

        public async Task RemoveDeploymentContainerAsync(BotDeploymentContainer container, bool force)
        {
            try
            {
                await VerifyDeploymentContainerAsync(container);
                Console.WriteLine($"[ContainerService] Removing deployment container {container.ContainerId}, force={force}");
                await _client.Containers.RemoveContainerAsync(container.ContainerId,
                    new ContainerRemoveParameters { Force = force });
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone. In particular, rollback may safely start the old bot.
            }
        }

        private async Task<bool> ExecuteIfRegisteredAsync(string id, Func<Task> operation)
        {
            var botId = await GetRegisteredBotIdAsync(id);
            if (botId is null)
                return false;

            // Serialize direct container API mutations with deployments and cleanup.
            await using var lease = await _gate.AcquireAsync(botId.Value);
            if (await GetRegisteredBotIdAsync(id) != botId)
                return false;
            await BotBuildQueue.ThrowIfActiveAsync(_db, botId.Value);
            try
            {
                if (!await MatchesDockerContainerAsync(id, botId.Value))
                    return false;

                await operation();
                return true;
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
        }

        private async Task<int?> GetRegisteredBotIdAsync(string id)
        {
            if (!DockerResourceIdentity.IsFullContainerId(id))
                return null;

            var botIds = await _db.BotInstances.AsNoTracking()
                .Where(b => b.ContainerId == id)
                .Select(b => b.Id)
                .Take(2)
                .ToListAsync();
            return botIds.Count == 1 ? botIds[0] : null;
        }

        private async Task<bool> MatchesDockerContainerAsync(string id, int botId)
        {
            // Docker accepts names and prefixes as well as IDs. Never act on
            // a name that happens to look like a full container ID.
            var container = await _client.Containers.InspectContainerAsync(id);
            return string.Equals(container.ID, id, StringComparison.Ordinal)
                && container.Config is not null
                && _identity.MatchesRegisteredContainer(container.Config.Labels, botId);
        }

        public async Task<string> InspectBuiltImageAsync(string tag, int botId, int schemaId, string buildId)
        {
            var image = await _client.Images.InspectImageAsync(tag);
            var labels = image.Config?.Labels;
            var expected = _identity.CreateLabels(botId, schemaId);
            if (!DockerCleanupPolicy.IsFullImageId(image.ID) || labels is null ||
                !expected.All(label => labels.TryGetValue(label.Key, out var value) && value == label.Value) ||
                !labels.TryGetValue("tbc.build.id", out var actualBuildId) || actualBuildId != buildId ||
                image.RepoTags?.Contains(tag, StringComparer.Ordinal) != true)
                throw new InvalidOperationException("Built image identity could not be verified.");
            return image.ID;
        }

        public Task CleanupBotResourcesAsync(int botId, BuiltBotImage? failedImage, bool deleted) =>
            new DockerResourceCleanup(_client, _db, _identity).RunAsync(botId, failedImage, deleted);

        public void Dispose() => _client.Dispose();
    }
}
