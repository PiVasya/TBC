namespace tbc.Services
{
    // A completed build; it does not imply a running container.
    public sealed record BuiltBotImage(int BotId, int SchemaId, string ImageTag, string ContainerName);

    public interface IDockerBotBuilder
    {
        Task<BuiltBotImage> BuildImageAsync(
            int botId,
            int schemaId,
            string botCode,
            string botProj,
            string botDocker);

        Task<string> RunBotAsync(BuiltBotImage image);

        Task StopAndRemoveBot(int botId, string containerId);
    }
}
