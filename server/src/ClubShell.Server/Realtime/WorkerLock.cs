using Npgsql;

namespace ClubShell.Server.Realtime;

/// <summary>
/// A background worker's own advisory lock (DESIGN §8: <c>CSSess</c>, <c>CSClub</c>, …), held on a dedicated connection, and
/// the leadership it depends on (D-121). <see cref="HoldAsync"/> before each pass: false — skip the pass. A worker runs only
/// while this instance holds <see cref="HubLock"/> (when the process takes it at all, <see cref="HubLock.Enabled"/>), and only
/// with its own lock, taken with <c>pg_try_advisory_lock</c>: a worker of another instance that holds it is waited for pass
/// by pass, never in a blocking <c>pg_advisory_lock</c> (which the statement timeout would cancel, stopping the host). The
/// held connection is checked every <see cref="VerifyEvery"/>: one the network dropped has lost the lock, which is then taken
/// again.
/// </summary>
public sealed class WorkerLock(NpgsqlDataSource db, HubLock leader, long key, string name, ILogger logger) : IAsyncDisposable
{
    public static readonly TimeSpan VerifyEvery = TimeSpan.FromSeconds(30);

    private NpgsqlConnection? _held;
    private long _verifiedAt;
    private bool _waiting;

    public bool IsHeld => _held is not null;

    public async Task<bool> HoldAsync(CancellationToken cancellationToken = default)
    {
        if (leader.Enabled && !leader.IsHeld)
        {
            if (_held is not null)
            {
                logger.LogWarning("{Worker} paused: this instance does not hold the CSHub lock", name);
                await ReleaseAsync();
            }

            return false;
        }

        if (_held is not null)
        {
            if (Environment.TickCount64 - _verifiedAt < VerifyEvery.TotalMilliseconds)
            {
                return true;
            }

            try
            {
                await using var ping = new NpgsqlCommand("SELECT 1", _held) { CommandTimeout = 5 };
                await ping.ExecuteScalarAsync(cancellationToken);
                _verifiedAt = Environment.TickCount64;
                return true;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
            {
                if (HubLock.IsAlive(_held))
                {
                    // Slow, not gone: the lock is still held (a pooled connection would carry it back to the pool).
                    return true;
                }

                logger.LogWarning("{Worker}: the connection holding its lock was lost ({Error}); taking it again", name, ex.Message);
                await _held.DisposeAsync();
                _held = null;
            }
        }

        NpgsqlConnection? connection = null;
        try
        {
            connection = await db.OpenConnectionAsync(cancellationToken);
            await using (var take = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection))
            {
                take.Parameters.AddWithValue(key);
                if (await take.ExecuteScalarAsync(cancellationToken) is true)
                {
                    _held = connection;
                    connection = null;
                    _verifiedAt = Environment.TickCount64;
                    if (_waiting)
                    {
                        logger.LogInformation("{Worker}: its lock is taken, the worker runs", name);
                        _waiting = false;
                    }

                    return true;
                }
            }

            if (!_waiting)
            {
                logger.LogWarning("{Worker}: its lock is held by another connection ({Holder}); this instance waits for it", name,
                    await HubLock.HolderAsync(connection, key) ?? "unknown");
                _waiting = true;
            }

            return false;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "{Worker}: its lock could not be taken", name);
            return false;
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }

    private async Task ReleaseAsync()
    {
        if (_held is null)
        {
            return;
        }

        try
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", _held) { CommandTimeout = 5 };
            unlock.Parameters.AddWithValue(key);
            await unlock.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            logger.LogDebug(ex, "{Worker}: unlock failed (the connection is gone, and the lock with it)", name);
        }

        await _held.DisposeAsync();
        _held = null;
    }

    public ValueTask DisposeAsync() => new(ReleaseAsync());
}

/// <summary>Makes the <see cref="WorkerLock"/> of a worker (D-121).</summary>
public sealed class WorkerLocks(NpgsqlDataSource db, HubLock leader, ILoggerFactory logs)
{
    public WorkerLock For(long key, string name) => new(db, leader, key, name, logs.CreateLogger("ClubShell.Server.Workers"));
}
