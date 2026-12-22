using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Users;
using ClubShell.Contracts.Wallet;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using ClubShell.Core.Security;
using Microsoft.Extensions.Options;
using PlaySession = ClubShell.Contracts.Sessions.Session;

namespace ClubShell.Agent.Session;

/// <summary>
/// Receives every session transition for delivery to the Shell (IPC events <c>session.updated</c>, <c>session.warning</c>,
/// <c>session.ended</c>) or the server. Implemented by the IPC layer; all registrations are invoked in order and a failing
/// sink never affects the others or the session itself.
/// </summary>
public interface ISessionEventSink
{
    /// <summary>A transition happened (<see cref="SessionEvent.Type"/> tells which; warnings carry <see cref="SessionWarningData"/>).</summary>
    ValueTask PublishAsync(SessionEvent sessionEvent, CancellationToken cancellationToken);

    /// <summary>The session snapshot changed (maps to <c>session.updated</c>; never sent for plain 1 s ticks).</summary>
    ValueTask PublishSessionUpdatedAsync(PlaySession session, CancellationToken cancellationToken);

    /// <summary>The session ended and was settled (maps to <c>session.ended</c>).</summary>
    ValueTask PublishSessionEndedAsync(SessionEndedEvent ended, CancellationToken cancellationToken);
}

/// <summary>
/// Owner of the single play session of this PC (ARCHITECTURE.md §5.1): a state machine
/// <c>Idle → Starting → Active ⇄ Paused/Locked → Ending → Ended</c> behind one <see cref="SemaphoreSlim"/>, driven by
/// <see cref="SessionTimer"/>. Server calls fall back to <see cref="OfflineSessionStore"/> (local id, queued
/// <see cref="SessionEvent"/>s) when the server is unreachable, and <see cref="SyncWithServerAsync"/> reconciles once it is
/// back. Every transition is raised through <see cref="Changed"/>, <see cref="WatchAsync"/> and the registered
/// <see cref="ISessionEventSink"/>s.
/// </summary>
public sealed class SessionManager : ISessionService, IAsyncDisposable, IDisposable
{
    /// <summary>File name of the tariffs copy <c>wallet.tariffs</c> keeps in <c>paths.cache</c>.</summary>
    public const string TariffsCacheFileName = "tariffs.json";

    /// <summary>How long the end of a session waits for the server before it is settled through the outbox.</summary>
    public static readonly TimeSpan EndServerBudget = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan TariffRefreshInterval = TimeSpan.FromMinutes(15);

    private readonly IServerClient _server;
    private readonly OfflineSessionStore _store;
    private readonly SessionTimer _timer;
    private readonly IClock _clock;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IReadOnlyList<ISessionEventSink> _sinks;
    private readonly ILogger<SessionManager> _logger;
    private readonly SessionCleanup? _cleanup;
    private readonly ITokenStore? _tokens;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Channel<SessionEvent>> _watchers = new();

    private PlaySession? _session;
    private SessionState _state = SessionState.Idle;
    private SessionState _stateBeforeLock = SessionState.Active;
    private OfflineSessionCreate? _pendingCreate;
    private CancellationTokenSource? _graceCts;
    private SessionEndReason _endReason = SessionEndReason.TimeUp;
    private readonly HashSet<Guid> _appliedExtends = [];
    private bool _timerPausedByLock;
    private long _lastPersistAt;
    private int _lastChargedUsedSec;
    private IReadOnlyList<Tariff> _tariffs = [];
    private string? _tariffsEtag;
    private long _tariffsFetchedAt;
    private bool _tariffsFetched;
    private bool _disposed;

    /// <summary>Creates the manager and subscribes to <paramref name="timer"/>. Call <see cref="RestoreAsync"/> once at startup.</summary>
    public SessionManager(
        IServerClient server,
        OfflineSessionStore store,
        SessionTimer timer,
        IClock clock,
        IOptionsMonitor<AgentSettings> settings,
        IEnumerable<ISessionEventSink> sinks,
        ILogger<SessionManager> logger,
        SessionCleanup? cleanup = null,
        ITokenStore? tokens = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sinks);
        ArgumentNullException.ThrowIfNull(logger);
        _server = server;
        _store = store;
        _timer = timer;
        _clock = clock;
        _settings = settings;
        _sinks = sinks.ToArray();
        _logger = logger;
        _cleanup = cleanup;
        _tokens = tokens;
        _timer.Tick += OnTimerTick;
        _timer.Warning += OnTimerWarning;
        _timer.Expired += OnTimerExpired;
    }

    /// <inheritdoc />
    public event EventHandler<SessionEvent>? Changed;

    /// <inheritdoc />
    public PlaySession? Current => Snapshot();

    /// <inheritdoc />
    public SessionState State => _state;

    /// <inheritdoc />
    public TimeSpan TimeLeft => _timer.TimeLeft;

    /// <summary><see langword="true"/> while the current session exists only locally (created offline, not yet accepted by the server).</summary>
    public bool IsOfflineSession => _pendingCreate is not null;

    /// <summary>Pause the timer while locked (tariff/policy driven; default: keep counting, as IPC_PROTOCOL.md §7.2 prescribes).</summary>
    public bool PauseTimerOnLock { get; set; }

    /// <summary>Interval at which a <see cref="SessionEventType.Charged"/> event is recorded for postpaid sessions.</summary>
    public int PostpaidChargeIntervalMinutes { get; set; } = 5;

    /// <summary>Loads the persisted session (if any), restarts its timer and reconciles with the server. Safe to call when nothing is persisted.</summary>
    public async Task RestoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null)
            {
                var stored = await _store.LoadCurrentAsync(cancellationToken).ConfigureAwait(false);
                if (stored is not null)
                {
                    await RestoreCoreAsync(stored, cancellationToken).ConfigureAwait(false);
                }
            }

            await SyncCoreAsync(cancellationToken).ConfigureAwait(false);
            if (_session is not null && _state.IsTimerRunning() && !_session.IsOpenEnded && _timer.SecondsLeft <= 0 && _state != SessionState.Ending)
            {
                // D-99: the same grace as a time-up the Agent saw itself — an Agent that restarted (an update, a crash)
                // past the end used to close the player's game at once, without the last warning and its minute.
                _logger.LogInformation("Session {SessionId} expired while the agent was down; ending after the grace", _session.Id);
                await BeginTimeUpGraceCoreAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replays an offline-created session to the server, adopts the server's view of the current session
    /// (<c>GET /sessions/current</c>) and flushes the outbox. Retryable server failures are swallowed (still offline).
    /// </summary>
    public async Task SyncWithServerAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SyncCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies a server-pushed session (WS <c>sessionUpdated</c>, heartbeat <c>session</c>): adopts, merges or ends the local session accordingly.</summary>
    public async Task ApplyServerSessionAsync(PlaySession serverSession, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(serverSession);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReconcileCoreAsync(serverSession, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Payload of <c>session.timeLeft</c> (never fails; <c>state = idle</c> when no session).</summary>
    public SessionTimeLeftResponse GetTimeLeft()
    {
        var snapshot = Snapshot();
        return snapshot is null
            ? new SessionTimeLeftResponse(SessionState.Idle, 0, 0, _server.ServerNow)
            : new SessionTimeLeftResponse(snapshot.State, snapshot.SecondsLeft, snapshot.SecondsUsed, _server.ServerNow, snapshot.Id, snapshot.EndsAt);
    }

    /// <inheritdoc />
    public async Task<PlaySession> StartAsync(SessionCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.IsOpen())
            {
                throw IpcError.SessionAlreadyActive().ToException();
            }

            _state = SessionState.Starting;
            PlaySession created;
            OfflineSessionCreate? pending = null;
            var key = Guid.NewGuid();
            try
            {
                try
                {
                    created = await _server.CreateSessionAsync(request, key, cancellationToken).ConfigureAwait(false);
                }
                catch (ServerApiException ex) when (ex.IsRetryable)
                {
                    _logger.LogWarning("Server unreachable ({Code}); creating session offline", ex.Code);
                    (created, pending) = await CreateOfflineAsync(request, key, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                _state = SessionState.Idle;
                throw;
            }

            await ActivateCoreAsync(created, pending, cancellationToken).ConfigureAwait(false);
            return Snapshot()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PlaySession> PauseAsync(string? reason, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = RequireSession();
            if (_state == SessionState.Paused)
            {
                throw IpcError.Conflict("Session is already paused", "alreadyPaused").ToException();
            }

            if (_state != SessionState.Active)
            {
                throw IpcError.SessionNotActive().ToException();
            }

            var offline = _pendingCreate is not null;
            if (!offline)
            {
                try
                {
                    await AdoptAnswerAsync(await _server.PauseSessionAsync(session.Id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                }
                catch (ServerApiException ex) when (ex.IsRetryable)
                {
                    _logger.LogWarning("Pause not confirmed by server ({Code}); applying locally", ex.Code);
                    offline = true;
                }
            }

            _timer.Pause();
            var now = _clock.UtcNow;
            _session = _session! with { State = SessionState.Paused, PausedAt = now };
            _state = SessionState.Paused;
            _logger.LogInformation("Session {SessionId} paused ({Reason})", session.Id, reason ?? "user");
            await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
            await RecordAsync(SessionEvent.Of(session.Id, SessionEventType.Paused, now), offline, cancellationToken).ConfigureAwait(false);
            return Snapshot()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PlaySession> ResumeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = RequireSession();
            if (_state != SessionState.Paused)
            {
                throw IpcError.Conflict("Session is not paused", "notPaused").ToException();
            }

            var offline = _pendingCreate is not null;
            if (!offline)
            {
                try
                {
                    await AdoptAnswerAsync(await _server.ResumeSessionAsync(session.Id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                }
                catch (ServerApiException ex) when (ex.IsRetryable)
                {
                    _logger.LogWarning("Resume not confirmed by server ({Code}); applying locally", ex.Code);
                    offline = true;
                }
            }

            _timer.Resume();
            var now = _clock.UtcNow;
            _session = _session! with { State = SessionState.Active, PausedAt = null };
            _state = SessionState.Active;
            _logger.LogInformation("Session {SessionId} resumed", session.Id);
            await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
            await RecordAsync(SessionEvent.Of(session.Id, SessionEventType.Resumed, now), offline, cancellationToken).ConfigureAwait(false);
            return Snapshot()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Ends the session and settles it. <paramref name="cancellationToken"/> only stops the wait: the end that has begun goes
    /// on to its cleanup without the caller, whose pipe or WebSocket the end itself may close (the profile reset stops the Shell).
    /// </summary>
    public async Task<SessionEndResult> EndAsync(SessionEndReason reason, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await EndAndReleaseAsync(reason).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The rest of <see cref="EndAsync"/>; the caller has taken the gate, this releases it.</summary>
    private async Task<SessionEndResult> EndAndReleaseAsync(SessionEndReason reason)
    {
        try
        {
            _ = RequireSession();

            // A reason this agent does not know (a newer server's endSession) must not be echoed back in the end report.
            var known = reason == SessionEndReason.Unknown ? SessionEndReason.Admin : reason;
            return await EndCoreAsync(known, settleWithServer: true).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Finishes an end that began and did not complete: a session in <see cref="SessionState.Ending"/> with no grace running
    /// would otherwise stay open, its clock no longer able to end it. A no-op in any other state; called by the maintenance
    /// tick, online or not.
    /// </summary>
    public async Task FinishEndingAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is { } session && _state == SessionState.Ending && _graceCts is null)
            {
                _logger.LogWarning("Session {SessionId} was left ending; ending it now ({Reason})", session.Id, _endReason);
                _ = await EndCoreAsync(_endReason, settleWithServer: true).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PlaySession> ExtendAsync(int minutes, Guid? tariffId, Guid? idempotencyKey, CancellationToken cancellationToken)
    {
        if (minutes <= 0)
        {
            throw IpcError.Validation("minutes", "must be > 0").ToException();
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = RequireSession();
            if (_state is not (SessionState.Active or SessionState.Paused or SessionState.Locked or SessionState.Ending))
            {
                throw IpcError.SessionNotActive().ToException();
            }

            // The same press again (the Shell gave up waiting while the first one was still at it): already bought.
            if (idempotencyKey is { } repeated && _appliedExtends.Contains(repeated))
            {
                _logger.LogInformation("Session {SessionId}: extend {Key} repeated; already applied", session.Id, repeated);
                return Snapshot()!;
            }

            var key = idempotencyKey ?? Guid.NewGuid();
            var offline = _pendingCreate is not null;
            var costBefore = _session!.Cost;
            PlaySession? fromServer = null;
            if (!offline)
            {
                try
                {
                    fromServer = await _server.ExtendSessionAsync(session.Id, new SessionExtendRequest(minutes, tariffId), key, cancellationToken).ConfigureAwait(false);
                }
                catch (ServerApiException ex) when (ex.IsRetryable)
                {
                    _logger.LogWarning("Extend not confirmed by server ({Code}); applying locally", ex.Code);
                    offline = true;
                }
            }

            // Paid from here on: remembered and kept to the end whether or not the caller still waits.
            Money cost;
            if (fromServer is not null)
            {
                _timer.Extend(minutes * 60);
                await AdoptAnswerAsync(fromServer, CancellationToken.None).ConfigureAwait(false);
                cost = fromServer.Cost - costBefore;
            }
            else
            {
                if (session.IsOpenEnded)
                {
                    throw IpcError.Validation("minutes", "open-ended session cannot be extended offline").ToException();
                }

                var tariff = await FindTariffAsync(tariffId ?? session.TariffId, cancellationToken).ConfigureAwait(false)
                    ?? throw IpcError.NotFound("Tariff").ToException();
                minutes = tariff.IsPackage ? tariff.PackageMinutes ?? minutes : minutes;
                await CheckOfflineExtendAsync(session, tariff, minutes, cancellationToken).ConfigureAwait(false);
                cost = session.IsPrepaid ? tariff.PriceFor(minutes) : Money.Zero;
                await ChargeOfflineAsync(session.UserId, cost, CancellationToken.None).ConfigureAwait(false);
                _timer.Extend(minutes * 60);
                _session = session with { Cost = session.Cost + cost, TariffId = tariffId ?? session.TariffId };
            }

            _ = _appliedExtends.Add(key);
            if (_state == SessionState.Ending)
            {
                CancelGrace();
                _state = SessionState.Active;
                _session = _session! with { State = SessionState.Active };
            }

            var now = _clock.UtcNow;
            _logger.LogInformation("Session {SessionId} extended by {Minutes} min (cost {Cost})", session.Id, minutes, cost);
            await PersistCoreAsync(CancellationToken.None).ConfigureAwait(false);
            await RecordAsync(SessionEvent.Extended(session.Id, now, minutes, cost, _session!.TariffId, key), offline, CancellationToken.None).ConfigureAwait(false);
            return Snapshot()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task<PlaySession> LockAsync(string? reason, CancellationToken cancellationToken) => LockAsync(reason, null, cancellationToken);

    /// <inheritdoc />
    public async Task<PlaySession> LockAsync(string? reason, SessionLockedData? data, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = RequireSession();
            if (_state == SessionState.Locked)
            {
                return Snapshot()!;
            }

            if (_state is not (SessionState.Active or SessionState.Paused))
            {
                throw IpcError.SessionNotActive().ToException();
            }

            _stateBeforeLock = _state;
            bool stopClock = data?.ClockStopped == true && session.IsPrepaid && !session.IsOpenEnded;
            _timerPausedByLock = _state == SessionState.Active && (PauseTimerOnLock || stopClock);
            if (_timerPausedByLock)
            {
                _timer.Pause();
            }

            var now = _clock.UtcNow;
            _session = session with { State = SessionState.Locked, PausedAt = _timer.IsPaused ? (session.PausedAt ?? now) : null };
            _state = SessionState.Locked;
            _logger.LogInformation("Session {SessionId} locked ({Reason})", session.Id, reason ?? "user");
            await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
            var locked = data is null
                ? SessionEvent.Of(session.Id, SessionEventType.Locked, now)
                : new SessionEvent(session.Id, SessionEventType.Locked, now, JsonDefaults.ToElement(data with { ClockStopped = stopClock ? true : null }));
            await RecordAsync(locked, queue: true, cancellationToken).ConfigureAwait(false);
            return Snapshot()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<PlaySession> UnlockAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = RequireSession();
            if (_state != SessionState.Locked)
            {
                throw IpcError.Conflict("Session is not locked", "notLocked").ToException();
            }

            if (_timerPausedByLock)
            {
                _timer.Resume();
                _timerPausedByLock = false;
            }

            var restored = _stateBeforeLock == SessionState.Paused ? SessionState.Paused : SessionState.Active;
            if (_timer.IsExpired)
            {
                restored = SessionState.Ending;
            }

            var now = _clock.UtcNow;
            _session = session with { State = restored, PausedAt = restored == SessionState.Paused ? session.PausedAt ?? now : null };
            _state = restored;
            _logger.LogInformation("Session {SessionId} unlocked", session.Id);
            await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
            await RecordAsync(SessionEvent.Of(session.Id, SessionEventType.Unlocked, now), queue: true, cancellationToken).ConfigureAwait(false);
            return Snapshot()!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SessionEvent> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<SessionEvent>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        var key = Guid.NewGuid();
        _watchers[key] = channel;
        try
        {
            await foreach (var sessionEvent in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return sessionEvent;
            }
        }
        finally
        {
            _watchers.TryRemove(key, out _);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Tick -= OnTimerTick;
        _timer.Warning -= OnTimerWarning;
        _timer.Expired -= OnTimerExpired;
        CancelGrace();
        foreach (var watcher in _watchers.Values)
        {
            watcher.Writer.TryComplete();
        }

        _watchers.Clear();
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }

    #region Core (caller holds the gate)

    private PlaySession RequireSession() =>
        _session is { } session && _state.IsOpen() ? session : throw IpcError.SessionNotActive().ToException();

    private PlaySession? Snapshot()
    {
        var session = _session;
        if (session is null)
        {
            return null;
        }

        var left = _timer.SecondsLeft;
        DateTimeOffset? endsAt;
        if (session.IsOpenEnded)
        {
            endsAt = null;
        }
        else if (_timer.IsRunning && !_timer.IsPaused)
        {
            endsAt = _clock.UtcNow + TimeSpan.FromSeconds(Math.Max(left, 0));
        }
        else
        {
            endsAt = session.EndsAt;
        }

        return session with
        {
            State = _state,
            SecondsLeft = session.IsOpenEnded ? PlaySession.OpenEnded : left,
            SecondsUsed = _timer.SecondsUsed,
            EndsAt = endsAt,
            WarningsSent = _timer.WarningsSent,
        };
    }

    private async Task<(PlaySession Session, OfflineSessionCreate Pending)> CreateOfflineAsync(SessionCreateRequest request, Guid key, CancellationToken cancellationToken)
    {
        var offline = _settings.CurrentValue.Offline;
        if (!offline.Enabled || !offline.AllowNewSessions)
        {
            throw IpcError.AgentOffline().ToException();
        }

        // Pay-as-you-go and postpaid are billed by the server as the time runs, against a debt limit only it knows.
        if (!request.Prepaid)
        {
            throw IpcError.Conflict("Pay-as-you-go needs the club server", "offlineUnavailable").ToException();
        }

        // Without the tariff there is no price to check the balance against: a free session otherwise.
        var tariff = await FindTariffAsync(request.TariffId, cancellationToken).ConfigureAwait(false)
            ?? throw IpcError.NotFound("Tariff").ToException();
        var now = _clock.UtcNow;
        CheckTariffRules(tariff, now);
        var minutes = tariff.IsPackage ? tariff.PackageMinutes : request.Minutes;
        if (minutes is null or <= 0)
        {
            throw IpcError.Validation("minutes", "required").ToException();
        }

        if (!tariff.IsPackage)
        {
            if (minutes < Math.Max(1, tariff.MinMinutes))
            {
                throw IpcError.Validation("minutes", "min").ToException();
            }

            if (tariff.MaxMinutes is { } max && minutes > max)
            {
                throw IpcError.Validation("minutes", "max").ToException();
            }
        }

        var cap = Math.Max(1, offline.MaxOfflineMinutes);
        var budgetMinutes = Math.Min(minutes.Value, cap);

        // D-108: the minors' curfew from the cached player's date of birth — refused in the forbidden hours, and an offline
        // session (capped anyway) ends at their start instead of running into them.
        if (MinorCurfewMinutes(await _store.GetCachedUserAsync(request.UserId, cancellationToken).ConfigureAwait(false), offline.MinorCurfew, now)
            is { } untilCurfew)
        {
            if (untilCurfew <= 0)
            {
                throw IpcError.PolicyDenied("minorCurfew").ToException();
            }

            budgetMinutes = Math.Min(budgetMinutes, untilCurfew);
        }

        var cost = tariff.PriceFor(budgetMinutes);
        await ChargeOfflineAsync(request.UserId, cost, cancellationToken).ConfigureAwait(false);

        var id = request.ClientSessionId ?? Guid.NewGuid();
        var session = new PlaySession(
            id,
            request.UserId,
            request.PcId,
            SessionState.Active,
            now,
            now + TimeSpan.FromMinutes(budgetMinutes),
            null,
            request.TariffId,
            budgetMinutes * 60,
            0,
            cost,
            request.Prepaid,
            []);
        var pending = new OfflineSessionCreate(request with { StartedAt = now, ClientSessionId = id, Minutes = budgetMinutes }, key);
        _logger.LogInformation("Offline session {SessionId} created for {Minutes} min (cap {Cap})", id, budgetMinutes, cap);
        return (session, pending);
    }

    /// <summary>
    /// The limits of <see cref="CreateOfflineAsync"/> for minutes added while the server is away. They are refused rather than
    /// cut, as the server does: a shortened purchase would charge for minutes nobody asked for.
    /// </summary>
    private async Task CheckOfflineExtendAsync(PlaySession session, Tariff tariff, int minutes, CancellationToken cancellationToken)
    {
        var offline = _settings.CurrentValue.Offline;
        if (!offline.Enabled)
        {
            throw IpcError.AgentOffline().ToException();
        }

        var now = _clock.UtcNow;
        CheckTariffRules(tariff, now);
        var left = (int)Math.Ceiling(Math.Max(0, _timer.SecondsLeft) / 60.0);
        var bought = (Math.Max(0, _timer.SecondsLeft) + _timer.SecondsUsed) / 60;
        if (!tariff.IsPackage && tariff.MaxMinutes is { } max && bought + minutes > max)
        {
            throw IpcError.Validation("minutes", "max").ToException();
        }

        // offline.maxOfflineMinutes: the whole of a session made offline, what is still to play of one the server knows.
        if ((_pendingCreate is null ? left : bought) + minutes > Math.Max(1, offline.MaxOfflineMinutes))
        {
            throw IpcError.Conflict("No more offline time; the club server is needed", "offlineUnavailable").ToException();
        }

        // D-108: the time already bought plays out first, the new minutes after it.
        if (MinorCurfewMinutes(await _store.GetCachedUserAsync(session.UserId, cancellationToken).ConfigureAwait(false), offline.MinorCurfew, now)
            is { } untilCurfew && left + minutes > untilCurfew)
        {
            throw IpcError.PolicyDenied("minorCurfew").ToException();
        }
    }

    /// <summary>
    /// D-108 offline: for a cached member who is a minor on the PC's local date — or has no date of birth, never taken for
    /// an adult — while the club's curfew is on, the whole minutes left until the forbidden hours start (0 inside them);
    /// null when the curfew does not hold the player (an adult, a guest, the curfew off or unknown to this agent).
    /// </summary>
    public static int? MinorCurfewMinutes(User? user, MinorCurfewSettings curfew, DateTimeOffset now)
    {
        if (!curfew.Enabled || user is null || user.Role is not (UserRole.Member or UserRole.Vip))
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
        var today = DateOnly.FromDateTime(local.DateTime);
        if (DateOnly.TryParseExact(user.BirthDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var birth))
        {
            var age = today.Year - birth.Year - (today.Month < birth.Month || (today.Month == birth.Month && today.Day < birth.Day) ? 1 : 0);
            if (age >= curfew.MinorAge)
            {
                return null;
            }
        }

        if (!TimeOnly.TryParseExact(curfew.From, "HH:mm", out var from) || !TimeOnly.TryParseExact(curfew.To, "HH:mm", out var to) || from == to)
        {
            return null;
        }

        var time = TimeOnly.FromDateTime(local.DateTime);
        var inside = from < to ? time >= from && time < to : time >= from || time < to;
        if (inside)
        {
            return 0;
        }

        var start = local.Date + from.ToTimeSpan();
        if (start <= local.DateTime)
        {
            start = start.AddDays(1);
        }

        return (int)Math.Floor((start - local.DateTime).TotalMinutes);
    }

    /// <summary>
    /// The tariff's own rules, as the server applies them at a purchase (§5.2 rules 6–7): its zones must include this PC's
    /// zone (<c>policyDenied {rule: tariffZone}</c>) and its windows the local time (<c>policyDenied {rule: tariffTime}</c>).
    /// </summary>
    private void CheckTariffRules(Tariff tariff, DateTimeOffset now)
    {
        var zone = _settings.CurrentValue.Zone ?? string.Empty;
        if (tariff.Zones.Count > 0 && !tariff.Zones.Contains(zone, StringComparer.OrdinalIgnoreCase))
        {
            throw IpcError.PolicyDenied("tariffZone").ToException();
        }

        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
        if (!tariff.IsValidFor(zone, local.DayOfWeek.ToWeekday(), TimeOnly.FromDateTime(local.DateTime)))
        {
            throw IpcError.PolicyDenied("tariffTime").ToException();
        }
    }

    /// <summary>
    /// An offline purchase against the balance cached for the player (no going below zero without the server): refused
    /// with <c>insufficientFunds</c>, or <c>conflict {reason: offlineUnavailable}</c> when no balance is known; taken from
    /// the cached balance otherwise — the bonus account first (D-106) — so the next offline purchase sees what is left. The
    /// server charges the wallet itself when the session is replayed.
    /// </summary>
    private async Task ChargeOfflineAsync(Guid userId, Money cost, CancellationToken cancellationToken)
    {
        if (!cost.IsPositive)
        {
            return;
        }

        var cached = await _store.GetCachedUserAsync(userId, cancellationToken).ConfigureAwait(false)
            ?? throw IpcError.Conflict("The player's balance is not known offline", "offlineUnavailable").ToException();
        if (!cached.Balance.IsSameCurrency(cost))
        {
            throw IpcError.Conflict("The player's balance is not known offline", "offlineUnavailable").ToException();
        }

        // Play time takes the bonus account first (D-106), as the server does when it replays the purchase.
        var bonus = cached.Bonus is { } b && b.IsSameCurrency(cost) && b.IsPositive ? b : Money.Zero with { Currency = cost.Currency };
        if (cached.Balance + bonus < cost)
        {
            throw IpcError.InsufficientFunds(cost, cached.Balance + bonus).ToException();
        }

        var fromBonus = bonus < cost ? bonus : cost;
        await _store.UpdateCachedBalanceAsync(userId, cached.Balance - (cost - fromBonus), bonus - fromBonus, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Offline charge of {Cost} taken from the cached balance of {UserId}", cost, userId);
    }

    private async Task ActivateCoreAsync(PlaySession session, OfflineSessionCreate? pending, CancellationToken cancellationToken)
    {
        CancelGrace();
        var state = session.State switch
        {
            SessionState.Paused => SessionState.Paused,
            SessionState.Locked => SessionState.Locked,
            _ => SessionState.Active,
        };
        _session = session with { State = state, PausedAt = state == SessionState.Active ? null : session.PausedAt ?? _clock.UtcNow };
        _pendingCreate = pending;
        _appliedExtends.Clear();
        _state = state;
        _stateBeforeLock = SessionState.Active;
        _timerPausedByLock = false;
        _timer.Start(session.SecondsLeft, session.IsOpenEnded, session.WarningsSent, Math.Max(0, session.SecondsUsed));
        if (state == SessionState.Paused)
        {
            _timer.Pause();
        }

        _lastChargedUsedSec = Math.Max(0, session.SecondsUsed);
        _logger.LogInformation("Session {SessionId} active for user {UserId}: {SecondsLeft}s left, prepaid={Prepaid}, offline={Offline}", session.Id, session.UserId, session.SecondsLeft, session.IsPrepaid, pending is not null);
        await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
        await RecordAsync(SessionEvent.Of(session.Id, SessionEventType.Started, session.StartedAt), pending is not null, cancellationToken).ConfigureAwait(false);
    }

    private async Task RestoreCoreAsync(StoredSession stored, CancellationToken cancellationToken)
    {
        var session = stored.Session;
        var now = _clock.UtcNow;
        var gap = (int)Math.Max(0, (now - stored.UpdatedAt).TotalSeconds);
        var left = session.SecondsLeft;
        var used = session.SecondsUsed;
        var timerWasRunning = session.State.IsTimerRunning() && !(session.State == SessionState.Locked && session.PausedAt is not null);
        if (timerWasRunning)
        {
            if (session.IsOpenEnded)
            {
                used += gap;
            }
            else
            {
                var consumed = Math.Min(gap, Math.Max(0, left));
                left = Math.Max(0, left - gap);
                used += consumed;
            }
        }

        var state = session.State switch
        {
            SessionState.Paused => SessionState.Paused,
            SessionState.Locked => SessionState.Locked,
            _ => SessionState.Active,
        };
        _session = session with { State = state, SecondsLeft = session.IsOpenEnded ? PlaySession.OpenEnded : left, SecondsUsed = used };
        _pendingCreate = stored.PendingCreate;
        _state = state;
        _stateBeforeLock = SessionState.Active;
        _timerPausedByLock = state == SessionState.Locked && session.PausedAt is not null;
        _timer.Start(left, session.IsOpenEnded, session.WarningsSent, used);
        if (state == SessionState.Paused || _timerPausedByLock)
        {
            _timer.Pause();
        }

        _lastChargedUsedSec = used;
        _logger.LogInformation("Restored session {SessionId} ({State}) after {Gap}s: {SecondsLeft}s left, offline={Offline}", session.Id, state, gap, left, _pendingCreate is not null);
        await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
        await PublishUpdatedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SyncCoreAsync(CancellationToken cancellationToken)
    {
        // The PC id lives in the agent tokens (registration); agent.json has none, so settings alone never synced.
        var pcId = _settings.CurrentValue.PcId ?? _tokens?.Agent?.PcId;
        if (pcId is null)
        {
            return;
        }

        if (_session is not null && _pendingCreate is { } pending)
        {
            try
            {
                var created = await _server.CreateSessionAsync(pending.Request, pending.IdempotencyKey, cancellationToken).ConfigureAwait(false);
                await AdoptCreatedAsync(created, cancellationToken).ConfigureAwait(false);
            }
            catch (ServerApiException ex) when (ex.IsRetryable || ex.Code == ErrorCode.SessionAlreadyActive)
            {
                // sessionAlreadyActive: usually this PC's previous session, ended offline, whose `ended` is still in the
                // outbox (a restart replays before any flush). The maintenance loop flushes first, then the replay passes;
                // ending the running game here would lose it unbilled.
                _logger.LogDebug("Offline session replay deferred: {Code}", ex.Code);
                return;
            }
            catch (ServerApiException ex)
            {
                _logger.LogError("Server rejected offline session {SessionId}: {Code} ({Message}); ending locally", _session.Id, ex.Code, ex.Message);
                await EndCoreAsync(SessionEndReason.Error, settleWithServer: false).ConfigureAwait(false);
                return;
            }
        }

        // The outbox before the server's view: an end or an extension made offline is not in that view until it is delivered.
        try
        {
            await _store.FlushAsync(_server, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerApiException ex)
        {
            _logger.LogWarning("Outbox flush failed: {Code}", ex.Code);
        }

        PlaySession? remote;
        try
        {
            remote = await _server.GetCurrentSessionAsync(pcId.Value, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerApiException ex) when (ex.IsRetryable)
        {
            _logger.LogDebug("Session sync deferred: {Code}", ex.Code);
            return;
        }

        await ReconcileCoreAsync(remote, cancellationToken).ConfigureAwait(false);
    }

    private async Task AdoptCreatedAsync(PlaySession created, CancellationToken cancellationToken)
    {
        var local = _session!;
        if (created.Id != local.Id)
        {
            await _store.RemapSessionAsync(local.Id, created.Id, cancellationToken).ConfigureAwait(false);
            _session = local with { Id = created.Id };
        }

        _pendingCreate = null;
        if (created.State is SessionState.Ended or SessionState.Idle)
        {
            _logger.LogWarning("Server reports offline session {SessionId} as already ended", created.Id);
            await EndCoreAsync(SessionEndReason.Admin, settleWithServer: false).ConfigureAwait(false);
            return;
        }

        await AdoptAnswerAsync(created, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Offline session accepted by server as {SessionId}", created.Id);
        await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
        await PublishUpdatedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ReconcileCoreAsync(PlaySession? remote, CancellationToken cancellationToken)
    {
        if (_pendingCreate is not null)
        {
            // Still offline-only; the server view is irrelevant until the create is replayed.
            return;
        }

        if (remote is null || !remote.State.IsOpen())
        {
            if (_session is not null && (remote is null || remote.Id == _session.Id))
            {
                _logger.LogInformation("Server has no open session {SessionId} for this PC; ending locally", _session.Id);
                await EndCoreAsync(SessionEndReason.Admin, settleWithServer: false).ConfigureAwait(false);
            }

            return;
        }

        if (_session is null)
        {
            if ((await _store.UndeliveredAsync(remote.Id, cancellationToken).ConfigureAwait(false)).Contains(SessionEventType.Ended))
            {
                // Ended here while the server was away (the flush is backing off): it must not come back on an empty PC.
                _logger.LogInformation("Server session {SessionId} has ended on this PC; its end is still in the outbox", remote.Id);
                return;
            }

            _logger.LogInformation("Adopting server session {SessionId}", remote.Id);
            await ActivateCoreAsync(remote, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (remote.Id != _session.Id)
        {
            _logger.LogWarning("Server session {RemoteId} differs from local {LocalId}; server wins", remote.Id, _session.Id);
            await EndCoreAsync(SessionEndReason.AgentRestart, settleWithServer: false).ConfigureAwait(false);
            await ActivateCoreAsync(remote, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await IsServerBehindAsync(remote.Id, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Session {SessionId}: the server's view waits for the outbox", remote.Id);
            return;
        }

        var moneyWarning = AdoptServerFields(remote);
        var now = _clock.UtcNow;
        if (remote.State == SessionState.Paused && _state == SessionState.Active)
        {
            _timer.Pause();
            _session = _session with { State = SessionState.Paused, PausedAt = remote.PausedAt ?? now };
            _state = SessionState.Paused;
            await RecordAsync(SessionEvent.Of(_session.Id, SessionEventType.Paused, now), queue: false, cancellationToken).ConfigureAwait(false);
        }
        else if (remote.State is (SessionState.Active or SessionState.Ending) && _state == SessionState.Paused)
        {
            _timer.Resume();
            _session = _session with { State = SessionState.Active, PausedAt = null };
            _state = SessionState.Active;
            await RecordAsync(SessionEvent.Of(_session.Id, SessionEventType.Resumed, now), queue: false, cancellationToken).ConfigureAwait(false);
        }

        if (_state == SessionState.Ending && !_timer.IsExpired)
        {
            CancelGrace();
            _state = SessionState.Active;
            _session = _session with { State = SessionState.Active };
        }

        await PersistCoreAsync(cancellationToken).ConfigureAwait(false);
        await PublishUpdatedAsync(cancellationToken).ConfigureAwait(false);
        if (moneyWarning is { } minutes && _state.IsTimerRunning())
        {
            // The server already counted this postpaid mark (D-109): the Shell is told, the server is not told again.
            _logger.LogInformation("Session {SessionId}: money for {MinutesLeft} min left", _session.Id, minutes);
            await RecordAsync(SessionEvent.Warning(_session.Id, now, minutes), queue: false, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The clock of session <paramref name="id"/> was changed here (extended, paused, resumed) and the server does not know
    /// yet: taking its remaining time would wipe minutes the player has paid for.
    /// </summary>
    private async Task<bool> IsServerBehindAsync(Guid id, CancellationToken cancellationToken) =>
        (await _store.UndeliveredAsync(id, cancellationToken).ConfigureAwait(false))
            .Overlaps([SessionEventType.Extended, SessionEventType.Paused, SessionEventType.Resumed]);

    /// <summary><see cref="AdoptServerFields"/>, unless the server's figures are behind this PC's (<see cref="IsServerBehindAsync"/>).</summary>
    private async Task AdoptAnswerAsync(PlaySession fromServer, CancellationToken cancellationToken)
    {
        if (!await IsServerBehindAsync(fromServer.Id, cancellationToken).ConfigureAwait(false))
        {
            _ = AdoptServerFields(fromServer);
        }
    }

    /// <summary>
    /// Takes billing fields and the server's remaining time (drift correction) for the current session. Returns the minutes
    /// of a postpaid money mark the server just reached (<see cref="SessionTimer.AdoptServerWarnings"/>), or null.
    /// </summary>
    private int? AdoptServerFields(PlaySession fromServer)
    {
        var local = _session!;
        if (fromServer.IsOpenEnded != local.IsOpenEnded)
        {
            _timer.Start(fromServer.SecondsLeft, fromServer.IsOpenEnded, fromServer.WarningsSent, Math.Max(_timer.SecondsUsed, fromServer.SecondsUsed));
            if (_state == SessionState.Paused || _timerPausedByLock)
            {
                _timer.Pause();
            }
        }
        else if (!fromServer.IsOpenEnded)
        {
            _timer.Resync(fromServer.SecondsLeft, _clock.UtcNow);
        }

        var moneyWarning = fromServer.IsOpenEnded ? _timer.AdoptServerWarnings(fromServer.WarningsSent ?? []) : null;

        _session = local with
        {
            UserId = fromServer.UserId,
            TariffId = fromServer.TariffId,
            IsPrepaid = fromServer.IsPrepaid,
            Cost = fromServer.Cost,
            SecondsLeft = fromServer.SecondsLeft,
            StartedAt = fromServer.StartedAt,
        };
        return moneyWarning;
    }

    /// <summary>
    /// Ends the session. From here on nothing a caller does stops it: the server gets <see cref="EndServerBudget"/>, whatever
    /// it answers or fails with the session is closed here (settled through the outbox when not by the server), and the
    /// cleanup runs to its end.
    /// </summary>
    private async Task<SessionEndResult> EndCoreAsync(SessionEndReason reason, bool settleWithServer)
    {
        CancelGrace();
        _state = SessionState.Ending;
        _endReason = reason;
        using var budget = new CancellationTokenSource(EndServerBudget);
        if (settleWithServer && _pendingCreate is { } pending)
        {
            // Last chance to get an offline-created session onto the server before it is settled.
            try
            {
                var created = await _server.CreateSessionAsync(pending.Request, pending.IdempotencyKey, budget.Token).ConfigureAwait(false);
                var current = _session!;
                if (created.Id != current.Id)
                {
                    await _store.RemapSessionAsync(current.Id, created.Id, CancellationToken.None).ConfigureAwait(false);
                    _session = current with { Id = created.Id };
                }

                _pendingCreate = null;
            }
            catch (Exception ex)
            {
                // Kept as a finished offline session below and replayed (create + end) once the server is back.
                _logger.LogWarning("Offline session {SessionId} could not be replayed before ending: {Message}", _session!.Id, ex.Message);
            }
        }

        var session = _session!;
        var now = _clock.UtcNow;
        var used = _timer.SecondsUsed;
        var local = new SessionEndResult(
            Snapshot()! with { State = SessionState.Ended, PausedAt = null },
            session.IsPrepaid ? Money.Zero with { Currency = session.Cost.Currency } : session.Cost,
            Money.Zero with { Currency = session.Cost.Currency });
        var result = local;
        var pendingCreate = _pendingCreate;
        var wasPending = pendingCreate is not null;
        var offline = wasPending || !settleWithServer;
        if (!offline)
        {
            try
            {
                result = await _server.EndSessionAsync(session.Id, new SessionEndReport(reason, used, now), budget.Token).ConfigureAwait(false);
            }
            catch (ServerApiException ex) when (ex.Code == ErrorCode.SessionNotActive)
            {
                _logger.LogInformation("Session {SessionId} already ended server-side", session.Id);
            }
            catch (ServerApiException ex) when (ex.IsRetryable)
            {
                _logger.LogWarning("End not confirmed by server ({Code}); settling offline", ex.Code);
                offline = true;
            }
            catch (ServerApiException ex) when (ex.IsAuthFailure)
            {
                // A refused token (the player's expired, the session moved to another PC) must not leave the session
                // ending forever: its end goes through the outbox, posted with the agent token, which the server applies.
                _logger.LogWarning("End of session {SessionId} refused ({Code} {Reason}); settling through the outbox", session.Id, ex.Code, ex.Reason);
                offline = true;
            }
            catch (Exception ex)
            {
                // Out of time, a broken answer, an error nobody expected: the same, or the session would never end.
                _logger.LogError(ex, "End of session {SessionId} failed; settling through the outbox", session.Id);
                offline = true;
            }
        }

        _timer.Stop();
        var final = result.Session with { State = SessionState.Ended, SecondsUsed = Math.Max(result.Session.SecondsUsed, used), PausedAt = null };
        result = result with { Session = final };
        _session = null;
        _pendingCreate = null;
        _timerPausedByLock = false;
        _state = SessionState.Idle;
        _logger.LogInformation("Session {SessionId} ended ({Reason}): used={SecondsUsed}s charged={Charged} refunded={Refunded} offline={Offline}", final.Id, reason, final.SecondsUsed, result.Charged, result.Refunded, offline);

        try
        {
            if (settleWithServer && pendingCreate is not null)
            {
                // Played while the server was unreachable and never seen by it: without this the play would be free.
                await _store.QueueFinishedAsync(pendingCreate, new SessionEndReport(reason, final.SecondsUsed, now), CancellationToken.None).ConfigureAwait(false);
            }

            await _store.ClearSessionAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A disk that cannot be written must not keep the player's games and accounts open for the next one.
            _logger.LogError(ex, "The end of session {SessionId} ({SecondsUsed}s used) was not saved in the offline store", final.Id, final.SecondsUsed);
        }

        var ended = SessionEvent.Ended(final.Id, now, reason);
        if (offline && !wasPending && settleWithServer)
        {
            await EnqueueAsync(ended, CancellationToken.None).ConfigureAwait(false);
        }

        Raise(ended);
        foreach (var sink in _sinks)
        {
            try
            {
                await sink.PublishAsync(ended, CancellationToken.None).ConfigureAwait(false);
                await sink.PublishSessionEndedAsync(new SessionEndedEvent(final, reason, result.Charged), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Session sink {Sink} failed on ended", sink.GetType().Name);
            }
        }

        if (_cleanup is not null)
        {
            try
            {
                var report = await _cleanup.RunAsync(reason, CancellationToken.None).ConfigureAwait(false);
                if (!report.Ok)
                {
                    _logger.LogWarning("Session cleanup finished with {Errors} error(s) in {Duration}", report.Errors.Count, report.Duration);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Session cleanup failed");
            }
        }

        return result;
    }

    private Task PersistCoreAsync(CancellationToken cancellationToken)
    {
        _lastPersistAt = _clock.GetTimestamp();
        var snapshot = Snapshot();
        return snapshot is null ? Task.CompletedTask : _store.SaveSessionAsync(snapshot, _pendingCreate, cancellationToken);
    }

    private async Task<Tariff?> FindTariffAsync(Guid tariffId, CancellationToken cancellationToken)
    {
        var known = _tariffs.FirstOrDefault(t => t.Id == tariffId);
        if (known is not null)
        {
            return known;
        }

        if (_tariffsFetched && _clock.GetElapsedTime(_tariffsFetchedAt) < TariffRefreshInterval)
        {
            return null;
        }

        try
        {
            var response = await _server.GetTariffsAsync(_settings.CurrentValue.Zone, _tariffsEtag, cancellationToken).ConfigureAwait(false);
            _tariffsFetched = true;
            _tariffsFetchedAt = _clock.GetTimestamp();
            if (!response.NotModified && response.Value is not null)
            {
                _tariffs = response.Value.Items;
                _tariffsEtag = response.ETag;
            }
        }
        catch (ServerApiException ex)
        {
            _logger.LogDebug("Tariff lookup failed: {Code}", ex.Code);
            _tariffsFetched = true;
            _tariffsFetchedAt = _clock.GetTimestamp();
        }

        if (_tariffs.Count == 0)
        {
            // Started without the server: the copy wallet.tariffs keeps on disk for the Shell.
            _tariffs = LoadCachedTariffs();
        }

        return _tariffs.FirstOrDefault(t => t.Id == tariffId);
    }

    private IReadOnlyList<Tariff> LoadCachedTariffs()
    {
        var path = Path.Combine(_settings.CurrentValue.CacheDir, TariffsCacheFileName);
        try
        {
            return StateFile.Read(path, static bytes => JsonDefaults.Deserialize<TariffsResponse>(bytes), _logger) is { } cached ? cached.Items : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Cached tariffs at {Path} not read", path);
            return [];
        }
    }

    #endregion

    #region Publishing

    private async Task RecordAsync(SessionEvent sessionEvent, bool queue, CancellationToken cancellationToken)
    {
        if (queue)
        {
            await EnqueueAsync(sessionEvent, cancellationToken).ConfigureAwait(false);
        }

        Raise(sessionEvent);
        var snapshot = Snapshot();
        foreach (var sink in _sinks)
        {
            try
            {
                await sink.PublishAsync(sessionEvent, cancellationToken).ConfigureAwait(false);
                if (snapshot is not null)
                {
                    await sink.PublishSessionUpdatedAsync(snapshot, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Session sink {Sink} failed on {EventType}", sink.GetType().Name, sessionEvent.Type);
            }
        }
    }

    private async Task PublishUpdatedAsync(CancellationToken cancellationToken)
    {
        var snapshot = Snapshot();
        if (snapshot is null)
        {
            return;
        }

        foreach (var sink in _sinks)
        {
            try
            {
                await sink.PublishSessionUpdatedAsync(snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Session sink {Sink} failed on update", sink.GetType().Name);
            }
        }
    }

    private async Task EnqueueAsync(SessionEvent sessionEvent, CancellationToken cancellationToken)
    {
        try
        {
            await _store.EnqueueEventAsync(sessionEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to queue {EventType} for session {SessionId}", sessionEvent.Type, sessionEvent.SessionId);
        }
    }

    private void Raise(SessionEvent sessionEvent)
    {
        try
        {
            Changed?.Invoke(this, sessionEvent);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Session Changed handler failed");
        }

        foreach (var watcher in _watchers.Values)
        {
            watcher.Writer.TryWrite(sessionEvent);
        }
    }

    #endregion

    #region Timer callbacks (run outside the gate; take it themselves)

    private void OnTimerTick(object? sender, SessionTick tick)
    {
        if (_disposed || _session is null)
        {
            return;
        }

        var persistDue = _clock.GetElapsedTime(_lastPersistAt) >= TimeSpan.FromSeconds(Math.Max(1, _settings.CurrentValue.Session.PersistIntervalSec));
        // The cost of a session the server knows is the server's (session.updated, heartbeat): its day rate and the
        // player's discount are not in the tariff's list price, so a local sum drifted from what is charged. Only a session
        // the server has not seen yet keeps a local estimate at list price.
        var chargeDue = !_session.IsPrepaid
            && _pendingCreate is not null
            && PostpaidChargeIntervalMinutes > 0
            && _state.IsTimerRunning()
            && tick.SecondsUsed - _lastChargedUsedSec >= PostpaidChargeIntervalMinutes * 60;
        if (!persistDue && !chargeDue)
        {
            return;
        }

        Fire(() => TickCoreAsync(chargeDue));
    }

    private async Task TickCoreAsync(bool chargeDue)
    {
        // A mutation in flight persists on its own; skip rather than queue behind it.
        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (_session is null)
            {
                return;
            }

            if (chargeDue && !_session.IsPrepaid && _pendingCreate is not null && _state.IsTimerRunning())
            {
                var used = _timer.SecondsUsed;
                var minutes = PostpaidChargeIntervalMinutes;
                var intervals = (used - _lastChargedUsedSec) / (minutes * 60);
                if (intervals > 0)
                {
                    var tariff = await FindTariffAsync(_session.TariffId, CancellationToken.None).ConfigureAwait(false);
                    _lastChargedUsedSec += intervals * minutes * 60;
                    if (tariff is not null)
                    {
                        var amount = tariff.PriceFor(intervals * minutes);
                        _session = _session with { Cost = _session.Cost + amount };
                        await RecordAsync(SessionEvent.Charged(_session.Id, _clock.UtcNow, amount), queue: true, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            await PersistCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnTimerWarning(object? sender, int minutesLeft)
    {
        Fire(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_session is null || !_state.IsTimerRunning())
                {
                    return;
                }

                _logger.LogInformation("Session {SessionId}: {MinutesLeft} min left", _session.Id, minutesLeft);
                await PersistCoreAsync(CancellationToken.None).ConfigureAwait(false);
                await RecordAsync(SessionEvent.Warning(_session.Id, _clock.UtcNow, minutesLeft), queue: true, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    private void OnTimerExpired(object? sender, EventArgs e)
    {
        Fire(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_session is null || _session.IsOpenEnded || !_state.IsTimerRunning() || _state == SessionState.Ending)
                {
                    return;
                }

                await BeginTimeUpGraceCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    /// <summary>
    /// Time is up: the session goes to <see cref="SessionState.Ending"/>, the player gets the last warning, and it ends
    /// after <c>session.graceSec</c> (caller holds the gate and checked the session is open and timed).
    /// </summary>
    private async Task BeginTimeUpGraceCoreAsync()
    {
        var session = _session!;
        var grace = TimeSpan.FromSeconds(Math.Max(0, _settings.CurrentValue.Session.GraceSec));
        _logger.LogInformation("Session {SessionId} time is up; grace {Grace}", session.Id, grace);
        if (_state == SessionState.Locked)
        {
            _stateBeforeLock = SessionState.Active;
        }

        _state = SessionState.Ending;
        _session = session with { State = SessionState.Ending };
        await PersistCoreAsync(CancellationToken.None).ConfigureAwait(false);
        await RecordAsync(SessionEvent.Warning(session.Id, _clock.UtcNow, 0), queue: true, CancellationToken.None).ConfigureAwait(false);
        CancelGrace();
        _graceCts = new CancellationTokenSource();
        _ = GraceThenEndAsync(grace, _graceCts.Token);
    }

    private async Task GraceThenEndAsync(TimeSpan grace, CancellationToken cancellationToken)
    {
        try
        {
            await _clock.Delay(grace, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_session is null || _state != SessionState.Ending || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await EndCoreAsync(SessionEndReason.TimeUp, settleWithServer: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Ending expired session failed");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void CancelGrace()
    {
        var cts = _graceCts;
        _graceCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }

        cts.Dispose();
    }

    private void Fire(Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Disposed while a callback was in flight.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Session timer callback failed");
            }
        });
    }

    #endregion
}
