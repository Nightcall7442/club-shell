using ClubShell.Contracts.Commands;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Realtime;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Admin;

/// <summary>
/// The club minute (DESIGN §8), every 60 s under <c>pg_advisory_lock(CSClub)</c>, per club: when the set of banners live on
/// the club's local date differs from the one last sent (<c>clubs.banners_hash</c>, OQ-21) — a banner's <c>from</c>/<c>to</c>
/// passed at midnight — <c>config_version + 1</c> and <c>refreshConfig {config:true}</c> to the connected PCs; then the
/// <c>minutesLeft</c> automation (<see cref="AutomationService.MinutesLeftAsync"/>) and the birthday gift of the players in the
/// club (D-107, <see cref="AutomationService.BirthdaysAsync"/>). Tests call <see cref="RunOnceAsync"/>.
/// </summary>
public sealed class ClubTickWorker(
    NpgsqlDataSource db, AutomationService automation, CommandDispatcher commands, AgentSocketHub hub, TimeProvider clock, WorkerLocks locks,
    ILogger<ClubTickWorker> logger)
    : BackgroundService
{
    public static readonly long LockKey = AdvisoryLocks.Key("CSClub");

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        List<Guid> clubs;
        await using (var c = await db.OpenConnectionAsync(cancellationToken))
        {
            clubs = [.. await c.QueryAsync<Guid>("SELECT id FROM clubs WHERE NOT disabled ORDER BY created_at")];
        }

        await PerClub.ForEachAsync(clubs, clubId => BannersAsync(clubId, cancellationToken), logger, "Banner check");
        await PerClub.ForEachAsync(clubs, automation.MinutesLeftAsync, logger, "minutesLeft automation");
        await PerClub.ForEachAsync(clubs, automation.BirthdaysAsync, logger, "Birthday gifts");
    }

    private async Task BannersAsync(Guid clubId, CancellationToken cancellationToken)
    {
        IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)> queued = [];
        await using (var c = await db.OpenConnectionAsync(cancellationToken))
        {
            // D-121: read without a lock first — the set changes once a day at most, and the row lock (FOR UPDATE, which also
            // holds up every insert that references the club) is taken only then.
            var (current, zone, last) = await c.QuerySingleAsync<(string, string, string?)>(
                "SELECT settings::text, time_zone, banners_hash FROM clubs WHERE id = @clubId", new { clubId });
            if (ClubSettingsEndpoints.BannersHash(current, DateOnly.FromDateTime(ClubTime.Local(clock.GetUtcNow(), zone))) == last)
            {
                return;
            }
        }

        await using (var c = await db.OpenConnectionAsync(cancellationToken))
        await using (var tx = await c.BeginTransactionAsync(cancellationToken))
        {
            await c.ExecuteAsync("SET LOCAL lock_timeout = '2s'", transaction: tx);
            var now = clock.GetUtcNow();
            var (settings, timeZone, stored) = await c.QuerySingleAsync<(string, string, string?)>(
                "SELECT settings::text, time_zone, banners_hash FROM clubs WHERE id = @clubId FOR UPDATE", new { clubId }, tx);
            var hash = ClubSettingsEndpoints.BannersHash(settings, DateOnly.FromDateTime(ClubTime.Local(now, timeZone)));
            if (hash == stored)
            {
                return;
            }

            // The first hash of a club (none stored yet) only records: nothing was announced that could be stale.
            var bump = stored is null ? 0 : 1;
            await c.ExecuteAsync(
                "UPDATE clubs SET banners_hash = @hash, config_version = config_version + @bump, updated_at = @now WHERE id = @clubId",
                new { clubId, hash, bump, now }, tx);
            if (bump == 1)
            {
                queued = await ConfigRefresh.QueueAsync(c, tx, commands, hub, clubId, new RefreshConfigCommand(Config: true));
            }

            await tx.CommitAsync(cancellationToken);
        }

        await ConfigRefresh.SendAsync(commands, queued);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var held = locks.For(LockKey, "Club minute");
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
                logger.LogWarning(ex, "Club tick failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(60), clock, stoppingToken);
        }
    }
}
