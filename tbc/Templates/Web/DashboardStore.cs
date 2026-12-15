using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace GeneratedBot.Web;

// The journal remains the only writer of business data. The dashboard reads
// snapshots on separate SQLite connections and offers non-destructive maintenance.
internal sealed class DashboardStore(string path)
{
    private const string Incoming = "Kind = 'IncomingMessage' AND Outcome = 'Observed'";
    private const string Outgoing = "Kind IN ('MessageSend','AdminNotification') AND Outcome = 'Succeeded'";
    private const string IncomingUpdate = "Kind IN ('IncomingMessage','IncomingUpdate') AND Outcome = 'Observed'";
    private const int PageSize = 50;
    private static readonly Dictionary<string, string> Tables = new(StringComparer.Ordinal)
    {
        ["Events"] = "Id, RunId, SchemaId, AtUtc, Kind, Outcome, OperationId, ChatId, UserId, MessageId, UpdateId, NodeId, NodeType, substr(Content,1,1000) AS Content, substr(Payload,1,2000) AS Payload, SaveRequested, ErrorType, substr(ErrorMessage,1,1000) AS ErrorMessage",
        ["Users"] = "Id, Username, FirstName, LastName, FirstSeenUtc, LastSeenUtc",
        ["Chats"] = "Id, Type, FirstSeenUtc, LastSeenUtc",
        ["Runs"] = "Id, BotId, SchemaId, StartedAtUtc, StoppedAtUtc",
        ["__EFMigrationsHistory"] = "MigrationId, ProductVersion"
    };

    private SqliteConnection Open(bool write = false, string? file = null)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file ?? path, Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            ForeignKeys = true, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private static List<Dictionary<string, object?>> Query(SqliteConnection connection, string sql,
        SqliteTransaction? transaction = null, params (string Key, object? Value)[] args)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = transaction;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var result = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            result.Add(row);
        }
        return result;
    }

    private static long Number(Dictionary<string, object?> row, string key) => Convert.ToInt64(row[key]);
    private static (DateTime Start, DateTime End) Window(int hours, DateTime? now = null)
    {
        if (hours is < 1 or > 2160) throw new ArgumentOutOfRangeException(nameof(hours));
        // A whole-second exclusive upper bound also covers the current second.
        var end = DateTimeOffset.FromUnixTimeSeconds(new DateTimeOffset(now ?? DateTime.UtcNow).ToUnixTimeSeconds() + 1).UtcDateTime;
        return (end.AddHours(-hours), end);
    }

    internal object Overview(int hours, DateTime? now = null)
    {
        var (start, end) = Window(hours, now);
        var duration = hours * 3600;
        var step = new[] { 300, 900, 1800, 3600, 7200, 21600, 43200, 86400, 172800, 259200 }
            .First(x => Math.Ceiling((double)duration / x) <= 48);
        var buckets = (duration + step - 1) / step;
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: true);
        var totals = Query(connection, $"""
            SELECT count(CASE WHEN {Incoming} THEN 1 END) AS incoming,
                   count(CASE WHEN {Outgoing} THEN 1 END) AS outgoing,
                   count(DISTINCT CASE WHEN {IncomingUpdate} THEN UserId END) AS uniqueUsers,
                   count(DISTINCT CASE WHEN {IncomingUpdate} THEN ChatId END) AS activeChats,
                   count(CASE WHEN Kind='ButtonPressed' THEN 1 END) AS buttons,
                   count(CASE WHEN Kind='QuestionAnswer' THEN 1 END) AS answers,
                   count(CASE WHEN Outcome='Failed' THEN 1 END) AS failures,
                   count(*) AS events,
                   (SELECT count(*) FROM Users) AS totalUsers,
                   (SELECT count(*) FROM Chats) AS totalChats,
                   (SELECT count(*) FROM Users WHERE FirstSeenUtc >= $start AND FirstSeenUtc < $end) AS newUsers
              FROM Events WHERE AtUtc >= $start AND AtUtc < $end
            """, tx, ("$start", start), ("$end", end)).Single();
        totals["messages"] = Number(totals, "incoming") + Number(totals, "outgoing");
        var grouped = Query(connection, $"""
            SELECT (CAST(strftime('%s', substr(AtUtc,1,19)) AS INTEGER) - $unix) / $step AS bucket,
                   count(CASE WHEN {Incoming} THEN 1 END) AS incoming,
                   count(CASE WHEN {Outgoing} THEN 1 END) AS outgoing
              FROM Events WHERE AtUtc >= $start AND AtUtc < $end
              GROUP BY bucket ORDER BY bucket
            """, tx, ("$start", start), ("$end", end), ("$unix", new DateTimeOffset(start).ToUnixTimeSeconds()), ("$step", step))
            .Where(r => r["bucket"] is not null).ToDictionary(r => (int)Number(r, "bucket"));
        var series = Enumerable.Range(0, buckets).Select(i =>
        {
            grouped.TryGetValue(i, out var row);
            return new { startUtc = start.AddSeconds(i * step), endUtc = start.AddSeconds(Math.Min(duration, (i + 1) * step)),
                incoming = row is null ? 0L : Number(row, "incoming"), outgoing = row is null ? 0L : Number(row, "outgoing") };
        }).ToArray();
        var activity = Query(connection, """
            SELECT Kind AS kind, count(*) AS count FROM Events
             WHERE AtUtc >= $start AND AtUtc < $end GROUP BY Kind ORDER BY count DESC, Kind LIMIT 8
            """, tx, ("$start", start), ("$end", end));
        var recent = Query(connection, """
            SELECT Id AS id, AtUtc AS atUtc, Kind AS kind, Outcome AS outcome, ChatId AS chatId,
                   UserId AS userId, substr(Content,1,240) AS content, substr(ErrorMessage,1,240) AS errorMessage
              FROM Events WHERE AtUtc >= $start AND AtUtc < $end ORDER BY Id DESC LIMIT 8
            """, tx, ("$start", start), ("$end", end));
        tx.Commit();
        return new { startUtc = start, endUtc = end, hours, bucketSeconds = step, totals, series, activity, recent };
    }

    internal object Events(int hours, long before, string kind, string outcome, string search)
    {
        var (start, end) = Window(hours);
        using var connection = Open();
        var rows = Query(connection, """
            SELECT Id AS id, AtUtc AS atUtc, Kind AS kind, Outcome AS outcome, ChatId AS chatId,
                   UserId AS userId, SchemaId AS schemaId, NodeId AS nodeId, substr(Content,1,500) AS content,
                   substr(ErrorMessage,1,500) AS errorMessage
              FROM Events WHERE AtUtc >= $start AND AtUtc < $end AND ($before=0 OR Id < $before)
               AND ($kind='' OR Kind=$kind) AND ($outcome='' OR Outcome=$outcome)
               AND ($search='' OR instr(lower(coalesce(Content,'')),lower($search))>0
                OR instr(lower(coalesce(ErrorMessage,'')),lower($search))>0
                OR CAST(ChatId AS TEXT)=$search OR CAST(UserId AS TEXT)=$search)
             ORDER BY Id DESC LIMIT 51
            """, null, ("$start", start), ("$end", end), ("$before", before), ("$kind", kind), ("$outcome", outcome), ("$search", search));
        long? next = rows.Count > PageSize ? Number(rows[PageSize - 1], "id") : null;
        return new { startUtc = start, endUtc = end, rows = rows.Take(PageSize).ToArray(), nextBefore = next };
    }

    internal object? Event(long id)
    {
        using var connection = Open();
        // Bound very large Telegram payloads. Complete data remains in the SQLite backup.
        return Query(connection, """
            SELECT Id, RunId, SchemaId, AtUtc, Kind, Outcome, OperationId, ChatId, UserId, MessageId, UpdateId,
                   NodeId, NodeType, substr(Content,1,16000) AS Content, substr(Payload,1,64000) AS Payload,
                   SaveRequested, ErrorType, substr(ErrorMessage,1,16000) AS ErrorMessage,
                   length(Content) AS ContentLength, length(Payload) AS PayloadLength
              FROM Events WHERE Id=$id
            """, null, ("$id", id)).SingleOrDefault();
    }

    internal object Users(int offset, string search)
    {
        using var connection = Open();
        var rows = Query(connection, """
            SELECT Id AS id, substr(Username,1,200) AS username, substr(FirstName,1,200) AS firstName,
                   substr(LastName,1,200) AS lastName, FirstSeenUtc AS firstSeenUtc, LastSeenUtc AS lastSeenUtc
              FROM Users WHERE $search='' OR CAST(Id AS TEXT)=$search
               OR instr(lower(coalesce(Username,'')),lower($search))>0
               OR instr(lower(coalesce(FirstName,'')),lower($search))>0
               OR instr(lower(coalesce(LastName,'')),lower($search))>0
             ORDER BY LastSeenUtc DESC, Id DESC LIMIT 51 OFFSET $offset
            """, null, ("$search", search), ("$offset", offset));
        return new { rows = rows.Take(PageSize).ToArray(), hasMore = rows.Count > PageSize, offset };
    }

    internal object Database()
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: true);
        var tables = Tables.Keys.Select(name => new
        {
            name, rows = Number(Query(connection, $"SELECT count(*) AS count FROM \"{name}\"", tx).Single(), "count")
        }).ToArray();
        var pageSize = Number(Query(connection, "PRAGMA page_size", tx).Single(), "page_size");
        var pageCount = Number(Query(connection, "PRAGMA page_count", tx).Single(), "page_count");
        var freePages = Number(Query(connection, "PRAGMA freelist_count", tx).Single(), "freelist_count");
        var mode = Query(connection, "PRAGMA journal_mode", tx).Single()["journal_mode"];
        var migrations = Query(connection, "SELECT MigrationId AS id, ProductVersion AS version FROM __EFMigrationsHistory ORDER BY MigrationId", tx);
        tx.Commit();
        long Size(string file) { try { return new FileInfo(file).Length; } catch (FileNotFoundException) { return 0; } }
        return new { databaseBytes = Size(path), walBytes = Size(path + "-wal"), shmBytes = Size(path + "-shm"),
            pageSize, pageCount, freePages, journalMode = mode, tables, migrations, sqliteVersion = connection.ServerVersion };
    }

    internal object Rows(string table, int offset)
    {
        if (!Tables.TryGetValue(table, out var columns)) throw new ArgumentException("Unknown table.", nameof(table));
        var order = table switch { "Runs" => "StartedAtUtc DESC, Id DESC", "__EFMigrationsHistory" => "MigrationId DESC", _ => "Id DESC" };
        using var connection = Open();
        // Only fixed table/column/order names from the allowlist above enter SQL.
        var rows = Query(connection, $"SELECT {columns} FROM \"{table}\" ORDER BY {order} LIMIT 51 OFFSET $offset", null, ("$offset", offset));
        return new { table, offset, rows = rows.Take(PageSize).ToArray(), hasMore = rows.Count > PageSize };
    }

    internal object Integrity()
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction(deferred: true);
        var checks = Query(connection, "PRAGMA quick_check(10)", tx).Select(r => r.Values.Single()?.ToString()).ToArray();
        var foreignKeys = Query(connection, "SELECT * FROM pragma_foreign_key_check LIMIT 10", tx);
        tx.Commit();
        return new { ok = checks.Length == 1 && checks[0] == "ok" && foreignKeys.Count == 0, checks, foreignKeys };
    }

    internal object Checkpoint()
    {
        using var connection = Open(write: true);
        var row = Query(connection, "PRAGMA wal_checkpoint(PASSIVE)").Single();
        return new { busy = Number(row, "busy"), logPages = Number(row, "log"), checkpointedPages = Number(row, "checkpointed") };
    }

    internal FileStream Backup()
    {
        // The SQLite online-backup API includes committed WAL data. Copying just
        // bot.db while polling is running could silently lose recent events.
        var file = Path.GetTempFileName();
        try
        {
            using (var source = Open())
            using (var destination = Open(write: true, file: file))
            {
                source.BackupDatabase(destination);
                var mode = Query(destination, "PRAGMA journal_mode=DELETE").Single()["journal_mode"]?.ToString();
                if (!string.Equals(mode, "delete", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Backup is not a standalone database.");
            }
            return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        }
        catch { File.Delete(file); throw; }
    }
}
