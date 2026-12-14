namespace tbc.Models.DTO;

// A status view, without the internal claim ID or sensitive build payload.
public sealed record BotBuildJobDto(
    long Id, int BotId, int SchemaId, string Kind, string Status,
    DateTime CreatedAt, DateTime UpdatedAt, DateTime? StartedAt,
    DateTime? FinishedAt, string? FailedStage, string? Error);
