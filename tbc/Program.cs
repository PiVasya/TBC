using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.SpaServices.ReactDevelopmentServer;
using Microsoft.EntityFrameworkCore;
using tbc.Data;
using tbc.Services;
using tbc.Services.Exports;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
Console.WriteLine("Запуск...");
// 1) Регистрируем сервис компрессии и исключаем из него text/html
builder.Services.AddResponseCompression(options =>
{
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes
            .Except(new[] { "text/html" });
    options.EnableForHttps = true;
});

// 2) Добавляем DbContext
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));

// 3) Контроллеры и ваши сервисы
builder.Services.AddControllers();
builder.Services.AddHttpClient("BotDashboard", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.Zero
    });
builder.Services.AddSingleton<LiveEvents>();
builder.Services.AddSingleton<ExportQueue>();
builder.Services.AddHostedService<ExportQueue>(services => services.GetRequiredService<ExportQueue>());
builder.Services.AddScoped<OperationTrace>();
builder.Services.AddHostedService<DockerEventsWorker>();
builder.Services.AddSingleton<DockerResourceIdentity>();
builder.Services.AddSingleton<PostgresBotOperationGate>();
builder.Services.AddSingleton<IBotOperationGate>(services => services.GetRequiredService<PostgresBotOperationGate>());
builder.Services.AddSingleton<BuildWakeSignal>();
builder.Services.AddHostedService<PostgresQueueListener>();
builder.Services.AddScoped<IDockerBotBuilder, DockerBotBuilder>();
builder.Services.AddScoped<IContainerService, ContainerService>();
builder.Services.AddScoped<BotService>();
builder.Services.AddScoped<IBotService>(services => services.GetRequiredService<BotService>());
builder.Services.AddScoped<BotBuildQueue>();
builder.Services.AddScoped<BotBuildSubmission>();
builder.Services.AddScoped<Func<BotService>>(services => () => services.GetRequiredService<BotService>());
builder.Services.AddScoped<BotBuildJobRunner>();
builder.Services.AddHostedService<BotBuildWorker>();

builder.WebHost.UseUrls("http://0.0.0.0:80");

// 4) SPA
builder.Services.AddSpaStaticFiles(options =>
{
    options.RootPath = "clientapp/build";
});

var app = builder.Build();

// ——— Здесь, сразу после Build(), но до любых middleware, применяем миграции ———
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

    // 1) Ждём готовности БД (на случай когда контейнеры стартуют параллельно)
    var maxAttempts = 30;
    for (int attempt = 1; attempt <= maxAttempts; attempt++)
    {
        try
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.CloseConnectionAsync();
            break;
        }
        catch (NpgsqlException)
        {
            if (attempt == maxAttempts) throw;
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }

    // 2) Берём advisory-lock, чтобы миграцию выполняла только ОДНА реплика
    //    Число (ключ) выбери любое фиксированное для проекта.
    var lockKey = 8142142L;
    await db.Database.OpenConnectionAsync();
    try
    {
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_lock({lockKey});");
        await db.Database.MigrateAsync();
    }
    finally
    {
        try { await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_unlock({lockKey});"); } catch { /* ignore */ }
        await db.Database.CloseConnectionAsync();
    }

    // 3) (опционально) сидирование справочников
    // await Seed.EnsureAsync(db);
}
// ——————————————————————————————————————————————————————————————————————————————

app.UseStaticFiles();
app.UseSpaStaticFiles();

app.UseRouting();

app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (InvalidBuildRequestException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (BotOperationBusyException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});

// (Если нужен) app.UseCors();

app.MapGet("/api/live", (HttpContext context, LiveEvents live) => live.StreamAsync(context));
app.MapControllers();

Console.WriteLine("Запуск завершён");
app.Run();
