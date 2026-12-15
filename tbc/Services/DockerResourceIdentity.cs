using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace tbc.Services
{
    /// <summary>
    /// Identifies resources created by this installation of TBC.
    /// A legacy container still needs an exact registration in PostgreSQL.
    /// </summary>
    public sealed class DockerResourceIdentity
    {
        public const string ManagedLabel = "tbc.managed";
        public const string InstanceLabel = "tbc.instance";
        public const string BotIdLabel = "tbc.bot.id";
        public const string VersionLabel = "tbc.bot.version";

        public string InstanceName { get; }
        public string NetworkName => $"{InstanceName}_default";
        public bool AllowLegacyContainers { get; }

        public DockerResourceIdentity()
        {
            // Compose passes its effective project name into the API container.
            InstanceName = Environment.GetEnvironmentVariable("COMPOSE_PROJECT_NAME") ?? "tbc";
            if (!Regex.IsMatch(InstanceName, "\\A[a-z0-9][a-z0-9_-]*\\z"))
                throw new InvalidOperationException("Invalid COMPOSE_PROJECT_NAME for Docker resource ownership.");

            var legacySetting = Environment.GetEnvironmentVariable("TBC_ALLOW_LEGACY_CONTAINERS");
            if (legacySetting is null)
                AllowLegacyContainers = true;
            else if (bool.TryParse(legacySetting, out var allowLegacy))
                AllowLegacyContainers = allowLegacy;
            else
                throw new InvalidOperationException("TBC_ALLOW_LEGACY_CONTAINERS must be true or false.");
        }

        public Dictionary<string, string> CreateLabels(int botId, int schemaId)
        {
            if (botId <= 0) throw new ArgumentOutOfRangeException(nameof(botId));
            if (schemaId <= 0) throw new ArgumentOutOfRangeException(nameof(schemaId));

            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ManagedLabel] = "true",
                [InstanceLabel] = InstanceName,
                [BotIdLabel] = botId.ToString(CultureInfo.InvariantCulture),
                [VersionLabel] = schemaId.ToString(CultureInfo.InvariantCulture)
            };
        }

        public const string DataVolumeLabel = "tbc.bot.data";
        public const string BotBirthLabel = "tbc.bot.birth";

        // The birth value comes from persisted PostgreSQL, not the current build.
        // A fresh database reusing bot ID 1 cannot adopt an old bot's data volume.
        public string DataVolumeName(int botId, DateTime createdAt)
        {
            var labels = CreateDataVolumeLabels(botId, createdAt);
            var input = string.Join(":", InstanceName, labels[BotIdLabel], labels[BotBirthLabel]);
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
            return $"tbc-data-{labels[BotIdLabel]}-{Convert.ToHexString(hash).ToLowerInvariant()[..32]}";
        }

        public Dictionary<string, string> CreateDataVolumeLabels(int botId, DateTime createdAt)
        {
            if (botId <= 0) throw new ArgumentOutOfRangeException(nameof(botId));
            if (createdAt.Kind != DateTimeKind.Utc || createdAt == default)
                throw new InvalidOperationException("Bot creation time must be persisted UTC.");
            return new(StringComparer.Ordinal)
            {
                [ManagedLabel] = "true",
                [InstanceLabel] = InstanceName,
                [BotIdLabel] = botId.ToString(CultureInfo.InvariantCulture),
                [BotBirthLabel] = createdAt.Ticks.ToString(CultureInfo.InvariantCulture),
                [DataVolumeLabel] = "sqlite"
            };
        }

        public bool MatchesDataVolume(IDictionary<string, string>? labels, int botId, DateTime createdAt) =>
            labels is not null && CreateDataVolumeLabels(botId, createdAt).All(expected =>
                labels.TryGetValue(expected.Key, out var actual) && actual == expected.Value);

        // Call only AFTER verifying the exact registered container ID and bot ID.
        public bool MatchesRegisteredContainer(IDictionary<string, string>? labels, int botId)
        {
            if (botId <= 0) return false;

            // Only completely unmarked containers may use the legacy fallback.
            // Partial, invalid or foreign TBC labels always fail closed.
            if (labels is null || !labels.Keys.Any(key => key.StartsWith("tbc.", StringComparison.Ordinal)))
                return AllowLegacyContainers;

            return MatchesOwnedResource(labels, botId);
        }

        // Automatic cleanup must NEVER use legacy compatibility.
        public bool MatchesOwnedResource(IDictionary<string, string>? labels, int botId)
        {
            return botId > 0 && labels is not null
                && labels.TryGetValue(ManagedLabel, out var managed) && managed == "true"
                && labels.TryGetValue(InstanceLabel, out var instance) && instance == InstanceName
                && labels.TryGetValue(BotIdLabel, out var owner) && owner == botId.ToString(CultureInfo.InvariantCulture)
                && labels.TryGetValue(VersionLabel, out var version)
                && int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var schemaId)
                && schemaId > 0;
        }

        public static bool IsFullContainerId(string? id) =>
            id is { Length: 64 } && id.All(c =>
                (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
    }
}
