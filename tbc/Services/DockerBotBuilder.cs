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
            var labels = CreateLabelArguments(botId, schemaId);
            var buildId = Guid.NewGuid().ToString("N");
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
                Console.WriteLine($"[DockerBotBuilder] Image built: {imageTag}");

                return new BuiltBotImage(botId, schemaId, imageTag, containerName);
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

        // Start a container only after the caller has completed the build stage.
        public async Task<string> RunBotAsync(BuiltBotImage image)
        {
            var labels = CreateLabelArguments(image.BotId, image.SchemaId);
            Console.WriteLine($"[DockerBotBuilder] Running image {image.ImageTag} in network '{_networkName}'...");
            var runOut = await RunProcessOrThrow("docker", new[] { "run", "-d" }.Concat(labels)
                .Concat(new[] { "--name", image.ContainerName, "--network", _networkName, image.ImageTag }));
            var containerId = runOut.Trim();
            if (!DockerResourceIdentity.IsFullContainerId(containerId))
                throw new InvalidOperationException("Docker did not return a full container ID.");

            Console.WriteLine($"[DockerBotBuilder] New container ID: {containerId}");
            return containerId;
        }

        public Task StopAndRemoveBot(int botId, string containerId) =>
            _containers.StopAndRemoveBotAsync(botId, containerId);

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
