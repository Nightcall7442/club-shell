using System.Collections.Concurrent;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Users;
using ClubShell.Server.Agents;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Realtime;
using ClubShell.Server.Sessions.Billing;
using Dapper;
using Npgsql;

namespace ClubShell.Server.Sessions;

/// <summary>
/// The session tick (DESIGN §5.10, §8), every <see cref="SessionsOptions.TickMs"/> under <c>pg_advisory_lock(CSSess)</c>,
/// for PCs with a fresh heartbeat and an empty agent outbox: a prepaid session becomes <c>ending</c> at <c>ends_at</c> and
/// is ended with <c>timeUp</c> after <see cref="SessionsOptions.GraceSec"/> (grace is free); a postpaid one with a cap ends
/// at the minute boundary where the next minute exceeds balance + its own limit (<see cref="SessionRow.DebtLimit"/>, D-10),
/// warned at the club's marks (D-109: 10, 7, 5 minutes and the last one by default); one without a cap (a desk seat, no debt limit set) runs until it is ended. Any
/// other PC is left to its agent (it is the authority then, §5.11) until <see cref="SessionsOptions.MaxOfflineMinutes"/>
/// of silence. A server-side end queues <c>endSession</c> for the agent (§6.4). Every <see cref="SessionsOptions.ResyncSec"/> an open session is pushed to its PC again. Tests call
/// <see cref="RunOnceAsync"/> with the fixture's clock; the hosted loop runs only with <c>Workers:Enabled</c>.
/// </summary>
public sealed class SessionTickWorker(
    NpgsqlDataSource db, SessionService sessions, AgentSocketHub hub, SessionsOptions options, AgentOptions agents, TimeProvider clock,
    WorkerLocks locks, DbDiagnostics diagnostics, ILogger<SessionTickWorker> logger) : BackgroundService
{
    /// <summary>Session id → last resync push.</summary>
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _resynced = new();

    /// <summary>
    /// The sessions the tick may act on. Only for a PC whose fresh heartbeat reports an empty outbox: a PC back from offline
    /// first sends the events it queued (pauses, extensions, its own end), and settling before them would bill the offline
    /// stretch wrong (§5.10). Others are left to their agent, except a PC silent for MaxOfflineMinutes.
    /// </summary>
    private const string TickSql = """
        SELECT s.*, p.last_heartbeat_at, w.main_balance, w.bonus_balance, t.settled, u.transient, tf.is_package, cl.time_zone, cl.settings::text AS club_settings
        FROM sessions s JOIN pcs p ON p.id = s.pc_id JOIN wallets w ON w.user_id = s.user_id
        JOIN users u ON u.id = s.user_id JOIN clubs cl ON cl.id = s.club_id JOIN tariffs tf ON tf.id = s.tariff_id
        CROSS JOIN LATERAL (SELECT coalesce(p.last_heartbeat_at > @fresh AND coalesce((p.last_heartbeat->>'offlineQueue')::int, 0) = 0, false) AS settled) t
        WHERE s.state <> 'ended'
          AND ((t.settled AND s.state IN ('active', 'locked', 'ending') AND (NOT s.is_prepaid OR s.ends_at <= @now))
               OR greatest(p.last_heartbeat_at, s.last_transition_at) <= @silent)
        """;

    /// <summary>
    /// One pass: every session is read without a lock, and each that has something to do is locked, read again and settled in
    /// a transaction of its own (D-132) — however many are open none is left out, one that fails or waits rolls back nobody
    /// else, and no transaction holds the shift while it waits for another player's wallet (§4.4).
    /// </summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var pass = new Pass();
        List<Guid> due;
        await using (var c = await db.OpenConnectionAsync(cancellationToken))
        {
            var now = clock.GetUtcNow();
            due = [.. (await c.QueryAsync<TickRow>($"{TickSql} ORDER BY s.ends_at NULLS LAST, s.id", TickArgs(now))).Where(s => IsDue(s, now)).Select(s => s.Id)];
        }

        foreach (var id in due)
        {
            await StepAsync(pass, id, async (c, tx, effects) =>
            {
                var now = clock.GetUtcNow();
                var args = TickArgs(now);
                args.Add("id", id);
                if (await c.QuerySingleOrDefaultAsync<TickRow>($"{TickSql} AND s.id = @id FOR UPDATE OF s SKIP LOCKED", args, tx) is { } s)
                {
                    await TickAsync(c, tx, s, now, effects);
                }
            }, cancellationToken);
        }

        await CurfewAsync(pass, cancellationToken);
        await ResyncAsync(pass.Pushed);
    }

    private DynamicParameters TickArgs(DateTimeOffset now) => new(new
    {
        now, fresh = now - TimeSpan.FromSeconds(agents.OfflineAfterSec), silent = now - TimeSpan.FromMinutes(options.MaxOfflineMinutes),
    });

    /// <summary>
    /// One session's work in its own transaction, announced after the commit. A failure is logged and left to the next tick,
    /// a second on; a lost connection ends the pass.
    /// </summary>
    private async Task StepAsync(
        Pass pass, Guid sessionId, Func<NpgsqlConnection, NpgsqlTransaction, SessionEffects, Task> act, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var effects = new SessionEffects();
        try
        {
            var (c, tx) = await SessionService.BeginAsync(db);
            await using (c)
            await using (tx)
            {
                // D-121: a wallet or shift another transaction holds is not waited for long — and after one such wait in the
                // pass hardly at all, so that a held shift does not add up over all its sessions.
                await c.ExecuteAsync($"SET LOCAL lock_timeout = '{(pass.Stalled ? "100ms" : "2s")}'", transaction: tx);
                await act(c, tx, effects);
                await tx.CommitAsync(cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && (ex is not NpgsqlException || ex is PostgresException || DbStall.Is(ex)))
        {
            logger.LogWarning(ex, "Session tick failed for session {SessionId}", sessionId);
            if (DbStall.Is(ex))
            {
                pass.Stalled = true;
                diagnostics.Report("session tick", ex);
            }

            return;
        }

        await sessions.PublishAsync(effects);
        pass.Pushed.AddRange(effects.Sessions);
    }

    /// <summary>Whether <see cref="TickAsync"/> would do anything, so that an open session is not locked every second for nothing.</summary>
    private bool IsDue(TickRow s, DateTimeOffset now) =>
        !s.Settled ? IsSilent(s, now)
        : s.IsPrepaid ? s.EndsAt <= now
        : s.DebtLimit is { } limit && (IsOutOfMoney(s, s.Used(now), limit) || Warnings(s, s.Used(now), limit) is not null);

    private static DateTimeOffset LastContact(TickRow s) => Max(s.LastHeartbeatAt ?? s.LastTransitionAt, s.LastTransitionAt);

    private bool IsSilent(TickRow s, DateTimeOffset now) =>
        now - LastContact(s) >= TimeSpan.FromMinutes(options.MaxOfflineMinutes) && !hub.IsConnected(s.PcId);

    /// <summary>D-10: the next second would start a minute beyond balance + bonuses + the session's own limit.</summary>
    private static bool IsOutOfMoney(TickRow s, int used, long limit) =>
        Pricing.Frozen(s.PricePerHourSnapshot, used + 1, s.DayPct, s.DiscountPct) > s.MainBalance + s.BonusBalance + limit;

    private async Task TickAsync(NpgsqlConnection c, NpgsqlTransaction tx, TickRow s, DateTimeOffset now, SessionEffects effects)
    {
        if (!s.Settled)
        {
            if (IsSilent(s, now))
            {
                // Ended at the last sign of life: a PC switched off must not run up a postpaid bill. Marked, so
                // that the agent's own later end reopens it and bills the offline play (§5.12).
                var lastContact = LastContact(s);
                await c.ExecuteAsync(
                    """
                    INSERT INTO session_events (session_id, club_id, source, type, at, received_at, data, applied)
                    VALUES (@Id, @ClubId, 'server', 'offlineTimeout', @lastContact, @now, jsonb_build_object('running', @Running), true)
                    """,
                    new { s.Id, s.ClubId, lastContact, now, s.Running }, tx);
                await EndAsync(c, tx, s, lastContact, effects, signOut: false);
            }

            return;
        }

        if (s.IsPrepaid && s.EndsAt is { } endsAt && endsAt <= now)
        {
            // The club extends from the balance instead of ending (limits.autoExtendMinutes), while the grace lasts.
            if (now < endsAt.AddSeconds(options.GraceSec) && await AutoExtendAsync(c, tx, s, effects))
            {
                return;
            }

            if (now >= endsAt.AddSeconds(options.GraceSec))
            {
                if (await SignOutLockAsync(c, tx, s))
                {
                    await EndAsync(c, tx, s, now, effects, signOut: true);
                }
            }
            else if (s.State != "ending")
            {
                s.State = "ending";
                await SessionService.SaveAsync(c, tx, s, now);
                effects.Sessions.Add(s.ToWire(now));
            }
        }
        else if (!s.IsPrepaid && s.DebtLimit is { } limit)
        {
            // D-10: a late tick still ends at the minute boundary, so only fully played minutes are charged and the limit holds.
            var used = s.Used(now);
            if (!IsOutOfMoney(s, used, limit))
            {
                await WarnAsync(c, tx, s, used, limit, now, effects);
            }
            else if (await SignOutLockAsync(c, tx, s))
            {
                await EndAsync(c, tx, s, Max(now.AddSeconds((used / 60 * 60) - used), s.LastTransitionAt), effects, signOut: true);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Held on its own connection, only by the instance that holds CSHub: a second instance waits (DESIGN §8, D-121).
        await using var held = locks.For(AdvisoryLocks.Sessions, "Session tick");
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
                logger.LogWarning(ex, "Session tick failed");
                if (DbStall.Is(ex))
                {
                    diagnostics.Report("session tick", ex);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(options.TickMs), clock, stoppingToken);
        }
    }

    /// <summary>
    /// Settles with <c>timeUp</c> and queues <c>endSession</c> (§5.7 step 7) — without the <c>sessionUpdated</c> push: the
    /// agent would take a pushed end first and close it as <c>admin</c>; the command carries the reason and its
    /// <c>/end</c> reconciles through <c>409 details.session</c>. With <paramref name="signOut"/> (the time is up or the
    /// postpaid limit reached, not a PC gone silent) a transient guest is also signed out of the PC (D-28): a throwaway
    /// account has nothing more to play for there. A member whose prepaid time ran out stays signed in.
    /// </summary>
    private async Task EndAsync(NpgsqlConnection c, NpgsqlTransaction tx, TickRow s, DateTimeOffset end, SessionEffects effects, bool signOut)
    {
        await sessions.SettleAsync(c, tx, s, end, SessionEndReason.TimeUp, effects);
        effects.Sessions.RemoveAll(pushed => pushed.Id == s.Id);
        effects.Commands.Add((s.ClubId, s.PcId, NewCommand.EndSession(new EndSessionCommand(s.Id, SessionEndReason.TimeUp))));
        if (signOut && s.Transient)
        {
            await SessionService.SignOutAsync(c, tx, s.UserId, s.PcId, effects);
        }
    }

    /// <summary>Minutes before the minors' forbidden hours at which their open session is warned (D-108: 21:50 and 21:55).</summary>
    public static readonly int[] CurfewWarningMinutes = [10, 5];

    /// <summary>
    /// The minors' night curfew (D-108), per club whose curfew is on, from <see cref="CurfewWarningMinutes"/> before the
    /// forbidden hours until they end: every open session of a minor — or of a member without a date of birth, never taken
    /// for an adult — on a PC the server's clock decides (fresh heartbeat, empty outbox; an offline PC is its agent's) is
    /// warned 10 and 5 minutes before (a <c>notification</c> push, marked by a <c>server</c>/<c>curfewWarning</c> session
    /// event so a restart does not warn twice), and ended once they start: settled as the desk's end (<c>admin</c>, unused
    /// hourly time refunded, the bonus account first, D-106) at the start of the hours when the tick is that close to it,
    /// else now; <c>endSession</c> queued, the player signed out of the PC (D-28) — the agent locks it as after a desk end —
    /// and a <c>server</c>/<c>curfewEnd</c> session event for the desk's seat note. The PC's lock is taken without waiting,
    /// as for a guest's end: while a sign-in or a desk action of that PC runs, the next tick does it.
    /// </summary>
    private async Task CurfewAsync(Pass pass, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var reader = await db.OpenConnectionAsync(cancellationToken);
        var clubs = (await reader.QueryAsync<(Guid Id, string TimeZone, string Settings)>(
            "SELECT id, time_zone, settings::text FROM clubs WHERE NOT disabled")).ToList();
        foreach (var (clubId, timeZone, settings) in clubs)
        {
            var pricing = ClubPricing.Parse(timeZone, settings);
            if (!pricing.CurfewEnabled || pricing.NextCurfewStart(now) is not { } next)
            {
                continue;
            }

            var started = pricing.CurfewStartedAt(now);
            if (started is null && next - now > TimeSpan.FromMinutes(CurfewWarningMinutes.Max()))
            {
                continue;
            }

            var args = new DynamicParameters(new { clubId, fresh = now - TimeSpan.FromSeconds(agents.OfflineAfterSec), since = now - TimeSpan.FromHours(1) });
            bool Held(CurfewRow s) => s.Settled && pricing.CurfewHolds(s.Role, Users.BirthDates.Parse(s.BirthDate), now) is not null
                && (started is not null || DueWarnings(s, next - now).Length > 0);
            var open = (await reader.QueryAsync<CurfewRow>($"{CurfewSql} ORDER BY s.started_at, s.id", args)).Where(Held).Select(s => s.Id).ToList();
            foreach (var id in open)
            {
                args.Add("id", id);
                await StepAsync(pass, id, async (c, tx, effects) =>
                {
                    if (await c.QuerySingleOrDefaultAsync<CurfewRow>($"{CurfewSql} AND s.id = @id FOR UPDATE OF s SKIP LOCKED", args, tx) is { } s && Held(s))
                    {
                        await CurfewOneAsync(c, tx, s, pricing, started, next, now, effects);
                    }
                }, cancellationToken);
            }
        }
    }

    /// <summary>The open sessions of a club's members, as the curfew reads them.</summary>
    private const string CurfewSql = """
        SELECT s.*, u.role, to_char(u.birth_date, 'YYYY-MM-DD') AS birth_date, t.settled,
               (SELECT coalesce(array_agg((e.data ->> 'minutes')::int), ARRAY[]::int[]) FROM session_events e
                WHERE e.session_id = s.id AND e.source = 'server' AND e.type = 'curfewWarning' AND e.at > @since) AS curfew_warned
        FROM sessions s JOIN pcs p ON p.id = s.pc_id JOIN users u ON u.id = s.user_id
        CROSS JOIN LATERAL (SELECT coalesce(p.last_heartbeat_at > @fresh AND coalesce((p.last_heartbeat->>'offlineQueue')::int, 0) = 0, false) AS settled) t
        WHERE s.club_id = @clubId AND s.state <> 'ended' AND u.role IN ('member', 'vip') AND NOT u.transient
        """;

    /// <summary>The marks of <see cref="CurfewWarningMinutes"/> reached with <paramref name="left"/> to go and not given yet.</summary>
    private static int[] DueWarnings(CurfewRow s, TimeSpan left) =>
        [.. CurfewWarningMinutes.Where(m => left <= TimeSpan.FromMinutes(m) && !s.CurfewWarned.Contains(m))];

    /// <summary>One held session: ended when the forbidden hours have begun, else warned.</summary>
    private async Task CurfewOneAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, CurfewRow s, ClubPricing pricing, DateTimeOffset? started, DateTimeOffset next, DateTimeOffset now,
        SessionEffects effects)
    {
        var unknown = s.BirthDate is null;
        if (started is { } start)
        {
            if (!await AdvisoryLocks.TryPcAsync(c, tx, s.PcId))
            {
                return;
            }

            // A tick that close to the start ends the session there (the minutes after it are not the player's); a PC
            // that came back later played on as its agent let it, and is settled now.
            var end = now - start <= TimeSpan.FromMinutes(2) ? Max(start, s.LastTransitionAt) : now;
            await sessions.SettleAsync(c, tx, s, end, SessionEndReason.Admin, effects);
            effects.Sessions.RemoveAll(pushed => pushed.Id == s.Id);
            effects.Notifications.Add((s.PcId, new Notification(
                Guid.NewGuid(), "Сеанс завершён",
                unknown ? $"В аккаунте не указана дата рождения. {pricing.CurfewText}." : $"{pricing.CurfewText}. Неиспользованное время возвращено на баланс.",
                NotificationLevel.Warning, TtlSec: 120)));
            effects.Commands.Add((s.ClubId, s.PcId, NewCommand.EndSession(new EndSessionCommand(s.Id, SessionEndReason.Admin))));
            await SessionService.SignOutAsync(c, tx, s.UserId, s.PcId, effects);
            await c.ExecuteAsync(
                """
                INSERT INTO session_events (session_id, club_id, source, type, at, received_at, data, applied)
                VALUES (@Id, @ClubId, 'server', 'curfewEnd', @end, @now, jsonb_build_object('noBirthDate', @unknown), true)
                """,
                new { s.Id, s.ClubId, end, now, unknown }, tx);
            logger.LogInformation("Session {SessionId} ended by the minors' curfew", s.Id);
            return;
        }

        var left = next - now;
        var minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
        foreach (var m in DueWarnings(s, left))
        {
            await c.ExecuteAsync(
                """
                INSERT INTO session_events (session_id, club_id, source, type, at, received_at, data, applied)
                VALUES (@Id, @ClubId, 'server', 'curfewWarning', @now, @now, jsonb_build_object('minutes', @m), true)
                """,
                new { s.Id, s.ClubId, now, m }, tx);
        }

        effects.Notifications.Add((s.PcId, new Notification(
            Guid.NewGuid(), $"Через {minutes} мин сеанс завершится",
            unknown
                ? $"В аккаунте не указана дата рождения: в {pricing.MinorCurfew} сеанс завершится. Укажите её у администратора."
                : $"{pricing.CurfewText}: в {pricing.MinorCurfew} сеанс завершится, неиспользованное время вернётся на баланс.",
            NotificationLevel.Warning, TtlSec: 60)));
    }

    /// <summary>
    /// Warns a running postpaid session with a cap (a kiosk pay-as-you-go, a desk seat under a debt limit) when the money
    /// left — balance + bonuses (D-106: they pay for play time) + its limit — pays for at most N more minutes before this
    /// tick would end it, for each of the club's marks (D-109, <see cref="ClubPricing.WarningMarks"/>: 10, 7, 5 and the last
    /// minute by default). The cut-off is the minute boundary where the next minute is not affordable, so «at most N
    /// minutes» is <c>frozen(used + N·60 + 1) &gt; balance + bonus + limit</c>. The mark goes to <c>warnings_sent</c> and the
    /// session is pushed (<c>sessionUpdated</c> with <c>warningsSent</c>); the agent shows a mark new to it as
    /// <c>session.warning</c>, as it does a prepaid one (in RU/UZ/EN, over a game too), so no <c>notification</c> push goes
    /// with it any more. Marks reached together warn once, with the fewer minutes. A mark whose minutes are no longer near
    /// (the balance was topped up) is taken back, so it warns again later — as the agent re-arms a prepaid mark after an
    /// extension.
    /// </summary>
    private static async Task WarnAsync(NpgsqlConnection c, NpgsqlTransaction tx, TickRow s, int used, long limit, DateTimeOffset now, SessionEffects effects)
    {
        if (Warnings(s, used, limit) is { } sent)
        {
            s.WarningsSent = sent;
            await SessionService.SaveAsync(c, tx, s, now);
            effects.Sessions.Add(s.ToWire(now));
        }
    }

    /// <summary>What <c>warnings_sent</c> becomes now (<see cref="WarnAsync"/>); null — no change.</summary>
    private static int[]? Warnings(TickRow s, int used, long limit)
    {
        var marks = ClubPricing.Parse(s.TimeZone, s.ClubSettings).WarningMarks;
        var due = marks.Where(m => Pricing.Frozen(s.PricePerHourSnapshot, used + (m * 60) + 1, s.DayPct, s.DiscountPct) > s.MainBalance + s.BonusBalance + limit).ToArray();
        var kept = s.WarningsSent.Where(m => !marks.Contains(m) || due.Contains(m)).ToArray();
        var fresh = due.Except(kept).ToArray();
        return fresh.Length == 0 && kept.Length == s.WarningsSent.Length ? null : [.. kept, .. fresh.OrderDescending()];
    }

    /// <summary>
    /// A transient guest's end signs the guest out, so it is serialized with the PC's sign-ins like a desk end (D-27): the
    /// PC's lock, taken without waiting (the tick already holds the session row; a desk end takes the PC lock first). False
    /// while a sign-in, desk open or desk end of that PC is in progress: the session is left to the next tick, a second on.
    /// A member's end signs nobody out and needs no lock.
    /// </summary>
    private static async Task<bool> SignOutLockAsync(NpgsqlConnection c, NpgsqlTransaction tx, TickRow s) =>
        !s.Transient || await AdvisoryLocks.TryPcAsync(c, tx, s.PcId);

    /// <summary>Every <c>ResyncSec</c> each open session of a connected PC is pushed again (the agent resyncs its timer).</summary>
    private async Task ResyncAsync(List<Session> pushed)
    {
        var now = clock.GetUtcNow();
        foreach (var session in pushed)
        {
            _resynced[session.Id] = now;
        }

        List<SessionRow> open;
        await using (var c = await db.OpenConnectionAsync())
        {
            open = (await c.QueryAsync<SessionRow>($"SELECT {SessionRow.Columns} FROM sessions WHERE state <> 'ended'")).ToList();
        }

        foreach (var s in open.Where(s => hub.IsConnected(s.PcId)))
        {
            if (!_resynced.TryGetValue(s.Id, out var last) || now - last >= TimeSpan.FromSeconds(options.ResyncSec))
            {
                _resynced[s.Id] = now;
                await sessions.PublishAsync(new SessionEffects { Sessions = { s.ToWire(now) } });
            }
        }

        foreach (var gone in _resynced.Keys.Except(open.Select(s => s.Id)).ToList())
        {
            _resynced.TryRemove(gone, out _);
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>
    /// Extends a prepaid session that ran out by the club's <c>limits.autoExtendMinutes</c>, through the same
    /// <see cref="SessionService.ExtendAsync"/> as the cashier (rules, price, charge, <c>extendSession</c> to the agent).
    /// Never a package session (D-130): it would buy the whole package again, not these minutes, and nothing of it comes
    /// back. A refusal — balance short, tariff window, curfew, maintenance, the tariff's maximum — is rolled back to a savepoint
    /// and the session ends as before.
    /// </summary>
    private async Task<bool> AutoExtendAsync(NpgsqlConnection c, NpgsqlTransaction tx, TickRow s, SessionEffects effects)
    {
        var minutes = ClubPricing.Parse(s.TimeZone, s.ClubSettings).AutoExtendMinutes;
        if (minutes <= 0 || s.IsPackage)
        {
            return false;
        }

        await tx.SaveAsync("auto_extend");
        try
        {
            var (_, charged) = await sessions.ExtendAsync(c, tx, s.Id, s.UserId, s.PcId, minutes, null, effects, notifyAgent: true);
            await tx.ReleaseAsync("auto_extend");
            logger.LogInformation("Session {SessionId} auto-extended by {Minutes} min for {Charged}", s.Id, minutes, charged);
            return true;
        }
        catch (ApiException)
        {
            await tx.RollbackAsync("auto_extend");
            return false;
        }
    }

    /// <summary>An open session as the curfew pass sees it (D-108).</summary>
    private sealed class CurfewRow : SessionRow
    {
        public string Role { get; init; } = "member";
        public string? BirthDate { get; init; }
        public bool Settled { get; init; }

        /// <summary>The warnings already given in the last hour (minutes before the start).</summary>
        public int[] CurfewWarned { get; init; } = [];
    }

    /// <summary>What one pass has pushed (not to be pushed again at once), and whether a step of it has waited for a lock in vain.</summary>
    private sealed class Pass
    {
        public List<Session> Pushed { get; } = [];
        public bool Stalled { get; set; }
    }

    private sealed class TickRow : SessionRow
    {
        public DateTimeOffset? LastHeartbeatAt { get; init; }
        public long MainBalance { get; init; }

        /// <summary>The bonus account pays play time first (D-106): a postpaid bill may run up to both balances + the limit.</summary>
        public long BonusBalance { get; init; }

        /// <summary>A temporary guest account: signed out when its session ends here (D-28).</summary>
        public bool Transient { get; init; }

        /// <summary>The session's tariff is a package.</summary>
        public bool IsPackage { get; init; }

        /// <summary>The club's zone and settings (<c>limits.autoExtendMinutes</c>).</summary>
        public string TimeZone { get; init; } = "Asia/Tashkent";

        public string? ClubSettings { get; init; }

        /// <summary>Fresh heartbeat with an empty outbox: the server's clock decides (§5.10).</summary>
        public bool Settled { get; init; }
    }
}
