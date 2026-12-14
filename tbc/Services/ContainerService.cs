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

        public ContainerService(AppDbContext db, DockerResourceIdentity identity)
        {
            _db = db;
            _identity = identity;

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
                    Name = c.Names.FirstOrDefault()?.TrimStart('/'),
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
                await _client.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters());
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The exact registered container is already absent; cleanup is idempotent.
            }
        }

        private async Task<bool> ExecuteIfRegisteredAsync(string id, Func<Task> operation)
        {
            var botId = await GetRegisteredBotIdAsync(id);
            if (botId is null)
                return false;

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

        public void Dispose() => _client.Dispose();
    }
}
