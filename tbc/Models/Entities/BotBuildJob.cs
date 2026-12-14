namespace tbc.Models.Entities;

public static class BotBuildJobKind
{
    public const string Create = "Create";
    public const string Start = "Start";
    public const string Rebuild = "Rebuild";

    public static bool IsValid(string kind) => kind is Create or Start or Rebuild;
}

public static class BotBuildJobStatus
{
    public const string Queued = "Queued";
    public const string Generating = "Generating";
    public const string Building = "Building";
    public const string Deploying = "Deploying";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";

    public const string ActiveFilter = "\"Status\" IN ('Queued', 'Generating', 'Building', 'Deploying')";
    public const string ValidFilter = "\"Status\" IN ('Queued', 'Generating', 'Building', 'Deploying', 'Completed', 'Failed', 'Cancelled')";
    public const string ActiveBotIndex = "UX_BotBuildJobs_ActiveBot";

    public static bool IsExecuting(string status) => status is Generating or Building or Deploying;
    public static bool CanAdvance(string from, string to) => (from, to) is
        (Generating, Building) or (Building, Deploying) or (Deploying, Completed);
}

// Internal durable work item. Do not serialize it directly to the HTTP API:
// the immutable build inputs include the Telegram token and schema content.
public sealed class BotBuildJob
{
    public long Id { get; set; }
    public int BotId { get; set; }
    public int SchemaId { get; set; }
    public string SchemaJson { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string TelegramToken { get; set; } = null!;
    public string AdminId { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string Status { get; set; } = BotBuildJobStatus.Queued;
    public Guid? ClaimId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? FailedStage { get; set; }
    public string? Error { get; set; }
}
