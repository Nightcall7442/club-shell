using ClubShell.Server.Infrastructure;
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
/// </summary>
public sealed class HubLock(NpgsqlDataSource db, ILogger<HubLock> logger, TimeSpan wait = default) : IAsyncDisposable
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    private NpgsqlConnection? _connection;

    public async Task AcquireAsync(CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow;
        var logged = false;
        while (true)
        {
            var connection = await db.OpenConnectionAsync(cancellationToken);
            await using (var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", connection))
            {
                command.Parameters.AddWithValue(AdvisoryLocks.Hub);
                if (await command.ExecuteScalarAsync(cancellationToken) is true)
                {
                    _connection = connection;
                    if (logged)
                    {
                        logger.LogInformation("CSHub lock taken after {Waited}", DateTimeOffset.UtcNow - started);
                    }

                    return;
                }
            }

            await connection.DisposeAsync();
            if (DateTimeOffset.UtcNow - started >= wait)
            {
                logger.LogCritical("Another server instance holds the CSHub lock on this database; this one does not start");
                throw new InvalidOperationException("Another server instance is running against this database (advisory lock CSHub)");
            }

            if (!logged)
            {
                logger.LogWarning("Another server instance holds the CSHub lock (the one being replaced?); waiting up to {Wait} for it", wait);
                logged = true;
            }

            await Task.Delay(Poll, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            // Explicitly: a pooled connection keeps its session locks until the pool reuses it.
            await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", _connection))
            {
                unlock.Parameters.AddWithValue(AdvisoryLocks.Hub);
                await unlock.ExecuteNonQueryAsync();
            }

            await _connection.DisposeAsync();
            _connection = null;
        }
    }
}
