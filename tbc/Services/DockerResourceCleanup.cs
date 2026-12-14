using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.EntityFrameworkCore;
using tbc.Data;

namespace tbc.Services;

// Called only under the bot's operation gate, after a confirmed lifecycle outcome.
// Cleanup is best effort; never changes the result of a successful deployment.
internal sealed class DockerResourceCleanup(DockerClient client, AppDbContext db, DockerResourceIdentity identity)
{
    public async Task RunAsync(int botId, BuiltBotImage? failedImage, bool deleted)
    {
        var bot = await db.BotInstances.AsNoTracking().SingleOrDefaultAsync(b => b.Id == botId);
        if (deleted ? bot is not null : bot is null) return;
        if (failedImage is not null && (failedImage.BotId != botId ||
            !DockerCleanupPolicy.IsFullImageId(failedImage.ImageId))) return;

        // Unregistered stopped containers may remain from a failed create or retire.
        // Never stop or force-remove a running orphan; its state is ambiguous.
        var containers = await client.Containers.ListContainersAsync(new ContainersListParameters { All = true });
        foreach (var item in containers.Where(c => identity.MatchesOwnedResource(c.Labels, botId)))
        {
            if (failedImage is not null && item.ImageID != failedImage.ImageId) continue;
            if (!DockerResourceIdentity.IsFullContainerId(item.ID)) continue;
            try
            {
                var inspected = await client.Containers.InspectContainerAsync(item.ID);
                if (inspected.ID != item.ID || inspected.State is null) continue;
                if (failedImage is not null && (inspected.Name != "/" + failedImage.ContainerName ||
                    inspected.Image != failedImage.ImageId || inspected.State.Status != "created")) continue;
                var registered = await db.BotInstances.AsNoTracking().AnyAsync(b => b.ContainerId == item.ID);
                if (!DockerCleanupPolicy.CanRemoveContainer(identity, botId, item.ID,
                    inspected.Config?.Labels, inspected.State.Status, inspected.State.Running, registered))
                {
                    if (!registered && inspected.State.Running)
                        Console.WriteLine($"[DockerCleanup] WARNING: Unregistered running container retained: {item.ID}");
                    continue;
                }
                await client.Containers.RemoveContainerAsync(item.ID,
                    new ContainerRemoveParameters { Force = false, RemoveVolumes = false });
                Console.WriteLine($"[DockerCleanup] Removed unused container: {item.ID}");
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[DockerCleanup] WARNING: Container {item.ID} retained: {ex.Message}");
            }
        }

        // Existing bots can have no image history before this migration. Do not
        // guess which of their old images was the previous working version.
        if (!deleted && failedImage is null &&
            (!DockerCleanupPolicy.IsFullImageId(bot!.CurrentImageId) ||
             !DockerCleanupPolicy.IsFullImageId(bot.PreviousImageId) || bot.CurrentImageId == bot.PreviousImageId))
        {
            Console.WriteLine($"[DockerCleanup] Bot {botId}: older images retained until two successful image IDs are known.");
            return;
        }

        var images = await client.Images.ListImagesAsync(new ImagesListParameters { All = true });
        foreach (var item in images.Where(i => identity.MatchesOwnedResource(i.Labels, botId)))
        {
            if (failedImage is not null && item.ID != failedImage.ImageId) continue;
            if (!DockerCleanupPolicy.IsFullImageId(item.ID)) continue;
            try
            {
                var inspected = await client.Images.InspectImageAsync(item.ID);
                if (inspected.ID != item.ID) continue;
                // Recheck all registrations and all containers, including stopped
                // and foreign containers. Non-forced deletion is a final Docker guard.
                var retained = await db.BotInstances.AsNoTracking().AnyAsync(b =>
                    b.CurrentImageId == item.ID || b.PreviousImageId == item.ID);
                var users = await client.Containers.ListContainersAsync(new ContainersListParameters { All = true });
                var inUse = users.Any(c => !DockerCleanupPolicy.IsFullImageId(c.ImageID) || c.ImageID == item.ID);
                if (!DockerCleanupPolicy.CanRemoveImage(identity, botId, item.ID, inspected.Config?.Labels,
                    inspected.RepoTags, inspected.RepoDigests, inUse, retained)) continue;
                // NoPrune prevents removal of untagged parent images. No global prune.
                await client.Images.DeleteImageAsync(item.ID, new ImageDeleteParameters { Force = false, NoPrune = true });
                Console.WriteLine($"[DockerCleanup] Removed unused image: {item.ID}");
            }
            catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[DockerCleanup] WARNING: Image {item.ID} retained: {ex.Message}");
            }
        }
    }
}
