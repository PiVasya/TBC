using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace tbc.Services.Exports;

public sealed record ExportRequest(string? Name, string? Target, string? AdminId, JsonElement Schema);

internal sealed record ExportSpec(string Name, string Target, long AdminId, string Schema)
{
    public static readonly string[] Targets = ["linux-x64", "win-x64", "rpm-x64", "android-arm64", "docker-x64"];
    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
        { "StartNode", "TextNode", "DelayNode", "ActionNode", "ButtonNode", "QuestionNode" };
    private static readonly HashSet<string> TextFields = new(StringComparer.Ordinal) { "command", "label", "duration" };
    private static readonly HashSet<string> FlagFields = new(StringComparer.Ordinal)
        { "logUsage", "notifyAdmin", "saveToDb", "delete", "ColumnLayout" };

    public static ExportSpec Parse(ExportRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 120 || name.Any(char.IsControl) ||
            request.Target is not { } targetName || !Targets.Contains(targetName, StringComparer.Ordinal))
            throw new InvalidBuildRequestException("Specify a bot name and a supported export target.");
        long admin = 0;
        if (!string.IsNullOrWhiteSpace(request.AdminId) &&
            !long.TryParse(request.AdminId, NumberStyles.Integer, CultureInfo.InvariantCulture, out admin))
            throw new InvalidBuildRequestException("AdminId must be an integer or empty.");
        var schema = request.Schema;
        if (schema.ValueKind != JsonValueKind.Object || schema.GetRawText().Length > 512_000 ||
            !schema.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array ||
            !schema.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array ||
            nodes.GetArrayLength() is < 2 or > 256 || edges.GetArrayLength() > 1024)
            throw new InvalidBuildRequestException("Invalid schema or schema size limit exceeded.");
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var commands = new Dictionary<string, string>(StringComparer.Ordinal);
        var cleanNodes = new List<object>();
        var cleanEdges = new List<object>();
        foreach (var node in nodes.EnumerateArray())
        {
            var id = RequiredString(node, "id");
            var type = RequiredString(node, "type");
            if (id.Length > 120 || !Regex.IsMatch(id, @"\A[A-Za-z0-9_]+\z") || !Types.Contains(type) || ids.ContainsKey(id) ||
                !node.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new InvalidBuildRequestException("Invalid, duplicate or unsupported node.");
            // Never use arbitrary JSON strings as C# identifiers. Keep the
            // original graph's node IDs but allow only safe identifier suffixes.
            ids.Add(id, id);
            types.Add(id, type);
            var cleanData = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var field in data.EnumerateObject())
            {
                if (TextFields.Contains(field.Name))
                {
                    var value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString() :
                        field.Name == "duration" && field.Value.ValueKind == JsonValueKind.Number ? field.Value.GetRawText() : null;
                    if (value is null || value.Length > 8192 || value.Any(c => c is '\0' or '\u0085' or '\u2028' or '\u2029'))
                        throw new InvalidBuildRequestException("Invalid node text or duration.");
                    cleanData[field.Name] = value;
                }
                else if (FlagFields.Contains(field.Name))
                {
                    if (field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidBuildRequestException("Invalid node flag.");
                    cleanData[field.Name] = field.Value.GetBoolean();
                }
            }
            if (type == "StartNode" && cleanData.TryGetValue("command", out var command) && command is string text && !string.IsNullOrWhiteSpace(text))
                commands.Add(id, text);
            cleanNodes.Add(new { id, type, data = cleanData });
        }
        var linkedCommands = new HashSet<string>(StringComparer.Ordinal);
        var linkedStarts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in edges.EnumerateArray())
        {
            var source = RequiredString(edge, "source");
            var target = RequiredString(edge, "target");
            if (!ids.ContainsKey(source) || !ids.ContainsKey(target) || types[target] == "StartNode" ||
                (types[source] == "StartNode" && types[target] == "ButtonNode"))
                throw new InvalidBuildRequestException("Schema contains an invalid edge.");
            if (commands.TryGetValue(source, out var commandText) && linkedStarts.Add(source) && !linkedCommands.Add(commandText))
                throw new InvalidBuildRequestException("Duplicate start command.");
            cleanEdges.Add(new { source, target });
        }
        if (linkedCommands.Count == 0)
            throw new InvalidBuildRequestException("A start command and at least one executable node are required.");
        return new ExportSpec(name, targetName, admin, JsonSerializer.Serialize(new { nodes = cleanNodes, edges = cleanEdges }));
    }

    private static string RequiredString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrEmpty(value.GetString()) ? value.GetString()! : throw new InvalidBuildRequestException("Invalid schema identifier.");
}
