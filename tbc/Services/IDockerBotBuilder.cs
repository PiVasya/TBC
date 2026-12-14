namespace tbc.Services
{
    /// <summary>
    /// Интерфейс для сервиса, который собирает и запускает Docker-бота.
    /// </summary>
    public interface IDockerBotBuilder
    {
        Task<string> CreateAndRunBot(
            int botId,
            int schemaId,
            string botCode,
            string botProj,
            string botDocker
        );

        Task StopAndRemoveBot(int botId, string containerId);
    }
}
