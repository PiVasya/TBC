using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using GeneratedBot.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace GeneratedBot.Web;

internal static class BotDashboard
{
    internal static WebApplication Create(string path, int botId, int schemaId, string instance,
        Func<CancellationToken, Task>? polling = null, int port = 8080, bool loopback = false, BotJournal? journal = null, string? standaloneAccess = null)
    {
        if (string.IsNullOrWhiteSpace(instance)) throw new InvalidOperationException("Web route identity is missing.");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory
        });
        if (standaloneAccess is not null)
            builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            if (loopback) options.Listen(IPAddress.Loopback, port);
            else options.ListenAnyIP(port);
        });
        if (polling is not null)
            builder.Services.AddHostedService<PollingWorker>(services => new PollingWorker(polling,
                services.GetRequiredService<IHostApplicationLifetime>()));
        var app = builder.Build();
        var store = new DashboardStore(path);
        var maintenance = new SemaphoreSlim(1, 1);
        app.Use(async (context, next) =>
        {
            if (standaloneAccess is null)
            {
                // The hosted route is unchanged. No bot port is published.
                if (context.Request.Headers["X-TBC-Instance"].Count != 1 ||
                    !string.Equals(context.Request.Headers["X-TBC-Instance"].ToString(), instance, StringComparison.Ordinal))
                { context.Response.StatusCode = 404; return; }
                context.Response.Headers["X-TBC-Instance"] = instance;
            }
            else
            {
                // Standalone builds have no central proxy. Require an unpredictable
                // per-run browser capability; deny DNS rebinding and cross-origin access.
                if (context.Request.Host.Host is not ("127.0.0.1" or "localhost"))
                { context.Response.StatusCode = 403; return; }
                var cookieName = "tbc_" + instance;
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/" &&
                    context.Request.Query.TryGetValue("access", out var access) && access.Count == 1 &&
                    SecretEquals(access.ToString(), standaloneAccess))
                {
                    context.Response.Cookies.Append(cookieName, standaloneAccess, new CookieOptions
                    { HttpOnly = true, SameSite = SameSiteMode.Strict, IsEssential = true, Path = "/" });
                    context.Response.Redirect("/");
                    return;
                }
                if (!context.Request.Cookies.TryGetValue(cookieName, out var cookie) || !SecretEquals(cookie, standaloneAccess))
                { context.Response.StatusCode = 403; return; }
                if (context.Request.Headers.TryGetValue("Origin", out var origin) &&
                    !string.Equals(origin.ToString(), $"{context.Request.Scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase))
                { context.Response.StatusCode = 403; return; }
            }
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            try { await next(context); }
            catch (Exception ex) when (!context.Response.HasStarted && (ex is SqliteException or IOException or InvalidOperationException))
            {
                // No SQL, DB path, Telegram data or token in the response/log.
                Console.Error.WriteLine($"Dashboard operation failed ({ex.GetType().Name}).");
                context.Response.StatusCode = 503;
                await context.Response.WriteAsJsonAsync(new { error = "SQLite temporarily unavailable. Retry later." });
            }
        });
        IResult Asset(string name, string contentType)
        {
            var embedded = typeof(BotDashboard).Assembly.GetManifestResourceStream("TbcAssets." + name);
            return embedded is not null ? Results.File(embedded, contentType) :
                Results.File(Path.Combine(AppContext.BaseDirectory, "wwwroot", name), contentType);
        }
        app.MapGet("/", () => Asset("index.html", "text/html; charset=utf-8"));
        app.MapGet("/dashboard.css", () => Asset("dashboard.css", "text/css; charset=utf-8"));
        app.MapGet("/dashboard.js", () => Asset("dashboard.js", "text/javascript; charset=utf-8"));
        app.MapGet("/api/info", () => Results.Ok(new { botId, schemaId }));
        app.MapGet("/api/live", (HttpContext context) => StreamChanges(context, journal));
        app.MapGet("/api/overview", (int? hours) => ValidHours(hours)
            ? Results.Ok(store.Overview(hours ?? 24)) : Bad());
        app.MapGet("/api/events", (int? hours, long? before, string? kind, string? outcome, string? search) =>
            ValidHours(hours) && before.GetValueOrDefault() >= 0 && Short(kind, 64) && Short(outcome, 32) && Short(search, 200)
                ? Results.Ok(store.Events(hours ?? 24, before ?? 0, kind ?? "", outcome ?? "", search ?? "")) : Bad());
        app.MapGet("/api/event", (long id) => id <= 0 ? Bad() :
            store.Event(id) is { } entry ? Results.Ok(entry) : Results.NotFound());
        app.MapGet("/api/users", (int? offset, string? search) => ValidOffset(offset) && Short(search, 200)
            ? Results.Ok(store.Users(offset ?? 0, search ?? "")) : Bad());
        app.MapGet("/api/db", () => Results.Ok(store.Database()));
        app.MapGet("/api/db/rows", (string table, int? offset) =>
            ValidOffset(offset) && table is "Events" or "Users" or "Chats" or "Runs" or "__EFMigrationsHistory"
                ? Results.Ok(store.Rows(table, offset ?? 0)) : Bad());
        app.MapGet("/api/db/integrity", () => Maintain(() => Results.Ok(store.Integrity())));
        app.MapPost("/api/db/checkpoint", (HttpContext context) =>
            context.Request.Headers["X-TBC-Operation"].ToString() == "checkpoint"
                ? Maintain(() => Results.Ok(store.Checkpoint())) : Bad());
        app.MapGet("/api/db/backup", () => Maintain(() => Results.File(store.Backup(),
            "application/octet-stream", $"bot-{botId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db")));
        return app;

        IResult Maintain(Func<IResult> action)
        {
            if (!maintenance.Wait(0)) return Results.Conflict(new { error = "Another maintenance operation is running." });
            try { return action(); }
            finally { maintenance.Release(); }
        }
    }

    private static async Task StreamChanges(HttpContext context, BotJournal? journal)
    {
        var response = context.Response;
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
            context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        var ct = shutdown.Token;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["Cache-Control"] = "no-cache, no-store, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        // One dirty bit per client: a burst of committed writes needs only one
        // fresh view of SQLite, never an unbounded queue of journal contents.
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropWrite
        });
        void Changed() => changes.Writer.TryWrite(true);
        if (journal is not null) journal.Changed += Changed;
        try
        {
            // Subscribe first, then synchronize. Writes during synchronization
            // remain pending. A reconnect always gets a fresh snapshot signal.
            await response.WriteAsync("retry: 2000\n\nevent: change\ndata: {}\n\n", ct);
            await response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (!await changes.Reader.WaitToReadAsync(heartbeat.Token)) break;
                    if (changes.Reader.TryRead(out _))
                    {
                        await response.WriteAsync("event: change\ndata: {}\n\n", ct);
                        await response.Body.FlushAsync(ct);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await response.WriteAsync(": heartbeat\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { }
        finally
        {
            if (journal is not null) journal.Changed -= Changed;
            changes.Writer.TryComplete();
        }
    }

    private static bool SecretEquals(string a, string b) => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

    private static IResult Bad() => Results.BadRequest(new { error = "Invalid dashboard parameters." });
    private static bool ValidHours(int? hours) => hours is null or (>= 1 and <= 2160);
    private static bool ValidOffset(int? offset) => offset is null or (>= 0 and <= 10000000);
    private static bool Short(string? value, int max) => value is null || value.Length <= max;

    private sealed class PollingWorker(Func<CancellationToken, Task> polling, IHostApplicationLifetime lifetime) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await polling(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Telegram worker failed ({ex.GetType().Name}).");
                Environment.ExitCode = 1;
            }
            finally { lifetime.StopApplication(); }
        }
    }
}
