using System.Collections.Generic;
using System.Threading.Tasks;
using tbc.Models.DTO;

namespace tbc.Services
{
    public interface IContainerService
    {
        Task<IEnumerable<ContainerDto>> GetContainersAsync();
        Task<bool> StartContainerAsync(string id);
        Task<bool> StopContainerAsync(string id);
        Task<bool> RemoveContainerAsync(string id);
        Task StopAndRemoveBotAsync(int botId, string id);

        // Internal deployment operations (not exposed by ContainersController).
        Task<BotDeploymentContainer?> InspectRegisteredContainerAsync(int botId, string id);
        Task StopDeploymentContainerAsync(BotDeploymentContainer container);
        Task StartDeploymentContainerAsync(BotDeploymentContainer container);
        Task RemoveDeploymentContainerAsync(BotDeploymentContainer container, bool force);
        Task<string> InspectBuiltImageAsync(string tag, int botId, int schemaId, string buildId);
        Task CleanupBotResourcesAsync(int botId, BuiltBotImage? failedImage, bool deleted);

    }
}
