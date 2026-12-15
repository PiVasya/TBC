using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using tbc.Services;

internal static class LiveChecks
{
    public static async Task RunAsync()
    {
        var live = new LiveEvents();
        var trace = new OperationTrace(live);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapGet("/api/live", (HttpContext context) => live.StreamAsync(context));
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync("/api/live", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new Exception("Central SSE content type missing.");
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(body);
            await ReadAsync(reader, "ready", timeout.Token);
            trace.BeginBuild(123, 7, "Start");
            using (var phase = await ReadAsync(reader, "progress", timeout.Token))
                if (phase.RootElement.GetProperty("completedSteps").GetInt32() != 2) throw new Exception("Wrong initial build milestone.");
            trace.Advance(4);
            using (var phase = await ReadAsync(reader, "progress", timeout.Token))
                if (phase.RootElement.GetProperty("completedSteps").GetInt32() != 4) throw new Exception("Live milestone was not delivered.");
            live.Invalidate("bots");
            using (var changed = await ReadAsync(reader, "refresh", timeout.Token))
                if (changed.RootElement.GetProperty("scope").GetString() != "bots") throw new Exception("Wrong refresh scope.");
            trace.Finish("failed");
            using (var phase = await ReadAsync(reader, "progress", timeout.Token))
                if (phase.RootElement.GetProperty("state").GetString() != "failed") throw new Exception("Failure was not delivered.");
            // Reconnect obtains the latest phase, not a stale intermediate stage.
            using var reconnect = await client.GetAsync("/api/live", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            await using var replayBody = await reconnect.Content.ReadAsStreamAsync(timeout.Token);
            using var replay = new StreamReader(replayBody);
            using (var latest = await ReadAsync(replay, "progress", timeout.Token))
                if (latest.RootElement.GetProperty("state").GetString() != "failed") throw new Exception("SSE replay lost failure.");
            using (await ReadAsync(replay, "ready", timeout.Token)) { }
        }
        finally { await app.StopAsync(); }
        Console.WriteLine("Central SSE progress, invalidation and reconnect smoke checks passed.");
    }

    private static async Task<JsonDocument> ReadAsync(StreamReader reader, string expected, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line != "event: " + expected) continue;
            var data = await reader.ReadLineAsync(ct);
            if (data is null || !data.StartsWith("data: ", StringComparison.Ordinal)) throw new Exception("Invalid SSE data.");
            return JsonDocument.Parse(data[6..]);
        }
        throw new Exception("SSE ended before " + expected);
    }
}
