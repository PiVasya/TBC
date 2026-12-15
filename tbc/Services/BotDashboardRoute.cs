using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace tbc.Services;

// Deliberately not a general reverse proxy: only the bot's dashboard routes
// are permitted and only the inspected registered container can be selected.
public static class BotDashboardRoute
{
    public const string InstanceLabel = "tbc.web.instance";
    public const string InstanceHeader = "X-TBC-Instance";
    public const string OperationHeader = "X-TBC-Operation";
    public const int Port = 8080;

    private static readonly HashSet<string> GetPaths = new(StringComparer.Ordinal)
    {
        "", "dashboard.css", "dashboard.js", "api/info", "api/overview", "api/events", "api/event",
        "api/users", "api/live", "api/db", "api/db/rows", "api/db/integrity", "api/db/backup"
    };

    public static bool Allows(string method, string path) =>
        method == "GET" && GetPaths.Contains(path) || method == "POST" && path == "api/db/checkpoint";

    public static bool MatchesInstance(int botId, string? version, string? containerName, string? instance)
    {
        if (botId <= 0 || !int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var schemaId) || schemaId <= 0 ||
            instance is null || containerName != "/" + instance) return false;
        var prefix = $"tbc-bot-{botId.ToString(CultureInfo.InvariantCulture)}-v{schemaId.ToString(CultureInfo.InvariantCulture)}-";
        return instance.StartsWith(prefix, StringComparison.Ordinal) && instance.Length == prefix.Length + 32 &&
            instance[prefix.Length..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    public static Uri? Target(string? ip, string method, string path, string query)
    {
        if (!Allows(method, path) || query.Length > 2048 ||
            !IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) ||
            address.ToString() != ip) return null;
        // Destination comes only from Docker network inspection; path is allowlisted.
        return new UriBuilder(Uri.UriSchemeHttp, address.ToString(), Port, "/" + path) { Query = query }.Uri;
    }
}
