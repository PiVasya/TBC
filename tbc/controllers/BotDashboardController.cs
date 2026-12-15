using System.Globalization;
using System.Text.Encodings.Web;
using Docker.DotNet;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using tbc.Data;
using tbc.Services;

namespace tbc.controllers;

[ApiController]
[Route("bots/{botId:int}")]
public sealed class BotDashboardController(AppDbContext db, DockerResourceIdentity identity, IHttpClientFactory clients) : ControllerBase
{
    [HttpGet("")]
    [HttpGet("{**path}")]
    [HttpPost("{**path}")]
    public async Task Forward(int botId, string? path, CancellationToken cancellationToken)
    {
        path ??= "";
        var method = Request.Method;
        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        if (!BotDashboardRoute.Allows(method, path)) { await Error(404, "Маршрут не найден."); return; }
        if (method == "POST" && (Request.Headers[BotDashboardRoute.OperationHeader].ToString() != "checkpoint" || Request.ContentLength > 0))
        { await Error(400, "Недопустимая операция."); return; }
        if (path.Length == 0 && !Request.Path.Value!.EndsWith('/'))
        { Response.Redirect($"/bots/{botId}/"); return; }
        var bot = await db.BotInstances.AsNoTracking().Where(b => b.Id == botId)
            .Select(b => new { b.ContainerId, b.CreatedAt, b.CurrentImageId, b.Name }).SingleOrDefaultAsync(cancellationToken);
        if (bot is null) { await Error(404, "Бот не найден."); return; }
        var id = bot.ContainerId;
        if (!DockerResourceIdentity.IsFullContainerId(id))
        { await Error(503, "Панель доступна после запуска бота."); return; }
        if (await db.BotInstances.AsNoTracking().CountAsync(b => b.ContainerId == id, cancellationToken) != 1)
        { await Error(503, "Регистрация контейнера неоднозначна."); return; }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                HttpContext.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            timeout.CancelAfter(path == "api/db/backup" ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var dockerUri = Environment.OSVersion.Platform == PlatformID.Win32NT
                ? new Uri("npipe://./pipe/docker_engine") : new Uri("unix:///var/run/docker.sock");
            using var docker = new DockerClientConfiguration(dockerUri).CreateClient();
            var container = await docker.Containers.InspectContainerAsync(id!, ct);
            var labels = container.Config?.Labels;
            if (container.ID != id || container.State?.Running != true || container.Image != bot.CurrentImageId || labels is null ||
                !identity.MatchesOwnedResource(labels, botId) ||
                !labels.TryGetValue(DockerResourceIdentity.VersionLabel, out var version) ||
                !labels.TryGetValue(BotDashboardRoute.InstanceLabel, out var instance) ||
                !BotDashboardRoute.MatchesInstance(botId, version, container.Name, instance) ||
                container.Config?.Env?.Count(e => e == $"TBC_WEB_INSTANCE={instance}") != 1 ||
                container.Mounts is not { } mounts || mounts.Count(m => m.Destination == "/data") != 1 ||
                !mounts.Any(m => m.Destination == "/data" && m.Type == "volume" && m.RW &&
                    m.Name == identity.DataVolumeName(botId, bot.CreatedAt)) ||
                container.NetworkSettings?.Networks is not { } networks ||
                !networks.TryGetValue(identity.NetworkName, out var network))
            { await Error(503, "Панель недоступна. Запустите или пересоберите бота новой версией TBC."); return; }
            var volume = await docker.Volumes.InspectAsync(identity.DataVolumeName(botId, bot.CreatedAt), ct);
            if (volume.Name != identity.DataVolumeName(botId, bot.CreatedAt) || volume.Driver != "local" ||
                volume.Scope != "local" || (volume.Options?.Count ?? 0) != 0 ||
                !identity.MatchesDataVolume(volume.Labels, botId, bot.CreatedAt))
            { await Error(503, "Не подтверждена принадлежность SQLite-тома."); return; }
            var target = BotDashboardRoute.Target(network.IPAddress, method, path, Request.QueryString.Value ?? "");
            if (target is null) { await Error(503, "Внутренний адрес панели недоступен."); return; }
            // Resolve every request. Never cache a target across deployments; never
            // use user-provided hosts or follow redirects. An identity header also
            // rejects a different dashboard if Docker reuses the old IP in a race.
            if (!await db.BotInstances.AsNoTracking().AnyAsync(b => b.Id == botId && b.ContainerId == id && b.CreatedAt == bot.CreatedAt && b.CurrentImageId == bot.CurrentImageId, ct))
            { await Error(503, "Контейнер обновляется. Повторите запрос."); return; }
            using var request = new HttpRequestMessage(new HttpMethod(method), target);
            request.Headers.Add(BotDashboardRoute.InstanceHeader, instance);
            if (method == "POST") request.Headers.Add(BotDashboardRoute.OperationHeader, "checkpoint");
            using var client = clients.CreateClient("BotDashboard");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.Headers.TryGetValues(BotDashboardRoute.InstanceHeader, out var servedBy) ||
                !servedBy.SequenceEqual(new[] { instance }, StringComparer.Ordinal))
            { await Error(503, "Ответ получен не от выбранной версии бота."); return; }
            if ((int)response.StatusCode is >= 300 and < 400)
            { await Error(502, "Недопустимое перенаправление панели."); return; }
            // Fixed endpoints and types, no upstream cookies, redirects or CORS headers.
            var expected = path switch { "" => "text/html", "dashboard.css" => "text/css", "dashboard.js" => "text/javascript",
                "api/db/backup" => "application/octet-stream", "api/live" => "text/event-stream", _ => "application/json" };
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType != expected)
            { await Error(502, "Некорректный ответ панели."); return; }
            if (path == "api/info" && response.IsSuccessStatusCode)
            {
                // The runtime's route identity is confirmed; the editable display
                // name comes from the current central bot record, not its token.
                await Response.WriteAsJsonAsync(new { botId, schemaId = int.Parse(version, CultureInfo.InvariantCulture), name = bot.Name }, ct);
                return;
            }
            Response.StatusCode = (int)response.StatusCode;
            Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "text/plain; charset=utf-8";
            if (path == "api/db/backup" && response.IsSuccessStatusCode)
                Response.Headers["Content-Disposition"] = $"attachment; filename=bot-{botId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db";
            if (path == "api/live" && response.IsSuccessStatusCode)
            {
                // The ordinary request timeout protects only connection/headers.
                // A verified SSE stream is long-lived and is cancelled by the
                // browser disconnect or upstream container shutdown instead.
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                Response.Headers["X-Accel-Buffering"] = "no";
                Response.Headers["Cache-Control"] = "no-cache, no-store, no-transform";
                HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[8192];
                await Response.StartAsync(ct);
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), ct)) != 0)
                {
                    await Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                    await Response.Body.FlushAsync(ct);
                }
            }
            else if (path == "api/live")
                await Error(503, "Поток панели временно недоступен.");
            else await response.Content.CopyToAsync(Response.Body, ct);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            (ex is DockerApiException or HttpRequestException or OperationCanceledException or IOException or InvalidOperationException))
        {
            if (Response.HasStarted) { HttpContext.Abort(); return; }
            await Error(503, "Контейнер панели недоступен. Повторите запрос после запуска или пересборки.");
        }
    }

    private async Task Error(int status, string message)
    {
        if (Request.Path.Value?.EndsWith("/api/live", StringComparison.Ordinal) == true)
        {
            // EventSource treats non-200 responses as fatal. A closed SSE
            // response with retry lets it reconnect after a bot redeployment.
            Response.StatusCode = 200;
            Response.ContentType = "text/event-stream; charset=utf-8";
            Response.Headers["X-Accel-Buffering"] = "no";
            await Response.WriteAsync("retry: 2000\n\nevent: unavailable\ndata: {}\n\n", HttpContext.RequestAborted);
            await Response.Body.FlushAsync(HttpContext.RequestAborted);
            return;
        }
        Response.StatusCode = status;
        if (Request.Path.Value?.TrimEnd('/') == $"/bots/{RouteData.Values["botId"]}")
        {
            Response.ContentType = "text/html; charset=utf-8";
            await Response.WriteAsync("<!doctype html><html lang=ru><meta charset=utf-8><title>TBC</title>" +
                "<h1>Панель бота недоступна</h1><p>" + HtmlEncoder.Default.Encode(message) +
                "</p><p><a href=\"/\">Вернуться к списку ботов</a></p></html>");
        }
        else await Response.WriteAsJsonAsync(new { error = message });
    }
}
