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

        public ContainerService(AppDbContext db)
        {
            _db = db;

            var dockerUri = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? new Uri("npipe://./pipe/docker_engine")
                : new Uri("unix:///var/run/docker.sock");

            _client = new DockerClientConfiguration(dockerUri).CreateClient();
        }

        public async Task<IEnumerable<ContainerDto>> GetContainersAsync()
        {
            // До введения Docker-меток реестр ботов является списком
            // разрешённых контейнеров. Имена и короткие ID не допускаются.
            var ids = await _db.BotInstances.AsNoTracking()
                .Where(b => b.ContainerId != null)
                .Select(b => b.ContainerId!)
                .ToListAsync();
            var registeredIds = ids.Where(IsFullContainerId)
                .ToHashSet(StringComparer.Ordinal);

            if (registeredIds.Count == 0)
                return Array.Empty<ContainerDto>();

            var list = await _client.Containers.ListContainersAsync(
                new ContainersListParameters { All = true });

            return list.Where(c => registeredIds.Contains(c.ID))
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

        private async Task<bool> ExecuteIfRegisteredAsync(string id, Func<Task> operation)
        {
            if (!IsFullContainerId(id) || !await _db.BotInstances.AsNoTracking()
                    .AnyAsync(b => b.ContainerId == id))
            {
                // Не обращаемся к Docker для незарегистрированных ID.
                return false;
            }

            try
            {
                // Docker принимает не только ID, но и имена контейнеров.
                // Проверяем, что найден именно зарегистрированный контейнер.
                var container = await _client.Containers.InspectContainerAsync(id);
                if (!string.Equals(container.ID, id, StringComparison.Ordinal))
                    return false;

                await operation();
                return true;
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Зарегистрированный контейнер мог быть уже удалён.
                return false;
            }
        }

        private static bool IsFullContainerId(string? id) =>
            id is { Length: 64 } && id.All(c =>
                (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        public void Dispose() => _client.Dispose();
    }
}
