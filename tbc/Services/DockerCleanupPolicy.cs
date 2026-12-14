using System.Text.RegularExpressions;

namespace tbc.Services;

// Conservative, pure decisions shared by the cleanup code and smoke tests.
public static class DockerCleanupPolicy
{
    public static bool IsFullImageId(string? id) =>
        id is { Length: 71 } && id.StartsWith("sha256:", StringComparison.Ordinal)
        && DockerResourceIdentity.IsFullContainerId(id[7..]);

    public static bool CanRemoveContainer(DockerResourceIdentity identity, int botId,
        string? id, IDictionary<string, string>? labels, string? state,
        bool running, bool registered) =>
        DockerResourceIdentity.IsFullContainerId(id) && identity.MatchesOwnedResource(labels, botId)
        && !running && !registered && (state is "created" or "exited" or "dead");

    public static bool CanRemoveImage(DockerResourceIdentity identity, int botId,
        string? id, IDictionary<string, string>? labels, IEnumerable<string>? tags,
        IEnumerable<string>? digests, bool inUse, bool retained)
    {
        if (!IsFullImageId(id) || !identity.MatchesOwnedResource(labels, botId) || inUse || retained)
            return false;
        // Never delete registry references or aliases belonging to another project.
        // Docker refuses deletion by immutable ID when multiple tags exist; leave those alone.
        if (digests?.Any(d => !string.IsNullOrEmpty(d) && d != "<none>@<none>") == true)
            return false;
        var realTags = (tags ?? Array.Empty<string>()).Where(t => t != "<none>:<none>").ToArray();
        if (realTags.Length > 1) return false;
        var version = labels![DockerResourceIdentity.VersionLabel];
        var pattern = $@"\Atbc-bot-{botId}:v{Regex.Escape(version)}-[0-9a-f]{{32}}\z";
        return realTags.All(t => t is not null && Regex.IsMatch(t, pattern));
    }
}
