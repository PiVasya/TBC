using System.Text.Json;

namespace tbc.Models.Requests;

public sealed class RebuildBotRequest : UpdateBotRequest
{
    // Submit a new draft and its build atomically, or select an existing version.
    // With neither supplied, older clients request the latest saved version.
    public JsonElement? Schema { get; set; }
    public int? SchemaId { get; set; }
}
