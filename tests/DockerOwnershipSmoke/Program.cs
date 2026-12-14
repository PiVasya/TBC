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
