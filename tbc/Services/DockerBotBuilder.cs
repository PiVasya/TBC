using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace tbc.Services
{
    public class DockerBotBuilder : IDockerBotBuilder
    {
        private readonly string _networkName;
        private readonly DockerResourceIdentity _identity;
        private readonly IContainerService _containers;

        public DockerBotBuilder(DockerResourceIdentity identity, IContainerService containers)
        {
            _identity = identity;
            _containers = containers;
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
            var labels = CreateLabelArguments(image.BotId, image.SchemaId);
            Console.WriteLine($"[DockerBotBuilder] Creating container {image.ContainerName} in network '{_networkName}'...");
            var output = await RunProcessOrThrow("docker", new[] { "create" }.Concat(labels)
                .Concat(new[] { "--name", image.ContainerName, "--network", _networkName, image.ImageId }));
            var containerId = output.Trim();
            if (!DockerResourceIdentity.IsFullContainerId(containerId))
                throw new InvalidOperationException("Docker did not return a full container ID.");

            Console.WriteLine($"[DockerBotBuilder] Prepared container ID: {containerId}");
            return new BotDeploymentContainer(image.BotId, containerId, image.SchemaId, false, image.ImageId);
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
