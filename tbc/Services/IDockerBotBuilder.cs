namespace tbc.Services
{
    // A completed build; it does not imply a running container.
    public sealed record BuiltBotImage(int BotId, int SchemaId, string ImageTag, string ContainerName, string ImageId);

    // An exact Docker ID obtained during this deployment. A null schema ID
    // is reserved for a previously registered, unmarked legacy container.
    public sealed record BotDeploymentContainer(int BotId, string ContainerId, int? SchemaId, bool WasRunning, string? ImageId = null);

    public interface IDockerBotBuilder
    {
        Task<BuiltBotImage> BuildImageAsync(
            int botId,
            int schemaId,
            string botCode,
            string botProj,
            string botDocker);

        Task<BotDeploymentContainer> CreateContainerAsync(BuiltBotImage image);
        Task<BotDeploymentContainer?> InspectRegisteredContainerAsync(int botId, string containerId);
        Task StopContainerAsync(BotDeploymentContainer container);
        Task StartContainerAsync(BotDeploymentContainer container);
        Task RemoveContainerAsync(BotDeploymentContainer container, bool force);

        Task StopAndRemoveBot(int botId, string containerId);
        Task CleanupBotResourcesAsync(int botId, BuiltBotImage? failedImage = null, bool deleted = false);
    }
}
