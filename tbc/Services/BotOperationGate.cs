using Npgsql;

namespace tbc.Services;

public interface IBotOperationGate
{
    Task<IAsyncDisposable> AcquireAsync(int botId);
}

public sealed class BotOperationBusyException(int botId)
    : Exception($"Another Docker operation is in progress for bot {botId}.") { }

// A session-level advisory lock coordinates requests across API replicas.
// A separate non-pooled connection owns the lock for the entire Docker operation.
public sealed class PostgresBotOperationGate(IConfiguration configuration) : IBotOperationGate
{
    private const int LockNamespace = 1413628721;

    public Task<IAsyncDisposable> AcquireAsync(int botId) => AcquireCoreAsync(botId, false, CancellationToken.None);

    // Workers may wait for a busy gate without repeatedly querying PostgreSQL.
    // HTTP mutations still fail fast via pg_try_advisory_lock.
    public async Task WaitForAvailabilityAsync(int botId, CancellationToken cancellationToken)
    {
        await using var lease = await AcquireCoreAsync(botId, true, cancellationToken);
    }

    private async Task<IAsyncDisposable> AcquireCoreAsync(int botId, bool wait, CancellationToken cancellationToken)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(
            configuration.GetConnectionString("Default")
                ?? throw new InvalidOperationException("Default connection string is missing."))
        {
            Pooling = false,
            Multiplexing = false
        };
        var connection = new NpgsqlConnection(connectionString.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                wait ? "SELECT pg_advisory_lock(@ns, @bot)" : "SELECT pg_try_advisory_lock(@ns, @bot)", connection);
            command.Parameters.AddWithValue("ns", LockNamespace);
            command.Parameters.AddWithValue("bot", botId);
            if (wait)
            {
                command.CommandTimeout = 0;
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            else if (await command.ExecuteScalarAsync(cancellationToken) is not true)
                throw new BotOperationBusyException(botId);
            // Closing the dedicated session releases the advisory lock.
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
