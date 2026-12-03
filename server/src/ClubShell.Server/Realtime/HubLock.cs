using System.Collections.Concurrent;
using ClubShell.Server.Infrastructure;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Realtime;

/// <summary>
/// Guard against an accidental second instance (DESIGN §6.8, D-20): the connection registry and ack waits live in
/// memory, so two instances would split the PCs between them. <c>Program</c> takes <c>pg_try_advisory_lock(CSHub)</c>
/// on a dedicated connection before migrations and the seeds (a stray instance must not rewrite the enrollment key or
/// the policy of the live one); when another instance holds it the start fails (logged Critical). The connection is
/// held for the process life and released when the host disposes this singleton. Taken with the background workers
/// (<c>Workers:Enabled</c>): test hosts share nothing and run without it.
/// D-118: the lock is waited for up to <paramref name="wait"/> (<c>Realtime:HubLockWaitSec</c>, 90 s in production) before
/// the start fails: on a redeploy the instance being replaced can still hold it for a few seconds while it stops (or until
/// the database notices its connection is gone), and a start that failed at once cost a restart cycle of the platform
/// while every PC of the club was waiting to reconnect.
/// <para>
/// D-121: the lock is also the leadership of the background workers (<see cref="WorkerLock"/>): a worker runs only while
/// this instance holds it. <see cref="Monitor"/> checks the held connection every <see cref="CheckEvery"/>: a connection the
/// network or the database dropped has lost the lock with it — the workers pause at once, the lock is taken again, and if
/// another instance took it meanwhile this one stops (logged Critical, with who holds it): two instances never run the
/// workers or the hub together. Every minute it also looks for another ClubShell server connected to this database
/// (<c>application_name</c> <c>clubshell/…</c>, <see cref="Database.InstanceName"/>) and warns about it — e.g. a second
/// Railway service or environment deploying this repository with the same <c>DATABASE_URL</c>.
/// </para>
/// </summary>
public sealed class HubLock(NpgsqlDataSource db, ILogger<HubLock> logger, TimeSpan wait = default) : IAsyncDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    /// <summary>How often the held connection is checked (D-121).</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan OthersEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OthersRepeat = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _othersLogged = new();
    private NpgsqlConnection? _connection;
    private volatile bool _held;
    private CancellationTokenSource? _stop;
    private Task? _monitor;
    private DateTimeOffset _othersCheckedAt = DateTimeOffset.MinValue;

    /// <summary>What a check of the lock found (<see cref="CheckAsync"/>).</summary>
    public enum State
    {
        /// <summary>Held (still, or taken again after the connection was lost).</summary>
        Held,

        /// <summary>The database cannot be reached: not held now, taken again once it can.</summary>
        Unreachable,

        /// <summary>Another instance holds it: this one must stop.</summary>
        Lost,
    }

    /// <summary>This process takes the lock (<see cref="AcquireAsync"/> was called): its workers run only while it is held.</summary>
    public bool Enabled { get; private set; }

    /// <summary>The lock is held right now (D-121): false while its connection is being replaced.</summary>
    public bool IsHeld => _held;

    /// <summary>The database backend holding the lock (tests terminate it to simulate a dropped connection).</summary>
    public int? BackendPid => _held ? _connection?.ProcessID : null;

    public async Task AcquireAsync(CancellationToken cancellationToken = default)
    {
        Enabled = true;
        var started = DateTimeOffset.UtcNow;
        var logged = false;
        while (true)
        {
            var connection = await db.OpenConnectionAsync(cancellationToken);
            if (await TryTakeAsync(connection, cancellationToken))
            {
                _connection = connection;
                _held = true;
                if (logged)
                {
                    logger.LogInformation("CSHub lock taken after {Waited}", DateTimeOffset.UtcNow - started);
                }

                return;
            }

            var holder = await HolderAsync(connection, AdvisoryLocks.Hub);
            await connection.DisposeAsync();
            if (DateTimeOffset.UtcNow - started >= wait)
            {
                logger.LogCritical(
                    "Another server instance holds the CSHub lock on this database ({Holder}); this one ({Instance}) does not start. Two services or environments must not share one database",
                    holder ?? "unknown", Database.InstanceName);
                throw new InvalidOperationException("Another server instance is running against this database (advisory lock CSHub)");
            }

            if (!logged)
            {
                logger.LogWarning("Another server instance holds the CSHub lock ({Holder}; the one being replaced?); waiting up to {Wait} for it", holder ?? "unknown", wait);
                logged = true;
            }

            await Task.Delay(Poll, cancellationToken);
        }
    }

    /// <summary>
    /// Starts the check loop (D-121): every <see cref="CheckEvery"/> <see cref="CheckAsync"/>; on <see cref="State.Lost"/>
    /// the application stops (the platform restarts it, and the start waits for the lock like any other).
    /// </summary>
    public void Monitor(IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        var token = _stop.Token;
        _monitor = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(CheckEvery, token);
                    if (await CheckAsync(token) == State.Lost)
                    {
                        lifetime.StopApplication();
                        return;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "CSHub lock check failed");
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>One check: the held connection answers, else the lock is taken again; then, once a minute, other instances.</summary>
    public async Task<State> CheckAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await VerifyAsync(cancellationToken);
            if (state == State.Held && DateTimeOffset.UtcNow - _othersCheckedAt >= OthersEvery)
            {
                _othersCheckedAt = DateTimeOffset.UtcNow;
                await WarnAboutOthersAsync(cancellationToken);
            }

            return state;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<State> VerifyAsync(CancellationToken cancellationToken)
    {
        if (_connection is not null)
        {
            try
            {
                await using var ping = new NpgsqlCommand("SELECT 1", _connection) { CommandTimeout = 5 };
                await ping.ExecuteScalarAsync(cancellationToken);
                _held = true;
                return State.Held;
            }
            catch (Exception ex) when (IsAlive(_connection) && ex is NpgsqlException or TimeoutException && !cancellationToken.IsCancellationRequested)
            {
                // Slow, not gone: the session (and the lock) is still there. Dropping it would return it to the pool still
                // holding the lock, and the next try would find "another instance".
                logger.LogWarning("CSHub lock check was slow ({Error}); the connection is still open", ex.Message);
                return State.Held;
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                // The session that held the lock is gone, and the lock with it: nothing may run as the leader now.
                _held = false;
                logger.LogCritical("The connection holding the CSHub lock was lost ({Error}): background workers paused until it is taken again", ex.Message);
                await DropAsync();
            }
        }

        NpgsqlConnection? connection = null;
        try
        {
            connection = await db.OpenConnectionAsync(cancellationToken);
            if (await TryTakeAsync(connection, cancellationToken))
            {
                _connection = connection;
                _held = true;
                logger.LogWarning("CSHub lock taken again: background workers resume");
                return State.Held;
            }

            var holder = await HolderAsync(connection, AdvisoryLocks.Hub);
            await connection.DisposeAsync();
            logger.LogCritical(
                "Another server instance took the CSHub lock while this one ({Instance}) had lost its connection: {Holder}. This instance stops, so that the two never run the hub and the workers together",
                Database.InstanceName, holder ?? "unknown");
            return State.Lost;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }

            logger.LogWarning("CSHub lock not held: the database cannot be reached ({Error}); trying again in {Every}", ex.Message, CheckEvery);
            return State.Unreachable;
        }
    }

    private async Task WarnAboutOthersAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
        {
            return;
        }

        var mine = new NpgsqlConnectionStringBuilder(db.ConnectionString).ApplicationName ?? Database.InstanceName;
        try
        {
            var others = await _connection.QueryAsync<(string App, string From, DateTime Since, long Connections)>(new CommandDefinition(
                """
                SELECT application_name, coalesce(host(client_addr), 'local'), min(backend_start) AT TIME ZONE 'UTC', count(*)
                FROM pg_stat_activity
                WHERE datname = current_database() AND application_name LIKE 'clubshell/%'
                  AND application_name <> @mine AND application_name NOT LIKE @minePrefix
                GROUP BY 1, 2
                """,
                new { mine, minePrefix = mine + ":%" }, commandTimeout: 5, cancellationToken: cancellationToken));
            var now = DateTimeOffset.UtcNow;
            foreach (var other in others)
            {
                if (_othersLogged.TryGetValue(other.App, out var at) && now - at < OthersRepeat)
                {
                    continue;
                }

                _othersLogged[other.App] = now;
                logger.LogWarning(
                    "A second ClubShell server is connected to this database: {Other} from {From} ({Connections} connections since {Since:u} UTC). This instance ({Instance}) holds CSHub and alone runs the hub and the background workers; the other one waits for the lock and does not start. Two Railway services or environments must not share one DATABASE_URL",
                    other.App, other.From, other.Connections, other.Since, Database.InstanceName);
            }
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            logger.LogDebug(ex, "Other server instances could not be listed");
        }
    }

    /// <summary>The connection is open and not broken: its session, and the session's advisory locks, are still there.</summary>
    internal static bool IsAlive(NpgsqlConnection connection) =>
        connection.FullState.HasFlag(System.Data.ConnectionState.Open) && !connection.FullState.HasFlag(System.Data.ConnectionState.Broken);

    private static async Task<bool> TryTakeAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection);
        command.Parameters.AddWithValue(AdvisoryLocks.Hub);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Who holds the session advisory lock <paramref name="key"/>: <c>application_name from address, pid, since</c>; null
    /// when nobody does or it cannot be read (D-121).
    /// </summary>
    public static async Task<string?> HolderAsync(NpgsqlConnection c, long key)
    {
        try
        {
            return await c.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
                """
                SELECT coalesce(nullif(a.application_name, ''), '(no application name: a server before 1.0.34?)') || ' from ' || coalesce(host(a.client_addr), 'local')
                       || ', pid ' || a.pid || ', connected ' || to_char(a.backend_start AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS') || ' UTC'
                FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                WHERE l.locktype = 'advisory' AND l.granted AND l.objsubid = 1 AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
                  AND l.classid::bigint = @hi AND l.objid::bigint = @lo
                LIMIT 1
                """,
                new { hi = (key >> 32) & 0xFFFFFFFFL, lo = key & 0xFFFFFFFFL }, commandTimeout: 5));
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            return null;
        }
    }

    private async Task DropAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop is not null)
        {
            await _stop.CancelAsync();
            if (_monitor is not null)
            {
                await _monitor;
            }

            _stop.Dispose();
            _stop = null;
        }

        await _gate.WaitAsync();
        try
        {
            if (_connection is not null)
            {
                _held = false;
                try
                {
                    // Explicitly: a pooled connection keeps its session locks until the pool reuses it.
                    await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", _connection);
                    unlock.Parameters.AddWithValue(AdvisoryLocks.Hub);
                    await unlock.ExecuteNonQueryAsync();
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                    logger.LogDebug(ex, "CSHub unlock failed (the connection is gone, and the lock with it)");
                }

                await DropAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
