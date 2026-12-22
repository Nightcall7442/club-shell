using System.Runtime.Versioning;
using ClubShell.Agent.AntiCheat;
using ClubShell.Agent.Games;
using ClubShell.Agent.Ipc;
using ClubShell.Agent.Policy;
using ClubShell.Agent.Server;
using ClubShell.Agent.Session;
using ClubShell.Agent.Storage;
using ClubShell.Agent.Users;
using ClubShell.Agent.Watchdog;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Users;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Http;
using ClubShell.Core.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClubShell.Agent;

/// <summary>Health snapshot of the Agent, for <c>--check-config</c> style diagnostics and telemetry.</summary>
/// <param name="Ready">The startup sequence completed.</param>
/// <param name="PcId">Assigned PC id, when registered.</param>
/// <param name="Connectivity">Server connectivity.</param>
/// <param name="PipeListening">The IPC pipe server is accepting connections.</param>
/// <param name="ShellConnected">The Shell is connected over the pipe.</param>
/// <param name="ShellState">Watchdog state.</param>
/// <param name="KioskProvisioned">The kiosk account is provisioned.</param>
/// <param name="PolicyApplied">A policy has been applied.</param>
/// <param name="OfflineQueue">Events waiting in the offline outbox.</param>
public sealed record AgentStatus(
    bool Ready,
    Guid? PcId,
    ConnectivityState Connectivity,
    bool PipeListening,
    bool ShellConnected,
    ShellState ShellState,
    bool KioskProvisioned,
    bool PolicyApplied,
    int OfflineQueue);

/// <summary>
/// Orchestrates the Agent startup sequence (ARCHITECTURE.md §6.1) and runs the periodic self-health / offline-flush
/// loop. The individual long-running loops (pipe server, server connection, heartbeat, telemetry, power scheduler,
/// storage mount, anti-cheat, updater, shell watchdog) are their own hosted services; this worker is registered last
/// so every dependency is constructed, then it performs the steps that no hosted loop owns — identity, a kiosk
/// provisioning retry (the first attempt is the <c>TempUserProvisioner</c> hosted start), the initial policy apply,
/// session restore, and the online maintenance loop. Each step is bounded by a
/// timeout, retried where it makes sense, and logged; the subsystems degrade gracefully when a step is still pending.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentWorker : BackgroundService
{
    private static readonly TimeSpan ProvisionTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PolicyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SessionRestoreTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GamesLoadTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GamesReadoptTimeout = TimeSpan.FromMinutes(1);

    // Logging the kiosk user off, deleting the profile, relaunching the Shell and waiting for the profile to come
    // back so the preserved anti-cheat directories can be restored — around a minute on a healthy PC.
    private static readonly TimeSpan DirtyResetTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan StepRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(15);

    /// <summary>Pause after a failed kiosk password rotation before the tick tries it again.</summary>
    private static readonly TimeSpan RotationRetryPause = TimeSpan.FromMinutes(5);

    private DateTimeOffset _nextRotationAttempt;
    private const int MaxStepAttempts = 3;

    private readonly Hwid _hwid;
    private readonly TempUserProvisioner _provisioner;
    private readonly IProfileResetTrigger _profileReset;
    private readonly PolicyStore _policyStore;
    private readonly IPolicyEnforcer _policy;
    private readonly SessionManager _sessions;
    private readonly OfflineSessionStore _store;
    private readonly IServerClient _server;
    private readonly ServerConnection _connection;
    private readonly Ipc.PipeServer _pipe;
    private readonly ShellWatchdog _watchdog;
    private readonly GamesShareMounter _share;
    private readonly GameLibrary _games;
    private readonly IAgentEventSink _events;
    private readonly TelemetryBus _telemetry;
    private readonly ShellUserContext _users;
    private readonly IIpcEventPublisher _publisher;
    private readonly IClock _clock;
    private readonly SettingsLoader _settingsLoader;
    private readonly ILogger<AgentWorker> _logger;
    private readonly SignInGuard? _signIn;
    private readonly SignedInUserStore? _signedIn;
    private readonly Saves.IPlayerSaves? _saves;
    private readonly Users.AccountPrefsSync? _accountPrefs;
    private readonly SignInRestoreGate? _restoreGate;
    private readonly Games.IGameReadoption? _readoption;
    private readonly Users.KioskSelfHeal? _kioskHeal;

    private volatile bool _ready;
    private Guid _persistedPcId;

    /// <summary>Creates the worker.</summary>
    public AgentWorker(
        Hwid hwid,
        TempUserProvisioner provisioner,
        IProfileResetTrigger profileReset,
        PolicyStore policyStore,
        IPolicyEnforcer policy,
        SessionManager sessions,
        OfflineSessionStore store,
        IServerClient server,
        ServerConnection connection,
        Ipc.PipeServer pipe,
        ShellWatchdog watchdog,
        GamesShareMounter share,
        GameLibrary games,
        IAgentEventSink events,
        TelemetryBus telemetry,
        ShellUserContext users,
        IIpcEventPublisher publisher,
        IClock clock,
        SettingsLoader settingsLoader,
        ILogger<AgentWorker> logger,
        SignInGuard? signIn = null,
        SignedInUserStore? signedIn = null,
        Saves.IPlayerSaves? saves = null,
        Users.AccountPrefsSync? accountPrefs = null,
        SignInRestoreGate? restoreGate = null,
        Games.IGameReadoption? readoption = null,
        Users.KioskSelfHeal? kioskHeal = null)
    {
        _kioskHeal = kioskHeal;
        _restoreGate = restoreGate;
        _readoption = readoption;
        ArgumentNullException.ThrowIfNull(hwid);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(profileReset);
        ArgumentNullException.ThrowIfNull(policyStore);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(pipe);
        ArgumentNullException.ThrowIfNull(watchdog);
        ArgumentNullException.ThrowIfNull(share);
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(settingsLoader);
        ArgumentNullException.ThrowIfNull(logger);

        _hwid = hwid;
        _provisioner = provisioner;
        _profileReset = profileReset;
        _policyStore = policyStore;
        _policy = policy;
        _sessions = sessions;
        _store = store;
        _server = server;
        _connection = connection;
        _pipe = pipe;
        _watchdog = watchdog;
        _share = share;
        _games = games;
        _events = events;
        _telemetry = telemetry;
        _users = users;
        _publisher = publisher;
        _clock = clock;
        _settingsLoader = settingsLoader;
        _logger = logger;
        _signIn = signIn;
        _signedIn = signedIn;
        _saves = saves;
        // Taken here so it follows the signed-in player from the start, the sign-in restored after a restart included (D-86).
        _accountPrefs = accountPrefs;
    }

    /// <summary><see langword="true"/> once the startup sequence completed.</summary>
    public bool IsReady => _ready;

    /// <summary>Current health snapshot (never throws).</summary>
    public AgentStatus Snapshot() => new(
        _ready,
        _connection.PcId,
        _connection.Connectivity,
        // The pipe server is a hosted BackgroundService; if its accept loop faulted the host would be stopping, so
        // while this worker runs the pipe is listening. A named pipe means it is configured.
        _pipe.PipeName is { Length: > 0 },
        _pipe.IsShellConnected,
        _watchdog.Status,
        _provisioner.IsProvisioned,
        _policy.Current is not null,
        SafeQueueDepth());

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        AgentSettings settings = _settingsLoader.Current;
        _logger.LogInformation(
            "ClubShell Agent {Version} starting (pc {PcName}, zone {Zone}, offline {Offline})",
            ClubShellVersion.Current,
            settings.PcName ?? Environment.MachineName,
            settings.Zone ?? "-",
            settings.Offline.Enabled);

        try
        {
            try
            {
                await StartupSequenceAsync(stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                // A start that failed before the restore must not keep auth.status waiting (D-100).
                _restoreGate?.Complete();
            }

            _ready = true;
            _logger.LogInformation("Agent ready");
            await MaintenanceLoopAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Agent worker stopped unexpectedly");
            throw;
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Agent stopping");
        try
        {
            if (_connection.IsOnline)
            {
                await FlushOutboxAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Final offline flush on shutdown failed");
        }

        if (_accountPrefs is not null)
        {
            // A theme picked a second before an update must not be lost: the save under way finishes, briefly.
            await Task.WhenAny(_accountPrefs.WhenIdleAsync(), Task.Delay(TimeSpan.FromSeconds(3), cancellationToken)).ConfigureAwait(false);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- startup ---------------------------------------------------------------------------

    private async Task StartupSequenceAsync(CancellationToken cancellationToken)
    {
        // 1. Identity / hardware id.
        try
        {
            string hwid = await _hwid.GetAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Hardware id starts with {HwidPrefix}", Hwid.LogPrefix(hwid));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Hardware id could not be computed; a fallback id will be used");
        }

        // 2. Kiosk user provisioning (§6.1 step 9) already ran as the first hosted service (TempUserProvisioner.StartAsync,
        //    before the pipe server); retry here only when that attempt failed.
        if (!_provisioner.IsProvisioned)
        {
            await RunStepAsync(
                "kiosk-provision",
                async ct => await _provisioner.ProvisionAsync(ct).ConfigureAwait(false),
                ProvisionTimeout,
                critical: false,
                cancellationToken).ConfigureAwait(false);
        }

        // 3. Policy: cache/file first (§6.1 step 7); the server copy is picked up later by the heartbeat.
        // D-119: what kiosk mode looked like while the Agent was down (a failed self-update), put right by the policy below.
        _kioskHeal?.Inspect();
        await RunStepAsync("policy-apply", ApplyInitialPolicyAsync, PolicyTimeout, critical: false, cancellationToken).ConfigureAwait(false);
        if (_kioskHeal is not null)
        {
            await _kioskHeal.HealAsync(cancellationToken).ConfigureAwait(false);
        }

        _policyStore.Watch();

        // 4/5. GamesShareMounter and ServerConnection are hosted services already running; log their state only.
        _logger.LogInformation("Games share: {State}", _share.OwnedByDisklessHelper ? "managed by " + GamesShareMounter.DisklessHelperServiceName : _share.IsEnabled ? (_share.IsMounted ? "mounted" : "mounting") : "disabled");

        // 6. Restore the persisted session (§6.1 step 6 equivalent; timer resumes from persisted endsAt).
        await RunStepAsync(
            "session-restore",
            ct => _sessions.RestoreAsync(ct),
            SessionRestoreTimeout,
            critical: false,
            cancellationToken).ConfigureAwait(false);

        // 6a. The player of that session, still signed in (G2): restored only when the session is still theirs.
        bool restored = false;
        if (_signedIn is not null)
        {
            try
            {
                restored = _signedIn.Restore();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Saved sign-in could not be restored");
            }
        }

        // D-100: auth.status answers now; a Shell that asked meanwhile (it reconnects before the restore is done) is told
        // with a session.updated, on which it reads auth.status again.
        _restoreGate?.Complete();
        if (restored && _sessions.Current is { } restoredSession)
        {
            try
            {
                await _publisher.PublishAsync(IpcMessages.Events.SessionUpdated, restoredSession, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "session.updated after the sign-in restore was not published");
            }
        }

        // 6a'. That player's saves, still with the helper (SHELL_CHANGES 91): taken back without a new attach, or — nobody's
        //      session goes on — collected now.
        try
        {
            _saves?.RestoreAfterStart(_users.User);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Saves attachment could not be restored");
        }

        // 6b. Game catalogue (§7.3): the cached copy, then the server's. Nothing else loads it at start: without this step
        //     the Shell's Games screen was empty after every restart until the catalogue changed on the server.
        await RunStepAsync("games-load", _games.LoadAsync, GamesLoadTimeout, critical: false, cancellationToken).ConfigureAwait(false);

        // 6c. D-99: the games the previous Agent followed (an update or a crash restarted it) still run — their jobs no
        //     longer die with the Agent. Taken back after the session and the catalogue, so time-up and "close game"
        //     reach them again and the Shell's games.running shows them.
        if (_readoption is { } readoption)
        {
            await RunStepAsync("games-readopt", async ct => _ = await readoption.ReadoptAsync(ct).ConfigureAwait(false), GamesReadoptTimeout, critical: false, cancellationToken).ConfigureAwait(false);
        }

        // 7. Profile hygiene (§6.1 step 9): a session that never closed cleanly leaves the previous player's profile
        //    on disk. Runs after the restore so a session that is still legitimately open is left alone.
        await RunStepAsync(
            "profile-dirty-reset",
            _profileReset.ResetIfDirtyAsync,
            DirtyResetTimeout,
            critical: false,
            cancellationToken).ConfigureAwait(false);

        // 8. Prepare the offline store so the maintenance loop can flush.
        try
        {
            await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Offline store initialization failed");
        }
    }

    private async Task ApplyInitialPolicyAsync(CancellationToken cancellationToken)
    {
        var (policy, source) = await _policyStore.LoadAsync(force: false, cancellationToken).ConfigureAwait(false);
        var result = await _policy.ApplyAsync(policy, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "Policy v{Version} from {Source} applied={Applied} changed=[{Changed}] errors={Errors}",
            policy.Version,
            source,
            result.Applied,
            string.Join(", ", result.Changed),
            result.Errors.Count);
    }

    private async Task RunStepAsync(string name, Func<CancellationToken, Task> step, TimeSpan timeout, bool critical, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxStepAttempts; attempt++)
        {
            using var timed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timed.CancelAfter(timeout);
            long started = _clock.GetTimestamp();
            try
            {
                await step(timed.Token).ConfigureAwait(false);
                _logger.LogInformation("Startup step {Step} completed in {ElapsedMs} ms", name, (int)_clock.GetElapsedTime(started).TotalMilliseconds);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Startup step {Step} timed out after {Timeout}s (attempt {Attempt}/{Max})", name, timeout.TotalSeconds, attempt, MaxStepAttempts);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Startup step {Step} failed (attempt {Attempt}/{Max})", name, attempt, MaxStepAttempts);
            }

            if (attempt < MaxStepAttempts)
            {
                await Task.Delay(StepRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            else if (critical)
            {
                throw new InvalidOperationException($"Startup step '{name}' did not complete after {MaxStepAttempts} attempts.");
            }
            else
            {
                _logger.LogWarning("Startup step {Step} did not complete; the subsystem will retry on its own schedule", name);
            }
        }
    }

    // ---- maintenance -----------------------------------------------------------------------

    private async Task MaintenanceLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(MaintenanceInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            // Each step on its own (SHELL_CHANGES 52): one that throws no longer skips the profile reset, the rescan, the
            // outbox and the health report behind it, every tick, for as long as it keeps failing.
            await TickStepAsync("user expiry", ExpireUserIfNeededAsync, cancellationToken).ConfigureAwait(false);
            await TickStepAsync("identity", PersistIdentityIfNeededAsync, cancellationToken).ConfigureAwait(false);
            // A kiosk password rotation due at start waited for auto-logon; it runs once the kiosk session exists. After a
            // failure it waits RotationRetryPause rather than hit SAM and LSA every tick.
            if (_clock.UtcNow >= _nextRotationAttempt
                && !await TickStepAsync("kiosk password rotation", async ct => _ = await _provisioner.RotateIfOwedAsync(ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
            {
                _nextRotationAttempt = _clock.UtcNow + RotationRetryPause;
            }

            // A reset owed but not paid at startup — the deletion failed, or the debt was incurred since — would
            // otherwise wait for the next Agent restart. Throttles itself; a no-op when nothing is owed.
            await TickStepAsync("profile reset", _profileReset.ResetIfDirtyAsync, cancellationToken).ConfigureAwait(false);
            // games.scanIntervalSec, and at once when the games disk mounts after startup (SHELL_CHANGES 31).
            await TickStepAsync("games rescan", async ct => _ = await _games.RescanIfDueAsync(ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            await TickStepAsync("session end", _sessions.FinishEndingAsync, cancellationToken).ConfigureAwait(false);
            if (_connection.IsOnline)
            {
                await TickStepAsync("outbox", FlushOutboxAsync, cancellationToken).ConfigureAwait(false);
                await TickStepAsync("session sync", _sessions.SyncWithServerAsync, cancellationToken).ConfigureAwait(false);
                if (_signIn is not null)
                {
                    // After the sync: an offline start is on the server by now, so its player's token can be asked for (D-100).
                    await TickStepAsync("offline sign-in upgrade", _signIn.UpgradeOfflineSignInAsync, cancellationToken).ConfigureAwait(false);
                }
            }

            await TickStepAsync("health", _ => { ReportHealth(); return Task.CompletedTask; }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One step of the maintenance tick; <see langword="false"/> when it failed (logged).</summary>
    private async Task<bool> TickStepAsync(string name, Func<CancellationToken, Task> step, CancellationToken cancellationToken)
    {
        try
        {
            await step(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent maintenance step {Step} failed", name);
            return false;
        }
    }

    /// <summary>
    /// IPC_PROTOCOL.md §8 <c>auth.expired{tokenExpired}</c>: the Agent-held user access token (or the offline grace
    /// window) has expired, so the player is signed out and the Shell returns to login. While the player has a session
    /// open here nothing happens: the server extends the token on every heartbeat of that session, and a real expiry
    /// comes back as <c>401 userToken</c>, which locks the session until the same player signs in again
    /// (<see cref="SignInGuard"/>).
    /// </summary>
    private async Task ExpireUserIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_signIn is not null)
        {
            await _signIn.ExpireIfDueAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_users.User is not { } user || _users.ExpiresAt is not { } expiresAt || expiresAt > _clock.UtcNow
            || (_sessions.State.IsOpen() && _sessions.Current?.UserId == user.Id) || !_users.Clear())
        {
            return;
        }

        _logger.LogInformation("Access token of user {UserId} expired at {ExpiresAt}; user context dropped", user.Id, expiresAt);
        await _publisher.PublishAsync(IpcMessages.Events.AuthExpired, new AuthExpired(AuthExpiredReason.TokenExpired), cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistIdentityIfNeededAsync(CancellationToken cancellationToken)
    {
        // ServerConnection stores the assigned pcId in its own identity file and the agent tokens, but several
        // subsystems (PolicyStore server load, config refresh) read it from agent.json via AgentSettings.PcId. Bridge
        // it once so a freshly registered PC starts pulling server policy/config instead of only cached copies.
        if (_connection.PcId is not { } pcId || pcId == _persistedPcId || pcId == _settingsLoader.Current.PcId)
        {
            return;
        }

        try
        {
            await _settingsLoader.SetPcIdentityAsync(pcId, _settingsLoader.Current.PcName, _settingsLoader.Current.Zone, cancellationToken).ConfigureAwait(false);
            _persistedPcId = pcId;
            _logger.LogInformation("Persisted PC identity {PcId} to agent.json", pcId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Persisting PC identity to agent.json failed");
        }
    }

    private async Task FlushOutboxAsync(CancellationToken cancellationToken)
    {
        OfflineFlushResult result = await _store.FlushAsync(_server, cancellationToken).ConfigureAwait(false);
        if (result.Sent == 0 && result.DeadLettered == 0)
        {
            return;
        }

        DateTimeOffset now = _clock.UtcNow;
        var payload = new OfflineQueueFlushedEvent(result.Sent, result.DeadLettered, result.OfflineFrom ?? now, result.OfflineTo ?? now);
        try
        {
            await _events.PublishAsync(AgentEvent.Of(AgentEventType.OfflineQueueFlushed, now, payload), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Publishing offlineQueueFlushed failed");
        }
    }

    private void ReportHealth()
    {
        AgentStatus status = Snapshot();
        bool degraded = status.Connectivity == ConnectivityState.Offline
            || status.ShellState is ShellState.SafeMode or ShellState.Restarting
            || status.OfflineQueue > 0;

        if (degraded)
        {
            _logger.LogWarning(
                "Health: connectivity={Connectivity} shell={ShellState} shellConnected={ShellConnected} kiosk={Kiosk} policy={Policy} outbox={Outbox}",
                status.Connectivity,
                status.ShellState,
                status.ShellConnected,
                status.KioskProvisioned,
                status.PolicyApplied,
                status.OfflineQueue);
            _ = _telemetry.Publish("agentHealth", status);
        }
        else
        {
            _logger.LogDebug("Health OK: shell={ShellState} shellConnected={ShellConnected}", status.ShellState, status.ShellConnected);
        }
    }

    private int SafeQueueDepth()
    {
        try
        {
            return _store.GetQueueStatsAsync(CancellationToken.None).GetAwaiter().GetResult().Pending;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Queue depth read failed");
            return 0;
        }
    }
}
