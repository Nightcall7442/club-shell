using System.Text;
using Npgsql;

namespace ClubShell.Server.Infrastructure;

/// <summary>
/// D-121: a statement that could not finish in time — a lock wait past <c>lock_timeout</c> (<c>55P03</c>), a statement past
/// <c>statement_timeout</c> (<c>57014</c>) or the client's command timeout (<see cref="TimeoutException"/> inside an
/// <see cref="NpgsqlException"/>). Nothing was written by it; the caller may repeat the request in a moment.
/// </summary>
public static class DbStall
{
    public static bool IsLockTimeout(Exception? ex) => Chain(ex).Any(e => e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable });

    public static bool IsStatementTimeout(Exception? ex) => Chain(ex).Any(e => e is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled });

    public static bool IsCommandTimeout(Exception? ex) => Chain(ex).Any(e => e is NpgsqlException { InnerException: TimeoutException });

    public static bool Is(Exception? ex) => IsLockTimeout(ex) || IsStatementTimeout(ex) || IsCommandTimeout(ex);

    /// <summary>What kind of stall, for the log: <c>lockTimeout</c>, <c>statementTimeout</c>, <c>commandTimeout</c>.</summary>
    public static string Kind(Exception ex) => IsLockTimeout(ex) ? "lockTimeout" : IsStatementTimeout(ex) ? "statementTimeout" : "commandTimeout";

    private static IEnumerable<Exception> Chain(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            yield return e;
        }
    }
}

/// <summary>
/// D-121: who blocks whom when a statement stalled. On a lock or statement timeout the server logs, at most once per
/// <see cref="Interval"/>, every waiting backend of this database with the backends that block it
/// (<c>pg_blocking_pids</c>: their <c>application_name</c> — which server instance, <see cref="Database.InstanceName"/> —
/// state, transaction age and query) and every transaction open longer than 5 s. Read on its own unpooled connection with
/// a 5 s timeout, so a full pool or a stalled database does not hold it up; never fails the request that triggered it.
/// </summary>
public sealed class DbDiagnostics
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly string _connectionString;
    private readonly ILogger<DbDiagnostics> _logger;
    private long _nextAt;

    public DbDiagnostics(DatabaseOptions options, ILogger<DbDiagnostics> logger, IConfiguration configuration)
    {
        _logger = logger;
        var builder = new NpgsqlConnectionStringBuilder(Database.WithPoolDefaults(configuration.GetConnectionString("Club") ?? "", options))
        {
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 5,
        };
        builder.ApplicationName = (builder.ApplicationName ?? Database.InstanceName) is { Length: <= 58 } name ? name + ":diag" : builder.ApplicationName;
        _connectionString = builder.ConnectionString;
    }

    /// <summary>Logs the blockers in the background, unless that was done less than <see cref="Interval"/> ago.</summary>
    public void Report(string where, Exception cause)
    {
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextAt);
        if (now < next || Interlocked.CompareExchange(ref _nextAt, now + (long)Interval.TotalMilliseconds, next) != next)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var lines = await SnapshotAsync();
                _logger.LogWarning(
                    "Database stall ({Kind}) at {Where}; blocking and long transactions now:\n{Snapshot}",
                    DbStall.Kind(cause), where, lines.Count == 0 ? "(none: the wait was not a lock, or it is over — check the database's CPU, disk and checkpoints)" : string.Join('\n', lines));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Database stall ({Kind}) at {Where}; the blocking queries could not be read: {Error}", DbStall.Kind(cause), where, ex.Message);
            }
        });
    }

    /// <summary>One line per waiting backend and its blocker, then one per transaction open longer than 5 s.</summary>
    public async Task<IReadOnlyList<string>> SnapshotAsync(CancellationToken cancellationToken = default)
    {
        var lines = new List<string>();
        await using var c = new NpgsqlConnection(_connectionString);
        await c.OpenAsync(cancellationToken);
        await using (var blocked = new NpgsqlCommand(
                         """
                         SELECT w.pid, extract(epoch FROM now() - w.query_start)::numeric(10,1), w.application_name, coalesce(w.wait_event_type, '') || ':' || coalesce(w.wait_event, ''),
                                left(regexp_replace(w.query, '\s+', ' ', 'g'), 200),
                                b.pid, b.application_name, coalesce(b.state, ''), extract(epoch FROM now() - b.xact_start)::numeric(10,1),
                                coalesce(b.wait_event_type, '') || ':' || coalesce(b.wait_event, ''), left(regexp_replace(b.query, '\s+', ' ', 'g'), 300)
                         FROM pg_stat_activity w
                         CROSS JOIN LATERAL unnest(pg_blocking_pids(w.pid)) AS bp(pid)
                         JOIN pg_stat_activity b ON b.pid = bp.pid
                         WHERE w.datname = current_database()
                         ORDER BY w.query_start NULLS LAST
                         LIMIT 20
                         """, c))
        await using (var reader = await blocked.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add(new StringBuilder()
                    .Append("waiting pid ").Append(reader.GetInt32(0)).Append(" (").Append(Text(reader, 2)).Append(", ").Append(Text(reader, 1)).Append(" s, ").Append(Text(reader, 3)).Append("): ").Append(Text(reader, 4))
                    .Append(" <- blocked by pid ").Append(reader.GetInt32(5)).Append(" (").Append(Text(reader, 6)).Append(", ").Append(Text(reader, 7)).Append(", transaction ").Append(Text(reader, 8)).Append(" s, ")
                    .Append(Text(reader, 9)).Append("): ").Append(Text(reader, 10))
                    .ToString());
            }
        }

        await using (var open = new NpgsqlCommand(
                         """
                         SELECT pid, application_name, coalesce(state, ''), extract(epoch FROM now() - xact_start)::numeric(10,1),
                                coalesce(wait_event_type, '') || ':' || coalesce(wait_event, ''), left(regexp_replace(query, '\s+', ' ', 'g'), 300)
                         FROM pg_stat_activity
                         WHERE datname = current_database() AND pid <> pg_backend_pid() AND xact_start < now() - interval '5 seconds'
                         ORDER BY xact_start
                         LIMIT 10
                         """, c))
        await using (var reader = await open.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add($"long transaction pid {reader.GetInt32(0)} ({Text(reader, 1)}, {Text(reader, 2)}, {Text(reader, 3)} s, {Text(reader, 4)}): {Text(reader, 5)}");
            }
        }

        return lines;
    }

    private static string Text(NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "";
}
