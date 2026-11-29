using ClubShell.Server.Auth;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Infrastructure;

/// <summary><c>Maintenance:*</c> retention (DESIGN §8).</summary>
public sealed class MaintenanceOptions
{
    /// <summary>Idempotency keys older than this are forgotten (§7.1).</summary>
    public int IdempotencyTtlHours { get; set; } = 24;

    /// <summary><c>pc_metrics</c>: a week of health baseline plus a day.</summary>
    public int MetricsRetentionDays { get; set; } = 8;

    public int TelemetryEventsRetentionDays { get; set; } = 30;

    /// <summary>Delivered or given-up webhook deliveries and automation firings.</summary>
    public int OutboxRetentionDays { get; set; } = 30;
}

/// <summary>
/// Housekeeping (DESIGN §8), every 10 minutes under <c>pg_advisory_lock(CSMant)</c>: expired idempotency keys, old
/// metrics and telemetry events, expired or revoked tokens (agent refresh, player, staff, QR), finished webhook
/// deliveries and old automation firings, admin calls left open for 12 h (resolved by «auto») and older than the telemetry
/// retention (deleted), wrong staff PINs past every limit's window and browsers no longer trusted (D-76); once a day the ledger check — every wallet's cached balance against the sum of
/// its ledger rows (§4.3), an error in the log for each mismatch (the balance is never "fixed": corrections are
/// <c>adjustment</c> rows); hourly the old release folders of the update storage (D-122, <see cref="Updates.ReleaseStorageCleanup"/>).
/// Tests call <see cref="RunOnceAsync"/>.
/// </summary>
public sealed class MaintenanceWorker(
    NpgsqlDataSource db, MaintenanceOptions options, AuthOptions auth, TimeProvider clock, Realtime.WorkerLocks locks, ILogger<MaintenanceWorker> logger,
    Updates.ReleaseStorageCleanup? releaseStorage = null)
    : BackgroundService
{
    public static readonly long LockKey = AdvisoryLocks.Key("CSMant");

    private DateTimeOffset _nextLedgerCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _nextReleasePrune = DateTimeOffset.MinValue;

    /// <summary>One pass; returns the wallets whose balance does not match the ledger (checked at most once a day).</summary>
    public async Task<IReadOnlyList<Guid>> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync(cancellationToken);
        var args = new
            {
                now,

                // An admin call nobody answered in 12 h is closed (D-63); its row goes with the telemetry events.
                calls = now - TimeSpan.FromHours(12),

                // A day past expiry: until then the agent still gets "expired" rather than "invalid" for a token it holds.
                tokens = now - TimeSpan.FromDays(1),
                keys = now - TimeSpan.FromHours(options.IdempotencyTtlHours),
                metrics = now - TimeSpan.FromDays(options.MetricsRetentionDays),
                events = now - TimeSpan.FromDays(options.TelemetryEventsRetentionDays),
                outbox = now - TimeSpan.FromDays(options.OutboxRetentionDays),

                // D-107: a birthday gift is once per birthday year, so its firing outlives the year it guards.
                birthdays = now - TimeSpan.FromDays(400),
                pinFailures = now - TimeSpan.FromSeconds(Math.Max(auth.PinWindowSec, auth.PinClubWindowSec)),
                devices = now - TimeSpan.FromDays(auth.PinDeviceTrustDays),
            };

        // D-121: each table on its own and in batches of BatchRows, each batch its own short statement (the session defaults:
        // lock_timeout 5 s, statement_timeout 25 s) — no transaction spans the pass (one multi-statement command was one
        // implicit transaction over all of them), and a table whose batch fails is left to the next pass.
        var removed = 0;
        foreach (var (table, condition) in Retention)
        {
            removed += await DeleteAsync(c, table, condition, args, cancellationToken);
        }

        await TryAsync(c, "admin_calls", "UPDATE admin_calls SET status = 'resolved', resolved_at = @now, resolved_by_name = 'auto' WHERE status <> 'resolved' AND received_at < @calls", args, cancellationToken);
        logger.LogDebug("Maintenance removed {Rows} rows", removed);

        // D-122: old release folders of the update storage, hourly (a read of the PCs' versions and a walk of the folders).
        if (releaseStorage is not null && now >= _nextReleasePrune)
        {
            _nextReleasePrune = now + TimeSpan.FromHours(1);
            try
            {
                await releaseStorage.RunAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                logger.LogWarning("Update storage cleanup skipped this pass: {Error}", ex.Message);
            }
        }

        if (now < _nextLedgerCheck)
        {
            return [];
        }

        _nextLedgerCheck = now + TimeSpan.FromDays(1);

        // A read of every ledger row: more than the statement timeout of a request may allow, and it blocks nobody.
        await using var check = await c.BeginTransactionAsync(cancellationToken);
        await c.ExecuteAsync("SET LOCAL statement_timeout = '10min'", transaction: check);
        var broken = (await c.QueryAsync<(Guid UserId, long Balance, long Sum, long Bonus, long BonusSum)>(new CommandDefinition(
            """
            SELECT w.user_id, w.main_balance, coalesce(l.total, 0)::bigint, w.bonus_balance, coalesce(l.bonus, 0)::bigint
            FROM wallets w LEFT JOIN (SELECT user_id, sum(amount) FILTER (WHERE account = 'main') AS total,
                                             sum(amount) FILTER (WHERE account = 'bonus') AS bonus
                                      FROM ledger_entries GROUP BY user_id) l ON l.user_id = w.user_id
            WHERE w.main_balance <> coalesce(l.total, 0) OR w.bonus_balance <> coalesce(l.bonus, 0)
            """, transaction: check, commandTimeout: 610, cancellationToken: cancellationToken))).ToList();
        await check.CommitAsync(cancellationToken);
        foreach (var (userId, balance, sum, bonus, bonusSum) in broken)
        {
            logger.LogError("Wallet {UserId}: cached balance {Balance} / bonus {Bonus} differs from the ledger sum {Sum} / {BonusSum}", userId, balance, bonus, sum, bonusSum);
        }

        return [.. broken.Select(b => b.UserId)];
    }

    /// <summary>Rows deleted per statement (D-121).</summary>
    public const int BatchRows = 5000;

    /// <summary>Table → what goes (parameters of <see cref="RunOnceAsync"/>).</summary>
    private static readonly (string Table, string Condition)[] Retention =
    [
        ("idempotency_keys", "created_at < @keys"),
        ("pc_metrics", "at < @metrics"),
        ("telemetry_events", "received_at < @events"),
        ("agent_refresh_tokens", "expires_at < @tokens"),
        ("user_tokens", "expires_at < @tokens"),
        ("staff_tokens", "expires_at < @now OR revoked_at < @now"),
        ("qr_logins", "expires_at < @tokens"),
        ("webhook_outbox", "sent_at < @outbox"),
        ("rule_firings", "fired_at < @outbox AND (rule_id <> 'birthdayGift' OR fired_at < @birthdays)"),
        ("admin_calls", "received_at < @events"),
        ("staff_login_failures", "at < @pinFailures"),
        ("staff_devices", "last_login_at < @devices"),
    ];

    /// <summary>Batches until a short one; a row locked by someone else is skipped (it goes next time), never waited for.</summary>
    private async Task<int> DeleteAsync(NpgsqlConnection c, string table, string condition, object args, CancellationToken cancellationToken)
    {
        var total = 0;
        for (var batch = 0; batch < 200; batch++)
        {
            var sql = $"DELETE FROM {table} WHERE ctid = ANY (ARRAY(SELECT ctid FROM {table} WHERE {condition} LIMIT {BatchRows} FOR UPDATE SKIP LOCKED))";
            var deleted = await TryAsync(c, table, sql, args, cancellationToken);
            total += Math.Max(deleted, 0);
            if (deleted < BatchRows)
            {
                break;
            }
        }

        return total;
    }

    /// <summary>One statement; a failure is logged and counts as nothing done (-1).</summary>
    private async Task<int> TryAsync(NpgsqlConnection c, string table, string sql, object args, CancellationToken cancellationToken)
    {
        try
        {
            return await c.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: cancellationToken));
        }
        catch (NpgsqlException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Maintenance of {Table} skipped this pass: {Error}", table, ex.Message);
            return -1;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var held = locks.For(LockKey, "Maintenance");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await held.HoldAsync(stoppingToken))
                {
                    await RunOnceAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Maintenance pass failed");
            }

            await Task.Delay(TimeSpan.FromMinutes(10), clock, stoppingToken);
        }
    }
}
