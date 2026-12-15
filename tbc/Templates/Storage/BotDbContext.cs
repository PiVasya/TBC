using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace GeneratedBot.Storage;

// A bot database is deliberately independent of the constructor's AppDbContext.
public sealed class BotDbContext(DbContextOptions<BotDbContext> options) : DbContext(options)
{
    public DbSet<JournalEvent> Events => Set<JournalEvent>();
    public DbSet<RuntimeRun> Runs => Set<RuntimeRun>();
    public DbSet<BotUser> Users => Set<BotUser>();
    public DbSet<BotChat> Chats => Set<BotChat>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<RuntimeRun>().HasKey(r => r.Id);
        model.Entity<RuntimeRun>().HasIndex(r => r.StartedAtUtc);
        model.Entity<BotUser>().HasKey(u => u.Id);
        model.Entity<BotUser>().Property(u => u.Id).ValueGeneratedNever();
        model.Entity<BotChat>().HasKey(c => c.Id);
        model.Entity<BotChat>().Property(c => c.Id).ValueGeneratedNever();
        model.Entity<JournalEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasOne<RuntimeRun>().WithMany().HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.AtUtc);
            e.HasIndex(x => new { x.ChatId, x.AtUtc });
            e.HasIndex(x => new { x.UserId, x.AtUtc });
            e.HasIndex(x => new { x.Kind, x.AtUtc });
            e.HasIndex(x => new { x.SchemaId, x.NodeId, x.AtUtc });
            e.HasIndex(x => x.OperationId);
            e.HasIndex(x => x.UpdateId);
        });
    }
}

public sealed class RuntimeRun
{
    public string Id { get; set; } = null!;
    public int BotId { get; set; }
    public int SchemaId { get; set; }
    public DateTime StartedAtUtc { get; set; }
    public DateTime? StoppedAtUtc { get; set; }
}

public sealed class BotUser
{
    public long Id { get; set; }
    public string? Username { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

public sealed class BotChat
{
    public long Id { get; set; }
    public string? Type { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

// One append-only event stream, with typed searchable columns. Attempts and
// outcomes share OperationId. A missing outcome means the result is unknown.
public sealed class JournalEvent
{
    public long Id { get; set; }
    public string RunId { get; set; } = null!;
    public int SchemaId { get; set; }
    public DateTime AtUtc { get; set; }
    public string Kind { get; set; } = null!;
    public string Outcome { get; set; } = null!;
    public string? OperationId { get; set; }
    public long? ChatId { get; set; }
    public long? UserId { get; set; }
    public int? MessageId { get; set; }
    public int? UpdateId { get; set; }
    public string? NodeId { get; set; }
    public string? NodeType { get; set; }
    public string? Content { get; set; }
    public string? Payload { get; set; }
    public bool? SaveRequested { get; set; }
    public string? ErrorType { get; set; }
    public string? ErrorMessage { get; set; }
}

// Used exclusively by dotnet ef. No Telegram or constructor DB on this path.
public sealed class BotDbContextFactory : IDesignTimeDbContextFactory<BotDbContext>
{
    public BotDbContext CreateDbContext(string[] args) => new(
        new DbContextOptionsBuilder<BotDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
}
