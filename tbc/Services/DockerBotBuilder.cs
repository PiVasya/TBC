using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using System.Text.Json;
using tbc.Data;

namespace tbc.Services
{
    public class DockerBotBuilder : IDockerBotBuilder
    {
        private readonly string _networkName;
        private readonly DockerResourceIdentity _identity;
        private readonly IContainerService _containers;
        private readonly AppDbContext _db;
        private readonly string _templatesPath;
        private readonly OperationTrace? _trace;

        public DockerBotBuilder(DockerResourceIdentity identity, IContainerService containers,
            AppDbContext db, IWebHostEnvironment env, OperationTrace? trace = null)
        {
            _identity = identity;
            _containers = containers;
            _db = db;
            _trace = trace;
            _templatesPath = Path.Combine(env.ContentRootPath, "Templates");
            _networkName = identity.NetworkName;
            Console.WriteLine($"[DockerBotBuilder] Using compose network: {_networkName}");
        }

        // Only builds an image. Never starts or stops any container.
        public async Task<BuiltBotImage> BuildImageAsync(
            int botId,
            int schemaId,
            string botCode,
            string botProj,
            string botDocker)
        {
            var buildId = Guid.NewGuid().ToString("N");
            // A unique build label prevents identical rebuilds from sharing an image ID.
            var labels = CreateLabelArguments(botId, schemaId)
                .Concat(new[] { "--label", $"tbc.build.id={buildId}" });
            var imageTag = $"tbc-bot-{botId}:v{schemaId}-{buildId}";
            var containerName = $"tbc-bot-{botId}-v{schemaId}-{buildId}";
            var basePath = Path.Combine("/tmp", "bot_" + buildId);
            Directory.CreateDirectory(basePath);

            Console.WriteLine($"[DockerBotBuilder] Working dir: {basePath}");
            Console.WriteLine($"[DockerBotBuilder] Image tag = {imageTag}");

            try
            {
                await File.WriteAllTextAsync(Path.Combine(basePath, "BotCode.csproj"), botProj);
                await File.WriteAllTextAsync(Path.Combine(basePath, "Program.cs"), botCode);
                await File.WriteAllTextAsync(Path.Combine(basePath, "Dockerfile"), botDocker);
                CopyStorageSource(_templatesPath, basePath);
                CopyWebSource(_templatesPath, basePath);
                _trace?.Advance(4);

                Console.WriteLine("[DockerBotBuilder] Building image...");
                await RunProcessOrThrow("docker", new[] { "build" }.Concat(labels)
                    .Concat(new[] { "-t", imageTag, basePath }));
                // Resolve the tag once; later operations use the verified immutable image ID.
                var imageId = await _containers.InspectBuiltImageAsync(imageTag, botId, schemaId, buildId);
                Console.WriteLine($"[DockerBotBuilder] Image built: {imageTag}");

                return new BuiltBotImage(botId, schemaId, imageTag, containerName, imageId);
            }
            finally
            {
                // The build context may contain a Telegram token; it is no longer needed.
                try
                {
                    Directory.Delete(basePath, recursive: true);
                    Console.WriteLine($"[DockerBotBuilder] Removed build context: {basePath}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[DockerBotBuilder] WARNING: Build context cleanup failed: {ex.Message}");
                }
            }
        }

        // Create without starting: the previous bot can still receive Telegram updates.
        public async Task<BotDeploymentContainer> CreateContainerAsync(BuiltBotImage image)
        {
            var labels = CreateLabelArguments(image.BotId, image.SchemaId)
                .Concat(new[] { "--label", $"{BotDashboardRoute.InstanceLabel}={image.ContainerName}" });
            var volume = await EnsureDataVolumeAsync(image.BotId);
            Console.WriteLine($"[DockerBotBuilder] Creating container {image.ContainerName} in network '{_networkName}'...");
            var output = await RunProcessOrThrow("docker", new[] { "create" }.Concat(labels)
                .Concat(new[] { "--name", image.ContainerName, "--network", _networkName,
                    "--mount", $"type=volume,source={volume},target=/data,volume-nocopy",
                    "--env", $"TBC_WEB_INSTANCE={image.ContainerName}", image.ImageId }));
            var containerId = output.Trim();
            if (!DockerResourceIdentity.IsFullContainerId(containerId))
                throw new InvalidOperationException("Docker did not return a full container ID.");

            // Inspect the exact created container before it can ever be started.
            // A failed check is a preparation failure; existing cleanup will
            // remove only the stopped candidate and never its persistent volume.
            using var mounts = JsonDocument.Parse(await RunProcessOrThrow("docker",
                new[] { "inspect", "--format", "{{json .Mounts}}", containerId }));
            var dataMounts = mounts.RootElement.EnumerateArray().Where(m =>
                m.GetProperty("Destination").GetString() == "/data").ToList();
            if (dataMounts.Count != 1 || dataMounts[0].GetProperty("Type").GetString() != "volume" ||
                dataMounts[0].GetProperty("Name").GetString() != volume ||
                !dataMounts[0].GetProperty("RW").GetBoolean())
                throw new InvalidOperationException("Bot data mount could not be verified.");
            Console.WriteLine($"[DockerBotBuilder] Prepared container ID: {containerId}");
            return new BotDeploymentContainer(image.BotId, containerId, image.SchemaId, false, image.ImageId);
        }

        private async Task<string> EnsureDataVolumeAsync(int botId)
        {
            // All calls run under the existing per-bot advisory lock.
            var createdAt = await _db.BotInstances.AsNoTracking().Where(b => b.Id == botId)
                .Select(b => b.CreatedAt).SingleAsync();
            var name = _identity.DataVolumeName(botId, createdAt);
            var labels = _identity.CreateDataVolumeLabels(botId, createdAt);
            // Docker volume create is idempotent by name. It does NOT prove ownership.
            await RunProcessOrThrow("docker", new[] { "volume", "create", "--driver", "local", "--name", name }
                .Concat(labels.SelectMany(label => new[] { "--label", $"{label.Key}={label.Value}" })));
            using var inspected = JsonDocument.Parse(await RunProcessOrThrow("docker",
                new[] { "volume", "inspect", name }));
            var volume = inspected.RootElement.EnumerateArray().Single();
            var actualLabels = volume.GetProperty("Labels").Deserialize<Dictionary<string, string>>();
            var options = volume.GetProperty("Options");
            if (volume.GetProperty("Name").GetString() != name ||
                volume.GetProperty("Driver").GetString() != "local" ||
                volume.GetProperty("Scope").GetString() != "local" ||
                (options.ValueKind != JsonValueKind.Null &&
                    (options.ValueKind != JsonValueKind.Object || options.EnumerateObject().Any())) ||
                !_identity.MatchesDataVolume(actualLabels, botId, createdAt))
                throw new InvalidOperationException("Bot data volume ownership or driver check failed.");
            return name;
        }

        // Reused by the offline template smoke test. Never copy bin/obj (or
        // arbitrary runtime databases) into a Docker build context.
        public static void CopyStorageSource(string templatesPath, string destination)
        {
            var source = Path.Combine(templatesPath, "Storage");
            var migrations = Path.Combine(source, "Migrations");
            if (!Directory.Exists(migrations) ||
                !Directory.EnumerateFiles(migrations, "*ModelSnapshot.cs").Any() ||
                !Directory.EnumerateFiles(migrations, "*.Designer.cs").Any())
                throw new InvalidOperationException("Bot storage migrations are missing. Generate them with dotnet ef.");
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj") ||
                    Path.GetExtension(file) is not (".cs" or ".csproj")) continue;
                var target = Path.Combine(destination, "Storage", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        public static void CopyWebSource(string templatesPath, string destination)
        {
            // Fixed source list; no runtime files, build cache or arbitrary paths.
            var web = Path.Combine(destination, "Web");
            var assets = Path.Combine(destination, "wwwroot");
            Directory.CreateDirectory(web);
            Directory.CreateDirectory(assets);
            foreach (var name in new[] { "BotDashboard.cs", "DashboardStore.cs" })
                File.Copy(Path.Combine(templatesPath, "Web", name), Path.Combine(web, name));
            foreach (var name in new[] { "index.html", "dashboard.css", "dashboard.js" })
                File.Copy(Path.Combine(templatesPath, "Web", "wwwroot", name), Path.Combine(assets, name));
        }

        public Task<BotDeploymentContainer?> InspectRegisteredContainerAsync(int botId, string containerId) =>
            _containers.InspectRegisteredContainerAsync(botId, containerId);

        public Task StopContainerAsync(BotDeploymentContainer container) =>
            _containers.StopDeploymentContainerAsync(container);

        public Task StartContainerAsync(BotDeploymentContainer container) =>
            _containers.StartDeploymentContainerAsync(container);

        public Task RemoveContainerAsync(BotDeploymentContainer container, bool force) =>
            _containers.RemoveDeploymentContainerAsync(container, force);

        public Task StopAndRemoveBot(int botId, string containerId) =>
            _containers.StopAndRemoveBotAsync(botId, containerId);

        public Task CleanupBotResourcesAsync(int botId, BuiltBotImage? failedImage = null, bool deleted = false) =>
            _containers.CleanupBotResourcesAsync(botId, failedImage, deleted);

        private IEnumerable<string> CreateLabelArguments(int botId, int schemaId) =>
            _identity.CreateLabels(botId, schemaId)
                .SelectMany(label => new[] { "--label", $"{label.Key}={label.Value}" });

        private static async Task<string> RunProcessOrThrow(string fileName, IEnumerable<string> arguments)
        {
            var args = arguments.ToArray();
            Console.WriteLine($"[DockerBotBuilder] >>> {fileName} {string.Join(" ", args)}");
            var psi = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start {fileName}.");
            // Drain both streams concurrently so large Docker build logs cannot deadlock the process.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync());
            var outp = await stdoutTask;
            var err = await stderrTask;

            Console.WriteLine($"[DockerBotBuilder] <<< exitCode={proc.ExitCode}");
            if (!string.IsNullOrEmpty(outp)) Console.WriteLine($"[DockerBotBuilder] STDOUT:\n{outp}");
            if (!string.IsNullOrEmpty(err)) Console.WriteLine($"[DockerBotBuilder] STDERR:\n{err}");
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"{fileName} {args.FirstOrDefault()} failed with code {proc.ExitCode}.");
            return outp;
        }
    }
}
