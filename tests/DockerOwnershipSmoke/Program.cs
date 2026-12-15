using tbc.Services;

// Standalone smoke test: no database, Docker daemon or external test packages.
var originalProject = Environment.GetEnvironmentVariable("COMPOSE_PROJECT_NAME");
var originalLegacy = Environment.GetEnvironmentVariable("TBC_ALLOW_LEGACY_CONTAINERS");
try
{
    Environment.SetEnvironmentVariable("COMPOSE_PROJECT_NAME", "tbc-test");
    Environment.SetEnvironmentVariable("TBC_ALLOW_LEGACY_CONTAINERS", "true");
    var identity = new DockerResourceIdentity();
    var labels = identity.CreateLabels(15, 42);
    Check(identity.NetworkName == "tbc-test_default", "Compose network");
    Check(labels.Count == 4 && labels[DockerResourceIdentity.VersionLabel] == "42", "Schema ID label");
    Check(identity.MatchesRegisteredContainer(labels, 15), "Own resource");
    Check(!identity.MatchesRegisteredContainer(labels, 16), "Wrong bot");
    Check(identity.MatchesRegisteredContainer(null, 15), "Legacy compatibility");
    Check(identity.MatchesRegisteredContainer(new Dictionary<string, string> { ["other"] = "value" }, 15), "Legacy unrelated labels");
    Check(!identity.MatchesRegisteredContainer(new Dictionary<string, string> { ["tbc.unknown"] = "value" }, 15), "Partial TBC labels");
    foreach (var key in labels.Keys)
    {
        var incomplete = new Dictionary<string, string>(labels);
        incomplete.Remove(key);
        Check(!identity.MatchesRegisteredContainer(incomplete, 15), $"Missing {key}");
    }
    var birth = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
    var volume = identity.DataVolumeName(15, birth);
    var volumeLabels = identity.CreateDataVolumeLabels(15, birth);
    Check(volume == identity.DataVolumeName(15, birth), "Stable per-bot SQLite volume");
    Check(volume != identity.DataVolumeName(15, birth.AddTicks(10)), "Reused ID has another data volume");
    Check(volume != identity.DataVolumeName(16, birth), "Other bot has another data volume");
    Check(identity.MatchesDataVolume(volumeLabels, 15, birth), "Own SQLite volume");
    Check(!identity.MatchesDataVolume(volumeLabels, 16, birth), "Wrong SQLite owner");
    Check(!identity.MatchesDataVolume(volumeLabels, 15, birth.AddTicks(10)), "Wrong bot incarnation");
    Check(!identity.MatchesDataVolume(null, 15, birth), "Never adopt legacy volume");
    Check(!identity.MatchesDataVolume(labels, 15, birth), "Container labels cannot authorize a volume");
    Check(!identity.MatchesDataVolume(new Dictionary<string, string>(volumeLabels)
        { [DockerResourceIdentity.InstanceLabel] = "other" }, 15, birth), "Foreign SQLite volume");
    var webInstance = "tbc-bot-15-v42-" + new string('a', 32);
    Check(BotDashboardRoute.MatchesInstance(15, "42", "/" + webInstance, webInstance), "Dashboard exact instance");
    Check(!BotDashboardRoute.MatchesInstance(16, "42", "/" + webInstance, webInstance), "Dashboard wrong bot");
    Check(!BotDashboardRoute.MatchesInstance(15, "43", "/" + webInstance, webInstance), "Dashboard wrong schema");
    Check(!BotDashboardRoute.MatchesInstance(15, "42", "/foreign", webInstance), "Dashboard wrong name");
    Check(!BotDashboardRoute.MatchesInstance(15, "42", null, null), "Dashboard never routes legacy image");
    Check(BotDashboardRoute.Target("172.20.0.4", "GET", "api/overview", "?hours=24")?.AbsoluteUri ==
        "http://172.20.0.4:8080/api/overview?hours=24", "Dashboard fixed internal endpoint");
    Check(BotDashboardRoute.Target("172.20.0.4", "GET", "../api/secret", "") is null, "Dashboard traversal rejected");
    Check(BotDashboardRoute.Target("172.20.0.4", "GET", "http://other/", "") is null, "Dashboard arbitrary URL rejected");
    Check(BotDashboardRoute.Target("127.0.0.1", "GET", "api/info", "") is null, "Dashboard loopback rejected");
    Check(BotDashboardRoute.Target("example.org", "GET", "api/info", "") is null, "Dashboard unverified host rejected");
    Check(BotDashboardRoute.Target("172.20.0.4", "GET", "api/live", "")?.AbsoluteUri ==
        "http://172.20.0.4:8080/api/live", "Dashboard fixed SSE endpoint");
    Check(BotDashboardRoute.Target("172.20.0.4", "POST", "api/live", "") is null, "Dashboard SSE is read-only");
    Check(BotDashboardRoute.Target("172.20.0.4", "POST", "api/db/checkpoint", "") is not null, "Dashboard maintenance allowed");
    Check(BotDashboardRoute.Target("172.20.0.4", "POST", "api/db/rows", "") is null, "Dashboard arbitrary write rejected");
    Check(BotDashboardRoute.Target("172.20.0.4", "GET", "api/info", new string('x', 2049)) is null, "Dashboard oversized query rejected");
    var foreign = new Dictionary<string, string>(labels) { [DockerResourceIdentity.InstanceLabel] = "tbc-other" };
    Check(!identity.MatchesRegisteredContainer(foreign, 15), "Foreign installation");
    var unmanaged = new Dictionary<string, string>(labels) { [DockerResourceIdentity.ManagedLabel] = "false" };
    Check(!identity.MatchesRegisteredContainer(unmanaged, 15), "Not managed");
    foreach (var version in new[] { "", "0", "-1", "abc", " 42", "999999999999" })
    {
        var invalid = new Dictionary<string, string>(labels) { [DockerResourceIdentity.VersionLabel] = version };
        Check(!identity.MatchesRegisteredContainer(invalid, 15), $"Invalid schema ID '{version}'");
    }
    Check(DockerResourceIdentity.IsFullContainerId(new string('a', 64)), "Full Docker ID");
    Check(!DockerResourceIdentity.IsFullContainerId("tbc-bot-15"), "Container name rejected");
    Check(!DockerResourceIdentity.IsFullContainerId(new string('a', 12)), "Short ID rejected");
    Check(!DockerResourceIdentity.IsFullContainerId(new string('g', 64)), "Non-hex ID rejected");
    Check(!DockerResourceIdentity.IsFullContainerId(null), "Null ID rejected");
    var containerId = new string('a', 64);
    var imageId = "sha256:" + new string('b', 64);
    var tags = new[] { "tbc-bot-15:v42-" + new string('c', 32) };
    Check(!identity.MatchesOwnedResource(null, 15), "Cleanup never adopts unmarked resources");
    Check(DockerCleanupPolicy.IsFullImageId(imageId), "Full immutable image ID");
    Check(!DockerCleanupPolicy.IsFullImageId(tags[0]), "Image tag rejected as ID");
    Check(DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, labels, "created", false, false), "Unused created container");
    Check(DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, labels, "exited", false, false), "Unused exited container");
    Check(!DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, labels, "running", true, false), "Running orphan retained");
    Check(!DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, labels, "exited", true, false), "Running flag wins");
    Check(!DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, labels, "exited", false, true), "Registered stopped container retained");
    Check(!DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, labels, "restarting", false, false), "Restarting container retained");
    Check(!DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, foreign, "exited", false, false), "Foreign container retained");
    Check(!DockerCleanupPolicy.CanRemoveContainer(identity, 15, containerId, null, "exited", false, false), "Legacy container retained");
    Check(DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, tags, null, false, false), "Unused own image");
    Check(DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, null, null, false, false), "Unused untagged own image");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, tags, null, false, true), "Current or previous image retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, tags, null, true, false), "Image referenced by any container retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, foreign, tags, null, false, false), "Foreign image retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 16, imageId, labels, tags, null, false, false), "Different bot image retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, null, tags, null, false, false), "Legacy image retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, new[] { "other-project:latest" }, null, false, false), "External tag retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, tags.Append("other-project:latest"), null, false, false), "Shared tag retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, tags.Append("tbc-bot-15:v42-" + new string('d', 32)), null, false, false), "Multiple aliases retained");
    Check(!DockerCleanupPolicy.CanRemoveImage(identity, 15, imageId, labels, tags, new[] { "registry/image@" + imageId }, false, false), "Registry digest retained");
    Environment.SetEnvironmentVariable("TBC_ALLOW_LEGACY_CONTAINERS", "false");
    var strict = new DockerResourceIdentity();
    Check(!strict.MatchesRegisteredContainer(null, 15), "Strict mode rejects legacy");
    Check(strict.MatchesRegisteredContainer(labels, 15), "Strict mode accepts own resource");
    Console.WriteLine("Docker ownership smoke checks passed.");
}
finally
{
    Environment.SetEnvironmentVariable("COMPOSE_PROJECT_NAME", originalProject);
    Environment.SetEnvironmentVariable("TBC_ALLOW_LEGACY_CONTAINERS", originalLegacy);
}

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException($"Failed: {name}");
    Console.WriteLine($"PASS: {name}");
}
