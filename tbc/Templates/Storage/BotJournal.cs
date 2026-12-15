using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GeneratedBot.Storage;

// This is synchronous by design: SQLite does not provide asynchronous I/O.
// A short critical section serializes writes from polling and delayed deletes.
// Each call uses a separate context and commits before returning.
public sealed class BotJournal : IDisposable
{
    private readonly object _writeLock = new();
    private readonly DbContextOptions<BotDbContext> _options;
    private readonly string _secret;
    private bool _disposed;
    public string RunId { get; } = Guid.NewGuid().ToString("N");
    public int SchemaId { get; }
    // Notification only after the SQLite transaction has committed.
    public event Action? Changed;

    public BotJournal(string path, int botId, int schemaId, string secret)
    {
        if (botId <= 0 || schemaId <= 0) throw new ArgumentOutOfRangeException(nameof(botId));
        _secret = secret;
        SchemaId = schemaId;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path), ForeignKeys = true,
            DefaultTimeout = 30, Pooling = false
        }.ToString();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _options = new DbContextOptionsBuilder<BotDbContext>().UseSqlite(connectionString).Options;
        using var db = new BotDbContext(_options);
        // Do not create an empty DB without a real, CLI-generated migration.
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        if (known.Count == 0) throw new InvalidOperationException("Bot storage migrations are missing.");
        // Never start an older image on a newer, unrecognized storage schema.
        // Forward-only upgrades must remain compatible with retained images or
        // be planned separately; the initial patch only defines schema v1.
        if (db.Database.GetAppliedMigrations().Any(m => !known.Contains(m)))
            throw new InvalidOperationException("Bot storage has a newer or unknown migration.");
        db.Database.Migrate();
        db.Database.OpenConnection();
        using (var command = db.Database.GetDbConnection().CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode=WAL;";
            if (!string.Equals(command.ExecuteScalar()?.ToString(), "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Could not enable SQLite WAL mode.");
        }
        db.Database.CloseConnection();
        // Refuse to adopt a different bot's database, even if a mount is wrong.
        if (db.Runs.Any(r => r.BotId != botId))
            throw new InvalidOperationException("SQLite belongs to another bot.");
        db.Runs.Add(new RuntimeRun { Id = RunId, BotId = botId, SchemaId = schemaId, StartedAtUtc = DateTime.UtcNow });
        db.Events.Add(NewEvent("RuntimeStarted", "Succeeded"));
        db.SaveChanges();
    }

    public JournalEvent NewEvent(string kind, string outcome = "Observed", string? operationId = null,
        long? chatId = null, long? userId = null, int? messageId = null, int? updateId = null,
        string? nodeId = null, string? nodeType = null, string? content = null, string? payload = null,
        bool? saveRequested = null, Exception? error = null) => new()
    {
        RunId = RunId, SchemaId = SchemaId, AtUtc = DateTime.UtcNow,
        Kind = kind, Outcome = outcome, OperationId = operationId, ChatId = chatId, UserId = userId,
        MessageId = messageId, UpdateId = updateId, NodeId = nodeId, NodeType = nodeType,
        Content = Redact(content), Payload = Redact(payload), SaveRequested = saveRequested,
        ErrorType = error?.GetType().Name, ErrorMessage = Redact(error?.Message)
    };

    public void Write(JournalEvent entry, BotUser? user = null, BotChat? chat = null)
    {
        lock (_writeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var db = new BotDbContext(_options);
            // Profiles and the corresponding incoming event commit atomically.
            if (user is not null)
            {
                var previous = db.Users.Find(user.Id);
                if (previous is null) db.Users.Add(user);
                else
                {
                    previous.Username = Redact(user.Username);
                    previous.FirstName = Redact(user.FirstName);
                    previous.LastName = Redact(user.LastName);
                    previous.LastSeenUtc = user.LastSeenUtc;
                }
                user.Username = Redact(user.Username);
                user.FirstName = Redact(user.FirstName);
                user.LastName = Redact(user.LastName);
            }
            if (chat is not null)
            {
                var previous = db.Chats.Find(chat.Id);
                if (previous is null) db.Chats.Add(chat);
                else { previous.Type = chat.Type; previous.LastSeenUtc = chat.LastSeenUtc; }
            }
            // NewEvent assigns the runtime identity and redacts secrets. Ensure
            // callers cannot accidentally persist events for another run.
            entry.RunId = RunId;
            entry.SchemaId = SchemaId;
            db.Events.Add(entry);
            db.SaveChanges();
            Changed?.Invoke();
        }
    }

    private string? Redact(string? value) => value is null || string.IsNullOrEmpty(_secret)
        ? value : value.Replace(_secret, "[REDACTED]", StringComparison.Ordinal);

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed) return;
            using var db = new BotDbContext(_options);
            var run = db.Runs.Single(r => r.Id == RunId);
            run.StoppedAtUtc = DateTime.UtcNow;
            db.Events.Add(NewEvent("RuntimeStopped", "Succeeded"));
            db.SaveChanges();
            _disposed = true;
            Changed?.Invoke();
        }
    }
}
