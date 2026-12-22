using System.Runtime.Versioning;
using ClubShell.Agent.AntiCheat;
using ClubShell.Agent.Games;
using ClubShell.Agent.Games.Accounts;
using ClubShell.Agent.Games.Launchers;
using ClubShell.Agent.Games.Saves;
using ClubShell.Agent.Ipc;
using ClubShell.Agent.Ipc.Handlers;
using ClubShell.Agent.Policy;
using ClubShell.Agent.Power;
using ClubShell.Agent.Readiness;
using ClubShell.Agent.Remote;
using ClubShell.Agent.Saves;
using ClubShell.Agent.Server;
using ClubShell.Agent.Session;
using ClubShell.Agent.Storage;
using ClubShell.Agent.Updates;
using ClubShell.Agent.Users;
using ClubShell.Agent.Watchdog;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Ipc;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Realtime;
using ClubShell.Core.Security;
using ClubShell.Windows.Hardware;
using ClubShell.Windows.Network;
using ClubShell.Windows.Power;
using ClubShell.Windows.Processes;
using ClubShell.Windows.Registry;
using ClubShell.Windows.Sessions;
using ClubShell.Windows.Storage;
using ClubShell.Windows.Users;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent;

/// <summary>
/// Wires the entire Agent object graph (ARCHITECTURE.md §5.1). It registers the platform-neutral Core
/// (<see cref="CoreServiceCollectionExtensions.AddClubShellCore"/>), the Win32 layer, every Agent subsystem as a
/// singleton, all pluggable sets (<see cref="IGameLauncher"/>, <see cref="IPolicyModule"/>,
/// <see cref="IAntiCheatChecker"/>, <see cref="IIpcHandlerGroup"/>), the small adapters that bridge the
/// interfaces two subsystems declare independently, and the hosted services in start order (the
/// <see cref="AgentWorker"/> runs last so every dependency is already constructed).
/// </summary>
public static class AgentServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the <c>ClubShellAgent</c> host needs. <paramref name="config"/> is the host
    /// configuration (<c>ClubShell:*</c> keys, e.g. <c>ClubShell:ConfigPath</c> / <c>ClubShell:Dev</c>); the effective
    /// Agent configuration itself is loaded from <c>agent.json</c> by <see cref="SettingsLoader"/>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static IServiceCollection AddClubShellAgent(this IServiceCollection services, IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);

        AddWindowsPlatform(services);
        services.AddClubShellCore(config);
        AddSessionSubsystem(services);
        AddGamesSubsystem(services);
        AddPolicySubsystem(services);
        AddPowerSubsystem(services);
        AddStorageSubsystem(services);
        AddAntiCheatSubsystem(services);
        AddUpdatesSubsystem(services);
        AddUsersAndWatchdog(services);
        AddServerSubsystem(services);
        AddIpcSubsystem(services);
        AddCrossSubsystemAdapters(services);
        AddHostedServices(services);

        // D-110: a subsystem that fails to start or faults is logged and restarted on its own, instead of stopping the
        // whole service into an SCM restart loop (the Shell's «Потеряна связь со службой клуба»).
        services.SuperviseHostedServices();
        return services;
    }

    // ---- Win32 layer -----------------------------------------------------------------------

    [SupportedOSPlatform("windows")]
    private static void AddWindowsPlatform(IServiceCollection services)
    {
        services.TryAddSingleton<WmiQueries>();
        services.TryAddSingleton<Disks>();
        services.TryAddSingleton(sp =>
        {
            AgentSettings settings = sp.GetRequiredService<SettingsLoader>().Current;
            var host = Uri.TryCreate(settings.Server.BaseUrl, UriKind.Absolute, out Uri? uri) ? uri.Host : null;
            int port = uri is { Port: > 0 } ? uri.Port : 443;
            return new NetworkProbe(host, port, sp.GetRequiredService<ILogger<NetworkProbe>>());
        });
        services.TryAddSingleton(sp => SensorHub.CreateDefault(
            sp.GetRequiredService<WmiQueries>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<SensorHub>>()));
        services.TryAddSingleton<PerformanceCounters>();

        // HardwareInventory replaces the Core BasicHardwareIdSource; registered before AddClubShellCore's TryAdd runs.
        services.TryAddSingleton<HardwareInventory>();
        services.TryAddSingleton<IHardwareIdSource>(sp => sp.GetRequiredService<HardwareInventory>());

        services.TryAddSingleton<ProcessLauncher>();
        services.TryAddSingleton<ProcessKiller>();
        services.TryAddSingleton<ProcessWatcher>();
        services.TryAddSingleton<SessionChangeWatcher>();
        services.TryAddSingleton<LocalUserManager>();
        services.TryAddSingleton<FolderRedirect>();
        services.TryAddSingleton<ProfileReset>();
        services.TryAddSingleton<ShellRegistry>();
        services.TryAddSingleton<DnsFilter>();
        services.TryAddSingleton<FirewallRules>();
        services.TryAddSingleton<PowerControl>();
        services.TryAddSingleton<NetworkShare>();
    }

    // ---- Session ---------------------------------------------------------------------------

    private static void AddSessionSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<OfflineSessionStore>();
        services.TryAddSingleton<SessionTimer>();
        // The player's saves through the diskless helper (SHELL_CHANGES 23): attach at sign-in, detach at session end.
        services.TryAddSingleton<IDisklessHelperChannel, DisklessHelperChannel>();
        services.TryAddSingleton<PlayerSavesService>();
        services.TryAddSingleton<IPlayerSaves>(sp => sp.GetRequiredService<PlayerSavesService>());
        services.TryAddSingleton<SessionCleanup>();
        services.TryAddSingleton<SessionManager>();
        services.TryAddSingleton<ISessionService>(sp => sp.GetRequiredService<SessionManager>());
        services.TryAddSingleton(sp =>
        {
            SessionLock sessionLock = ActivatorUtilities.CreateInstance<SessionLock>(sp);
            // Resolved per check: the games module depends on the session subsystem.
            sessionLock.IsGameRunning = () => sp.GetService<IRunningGamesSource>()?.Snapshot().Count > 0;
            return sessionLock;
        });
        // The signed-in player across an Agent restart (G2) and the sign-in that ends under the player (G3, G10).
        services.TryAddSingleton<SignedInUserStore>();
        services.TryAddSingleton<SignInGuard>();
        services.TryAddSingleton<SignInRestoreGate>();
        // The member's Shell preferences and favourites on their account (D-86).
        services.TryAddSingleton<AccountPrefsSync>();
    }

    // ---- Games -----------------------------------------------------------------------------

    private static void AddGamesSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<GameDetector>();
        services.TryAddSingleton<GameLibrary>();
        services.TryAddSingleton<AccountPool>();
        services.TryAddSingleton<AccountInjector>();
        services.TryAddSingleton<CloudSaveSync>();
        services.TryAddSingleton(sp =>
        {
            // {steamPath} is the configured or installed Steam client, never the one the player's own registry names (D-114).
            var sync = ActivatorUtilities.CreateInstance<PlayerSettingsSync>(sp);
            GameDetector detector = sp.GetRequiredService<GameDetector>();
            sync.SteamFolder = detector.SteamClientFolder;
            return sync;
        });
        services.TryAddSingleton<IPlayerSettingsFlush>(sp => sp.GetRequiredService<PlayerSettingsSync>());
        services.TryAddSingleton<GameRegistryDefaults>();
        services.TryAddSingleton<GameSessionTracker>();
        // D-126: Warcraft III / iCCup diagnostics and gateways, inbound firewall rules of exe games, the elevated-game guard.
        services.TryAddSingleton<Warcraft3Support>();
        services.TryAddSingleton<GameFirewall>();
        services.TryAddSingleton<ElevatedGameGuard>();
        services.TryAddSingleton<IGameCloseRequester, TaskkillCloseRequester>();
        services.TryAddSingleton<GameLaunchService>();
        // The wait for the games disks before a player is let in (SHELL_CHANGES 86).
        services.TryAddSingleton<IReadinessLibrary>(sp => sp.GetRequiredService<GameLibrary>());
        services.TryAddSingleton<PcReadinessService>();

        services.AddSingleton<IGameLauncher, ExeLauncher>();
        services.AddSingleton<IGameLauncher, SteamLauncher>();
        services.AddSingleton<IGameLauncher, EpicLauncher>();
        services.AddSingleton<IGameLauncher, BattleNetLauncher>();
        services.AddSingleton<IGameLauncher, RiotLauncher>();
        services.AddSingleton<IGameLauncher, EaLauncher>();
        services.AddSingleton<IGameLauncher, UbisoftLauncher>();
    }

    // ---- Policy ----------------------------------------------------------------------------

    private static void AddPolicySubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<PolicyStore>();
        services.TryAddSingleton<ProcessAllowlistModule>();

        // Registration order = apply order; PolicyEnforcer reverts in reverse.
        services.AddSingleton<IPolicyModule, ShellReplacementPolicyModule>();
        services.AddSingleton<IPolicyModule, ExplorerPolicyModule>();
        services.AddSingleton<IPolicyModule>(sp => sp.GetRequiredService<ProcessAllowlistModule>());
        services.AddSingleton<IPolicyModule, UsbPolicyModule>();
        services.AddSingleton<IPolicyModule, WebFilterPolicyModule>();

        // D-112: browsers always private (HKLM\SOFTWARE\Policies, owner's switch games.browser.incognito).
        services.TryAddSingleton<IPolicyValueStore, RegistryPolicyValueStore>();
        services.TryAddSingleton<BrowserPrivacyService>();

        services.TryAddSingleton<PolicyEnforcer>();
        services.TryAddSingleton<IPolicyEnforcer>(sp => sp.GetRequiredService<PolicyEnforcer>());
    }

    // ---- Power -----------------------------------------------------------------------------

    private static void AddPowerSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<PowerCommands>();
        services.TryAddSingleton<PowerScheduler>();
    }

    // ---- Storage ---------------------------------------------------------------------------

    private static void AddStorageSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<GamesShareMounter>();
        services.TryAddSingleton<LocalCache>();
        services.TryAddSingleton<GameMediaCache>();
    }

    // ---- Anti-cheat ------------------------------------------------------------------------

    private static void AddAntiCheatSubsystem(IServiceCollection services)
    {
        services.AddSingleton<IAntiCheatChecker, EacChecker>();
        services.AddSingleton<IAntiCheatChecker, FaceitChecker>();
        services.AddSingleton<IAntiCheatChecker, VanguardChecker>();
        services.AddSingleton<IAntiCheatChecker, SecureBootChecker>();

        services.TryAddSingleton<AntiCheatMonitor>();
        services.TryAddSingleton<ClubShell.Agent.AntiCheat.IAntiCheatGate>(sp => sp.GetRequiredService<AntiCheatMonitor>());
    }

    // ---- Updates ---------------------------------------------------------------------------

    private static void AddUpdatesSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<ShellUpdater>();
        services.TryAddSingleton<AgentUpdater>();

        // D-122: what old versions left behind (processes, packages, the runner's copy and task, logs).
        services.TryAddSingleton<ClubShell.Core.Updates.Cleanup.ICleanupFileSystem, ClubShell.Core.Updates.Cleanup.PhysicalCleanupFileSystem>();
        services.TryAddSingleton<ClubShell.Core.Updates.Cleanup.ICleanupTaskScheduler, ClubShell.Core.Updates.Cleanup.SchtasksCleanupTaskScheduler>();
        services.TryAddSingleton<WindowsCleanupProcessSource>();
        services.TryAddSingleton(sp => new ClubShell.Core.Updates.Cleanup.UpdateCleanup(
            sp.GetRequiredService<IOptionsMonitor<AgentSettings>>(),
            sp.GetRequiredService<ClubShell.Core.Updates.IUpdateApplier>(),
            sp.GetRequiredService<ClubShell.Core.Updates.Cleanup.ICleanupFileSystem>(),
            sp.GetRequiredService<ClubShell.Core.Updates.Cleanup.ICleanupTaskScheduler>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<ClubShell.Core.Updates.Cleanup.UpdateCleanup>>(),
            sp.GetRequiredService<WindowsCleanupProcessSource>()));
        services.TryAddSingleton<UpdateCleanupService>();
        services.TryAddSingleton<IUpdateCleanupTrigger>(sp => sp.GetRequiredService<UpdateCleanupService>());
    }

    // ---- Users + watchdog ------------------------------------------------------------------

    private static void AddUsersAndWatchdog(IServiceCollection services)
    {
        services.TryAddSingleton<TempUserProvisioner>();
        services.TryAddSingleton<IKioskCredentials>(sp => sp.GetRequiredService<TempUserProvisioner>());
        services.TryAddSingleton<IKioskFileAccess, KioskFileAccess>();
        services.TryAddSingleton<ClubShell.Agent.Server.ServerPcFlags>();
        services.TryAddSingleton<KioskLogonGuard>();
        // D-119: kiosk mode checked and put right at every Agent start.
        services.TryAddSingleton<IKioskHealHost, WindowsKioskHealHost>();
        services.TryAddSingleton<KioskSelfHeal>();
        services.TryAddSingleton<ProfileResetService>();
        services.TryAddSingleton<ClubShell.Agent.Users.IProfileResetTrigger>(sp => sp.GetRequiredService<ProfileResetService>());
        services.TryAddSingleton<UpdateBlockers>();

        services.TryAddSingleton<CrashRecovery>();
        services.TryAddSingleton<AdminMaintenance>();
        services.TryAddSingleton<ShellLauncher>();
        services.TryAddSingleton<IShellRelauncher>(sp => sp.GetRequiredService<ShellLauncher>());
        services.TryAddSingleton<IKioskSessionLocator>(sp => sp.GetRequiredService<ShellLauncher>());
        services.TryAddSingleton<IKioskProfilePaths>(sp => sp.GetRequiredService<ShellLauncher>());
        services.TryAddSingleton<ShellWatchdog>();

        // A staff member's sign-in to their own Windows account (sys.staffSignIn).
        services.TryAddSingleton<ClubShell.Agent.Users.IStaffSignInHost, ClubShell.Agent.Users.WindowsStaffSignInHost>();
        services.TryAddSingleton<ClubShell.Agent.Users.StaffWindowsSignIn>();
    }

    // ---- Server + remote -------------------------------------------------------------------

    private static void AddServerSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<TelemetryBus>();
        services.TryAddSingleton<AdminMessageService>();
        services.TryAddSingleton<ScreenCapture>();
        services.TryAddSingleton<RemoteInputService>();

        services.TryAddSingleton<ServerConnection>();
        services.TryAddSingleton<IServerLinkState>(sp => sp.GetRequiredService<ServerConnection>());
        services.TryAddSingleton<CommandReceiver>();
        services.TryAddSingleton<IServerCommandSink>(sp => sp.GetRequiredService<CommandReceiver>());
        services.TryAddSingleton<IPolicyRefresh>(sp => sp.GetRequiredService<CommandReceiver>());
        services.TryAddSingleton<IConfigRefresh>(sp => sp.GetRequiredService<CommandReceiver>());
    }

    // ---- IPC -------------------------------------------------------------------------------

    private static void AddIpcSubsystem(IServiceCollection services)
    {
        services.TryAddSingleton<ShellUserContext>();
        services.TryAddSingleton<ShellSettingsStore>();
        services.TryAddSingleton<ShellTokenStore>();

        services.TryAddSingleton<IpcEventBridge>();
        services.TryAddSingleton<IIpcEventPublisher>(sp => sp.GetRequiredService<IpcEventBridge>());

        services.AddSingleton<IIpcHandlerGroup, SessionHandlers>();
        services.AddSingleton<IIpcHandlerGroup, UserDomainHandlers>();
        services.TryAddSingleton<RunningApps>();
        services.TryAddSingleton<IAppProcessSource, SessionProcessSource>();
        services.AddSingleton<IIpcHandlerGroup, GameHandlers>();
        services.AddSingleton<IIpcHandlerGroup, PolicyHandlers>();
        services.AddSingleton<IIpcHandlerGroup, SystemHandlers>();

        services.TryAddSingleton<MessageDispatcher>();
        services.TryAddSingleton<PipeServer>();
    }

    // ---- Adapters between the interfaces two subsystems declare independently ---------------

    private static void AddCrossSubsystemAdapters(IServiceCollection services)
    {
        // Event sinks / publishers → the pipe bridge (a dependency leaf, so no DI cycle).
        services.TryAddSingleton<ISessionEventSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<ClubShell.Agent.Games.IGameEventSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IPolicyEventSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IPowerNotifier>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IUpdateEventSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IConnectivityEventSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IServerPushSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<ISysMetricsSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IAdminEventSink>(sp => sp.GetRequiredService<IpcEventBridge>());
        services.TryAddSingleton<IShellCaptureRequester>(sp => sp.GetRequiredService<IpcEventBridge>());

        // IShellConnectionState is bound to the bridge, not PipeServer: PipeServer transitively depends on the IPC
        // handlers, which depend (via AdminMessageService) on IShellConnectionState — binding it to PipeServer would
        // form a construction cycle. The bridge exposes the same flag (PipeServer.SetConnected sets it).
        services.TryAddSingleton<IShellConnectionState>(sp => sp.GetRequiredService<IpcEventBridge>());

        // shell.command sender → the bridge's event publisher.
        services.TryAddSingleton<IShellCommandSender, ShellCommandSender>();

        // setVolume server command → Core Audio + shell.json, the same path as the sys.setVolume IPC request. Bound
        // through ShellSettingsStore (a leaf) rather than SystemHandlers, which would close a construction cycle via
        // ServerConnection → IServerCommandSink(CommandReceiver).
        services.TryAddSingleton<IVolumeController, ShellVolumeController>();

        // Running games for the heartbeat.
        services.TryAddSingleton<IRunningGamesSource, RunningGamesSourceAdapter>();

        // Offline outbox depth for the heartbeat / connectivity events.
        services.TryAddSingleton<IOfflineQueueDepth, OfflineQueueDepthAdapter>();

        // Agent → server events (WebSocket).
        services.TryAddSingleton<IAgentEventSink, AgentEventPublisher>();

        // Session-end teardown: kill games + release leases. Resolved lazily to break the
        // SessionManager → SessionCleanup → GameLaunchService → ISessionService(SessionManager) cycle.
        services.TryAddSingleton<ClubShell.Agent.Session.IGameSessionCleanup, SessionGameCleanupAdapter>();
        services.TryAddSingleton<IGameReadoption, GameReadoptionAdapter>();

        // Anti-cheat launch gate for the Games module (IReadOnlyList → array).
        services.TryAddSingleton<ClubShell.Agent.Games.IAntiCheatGate, AntiCheatGateAdapter>();

        // Runtime anti-cheat game control (kill on violation). Lazy to break the
        // AntiCheatMonitor → GameLaunchService → IAntiCheatGate(AntiCheatMonitor) cycle.
        services.TryAddSingleton<IAntiCheatGameControl, AntiCheatGameControlAdapter>();

        // Processes never killed by the allowlist: the Agent itself, the Shell, and running games.
        services.TryAddSingleton<IProtectedProcesses, ProtectedProcessesAdapter>();

        // D-127: the video card panel opened from the Shell is let past the allow-list while it runs.
        services.TryAddSingleton<IGpuPanelHost, WindowsGpuPanelHost>();
        services.TryAddSingleton<GpuPanelService>();
        services.AddSingleton<IProtectedProcesses>(sp => sp.GetRequiredService<GpuPanelService>());
        services.TryAddSingleton<INvidiaDrs, NvApiDrs>();
        services.TryAddSingleton<IDisplayScalingRegistry, WindowsDisplayScalingRegistry>();
        services.TryAddSingleton(sp => new GpuBaselineService(
            sp.GetRequiredService<INvidiaDrs>(),
            sp.GetRequiredService<IDisplayScalingRegistry>(),
            GpuBaselineService.DefaultDirectory,
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<GpuBaselineService>>()));

        // The idle detector serves the power subsystem (idle shutdown of a free PC) only. It runs in session 0, where
        // GetLastInputInfo never sees the player, so it is not the session's idle signal (D-99): it would lock a player
        // mid-game. The Shell's own idle lock (idleTimeoutSec, paused while a game runs) does that job.
        services.TryAddSingleton<IdleMonitorAdapter>();
        services.TryAddSingleton<IIdleMonitor>(sp => sp.GetRequiredService<IdleMonitorAdapter>());
    }

    // ---- Hosted services (start order; host stops them in reverse) -------------------------

    private static void AddHostedServices(IServiceCollection services)
    {
        // Kiosk account first: PipeServer.StartAsync writes the Shell token ACL'd to the kiosk SID and the pipe DACL
        // grants that SID; without it a Shell launched by the watchdog could never connect. Hosted services start
        // sequentially in this order (ServicesStartConcurrently is off), so StartAsync completes before the next starts.
        // Before it, paths.persistent gets its ACL: the kiosk password and the agent tokens are written there.
        // D-124: themes and the Agent's own shipped files a power cut zeroed are written back before anything reads them.
        services.AddHostedService<ShippedFiles>();
        services.AddHostedService<PersistentStateDirectory>();
        // The club key leaves agent.json (readable by every account) for secure\ (SHELL_CHANGES 41), after the ACL above.
        services.AddHostedService<ClubKeyMigration>();
        services.AddHostedService<GpuBaselineStartup>();
        services.AddHostedService(sp => sp.GetRequiredService<TempUserProvisioner>());
        services.AddHostedService(sp => sp.GetRequiredService<PipeServer>());
        services.AddHostedService(sp => sp.GetRequiredService<ServerConnection>());
        services.AddHostedService<HeartbeatService>();
        services.AddHostedService<TelemetryReporter>();
        services.AddHostedService(sp => sp.GetRequiredService<PowerScheduler>());
        services.AddHostedService(sp => sp.GetRequiredService<GamesShareMounter>());
        services.AddHostedService(sp => sp.GetRequiredService<BrowserPrivacyService>());
        services.AddHostedService(sp => sp.GetRequiredService<AntiCheatMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<AgentUpdater>());
        services.AddHostedService(sp => sp.GetRequiredService<UpdateCleanupService>());
        services.AddHostedService(sp => sp.GetRequiredService<ShellWatchdog>());
        services.AddHostedService<AdminMaintenanceCloser>();
        // After the watchdog, whose session watcher it listens to; resumes an auto-logon a reboot left paused.
        services.AddHostedService(sp => sp.GetRequiredService<ClubShell.Agent.Users.StaffWindowsSignIn>());
        services.AddHostedService(sp => sp.GetRequiredService<PcReadinessService>());
        // Pings the diskless helper at start so its version (or its absence) is in the log.
        services.AddHostedService(sp => sp.GetRequiredService<PlayerSavesService>());
        // Saves the player's game settings while they play and retries what the server did not take (D-114).
        services.AddHostedService(sp => sp.GetRequiredService<PlayerSettingsSync>());
        // Caches the catalogue's art after each catalogue change (SHELL_CHANGES 46).
        services.AddHostedService(sp => sp.GetRequiredService<GameMediaCache>());
        // Nothing depends on ProfileResetService; hosting it is what constructs it and subscribes the post-session reset.
        services.AddHostedService(sp => sp.GetRequiredService<ProfileResetService>());
        services.AddHostedService<AgentWorker>();
    }
}

// ============================================================================================
// Adapters. Each bridges an interface one subsystem declares to an implementation another owns.
// ============================================================================================

/// <summary>Publishes a <see cref="ShellCommand"/> to the connected Shell as the <c>shell.command</c> IPC event.</summary>
internal sealed class ShellCommandSender : IShellCommandSender
{
    private readonly IIpcEventPublisher _publisher;

    public ShellCommandSender(IIpcEventPublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        _publisher = publisher;
    }

    public ValueTask SendAsync(ShellCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return _publisher.PublishAsync(IpcMessages.Events.ShellCommand, command, cancellationToken);
    }
}

/// <summary>
/// Applies the <c>setVolume</c> server command (<see cref="IVolumeController"/>): best-effort Core Audio in session 0,
/// always persisted to <c>shell.json</c> so the Shell applies it in the user session (IPC_PROTOCOL.md §7.12).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ShellVolumeController : IVolumeController
{
    private readonly ShellSettingsStore _settings;
    private readonly ILogger<ShellVolumeController> _logger;

    public ShellVolumeController(ShellSettingsStore settings, ILogger<ShellVolumeController> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _logger = logger;
    }

    public ValueTask<VolumeState> SetAsync(SetVolumeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        int level = Math.Clamp(request.Level, 0, 100);
        bool muted = request.Muted ?? _settings.Get().Muted;
        if (!CoreAudioVolume.TryApply(level, muted, _logger))
        {
            _logger.LogDebug("Core Audio endpoint unavailable from the service; volume {Level} (muted {Muted}) persisted only", level, muted);
        }

        return ValueTask.FromResult(_settings.SetVolume(level, muted));
    }
}

/// <summary>Adapts <see cref="GameLaunchService.HeartbeatGames"/> to <see cref="IRunningGamesSource"/>.</summary>
internal sealed class RunningGamesSourceAdapter : IRunningGamesSource
{
    private readonly GameLaunchService _games;

    public RunningGamesSourceAdapter(GameLaunchService games)
    {
        ArgumentNullException.ThrowIfNull(games);
        _games = games;
    }

    public IReadOnlyList<HeartbeatRunningGame> Snapshot() => _games.HeartbeatGames();
}

/// <summary>
/// Exposes the offline outbox depth synchronously (<see cref="IOfflineQueueDepth"/>). The store only offers an async
/// query, so the count is cached and refreshed in the background when stale; callers (heartbeat, connectivity events)
/// tolerate a slightly stale value.
/// </summary>
internal sealed class OfflineQueueDepthAdapter : IOfflineQueueDepth
{
    // ponytail: telemetry-grade counter, refreshed lazily on read; a 2 s TTL is fine for a value only used in the
    // heartbeat/connectivity payloads. Swap for an event-driven counter if it ever needs to be exact.
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(2);

    private readonly OfflineSessionStore _store;
    private readonly IClock _clock;
    private readonly ILogger<OfflineQueueDepthAdapter> _logger;
    private int _cached;
    private long _refreshedTicks;
    private int _refreshing;

    public OfflineQueueDepthAdapter(OfflineSessionStore store, IClock clock, ILogger<OfflineQueueDepthAdapter> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _clock = clock;
        _logger = logger;
        _refreshedTicks = clock.UtcNow.UtcTicks - Ttl.Ticks;
    }

    public int Count
    {
        get
        {
            long last = Interlocked.Read(ref _refreshedTicks);
            if (_clock.UtcNow.UtcTicks - last >= Ttl.Ticks && Interlocked.Exchange(ref _refreshing, 1) == 0)
            {
                _ = RefreshAsync();
            }

            return Volatile.Read(ref _cached);
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            OfflineQueueStats stats = await _store.GetQueueStatsAsync(CancellationToken.None).ConfigureAwait(false);
            Volatile.Write(ref _cached, stats.Pending);
            Interlocked.Exchange(ref _refreshedTicks, _clock.UtcNow.UtcTicks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Offline queue depth refresh failed");
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }
}

/// <summary>Forwards Agent → server events (<see cref="AgentEvent"/>) over the WebSocket; drops them while offline.</summary>
internal sealed class AgentEventPublisher : IAgentEventSink
{
    private readonly RealtimeClient _realtime;
    private readonly ILogger<AgentEventPublisher> _logger;

    public AgentEventPublisher(RealtimeClient realtime, ILogger<AgentEventPublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(realtime);
        ArgumentNullException.ThrowIfNull(logger);
        _realtime = realtime;
        _logger = logger;
    }

    public ValueTask PublishAsync(AgentEvent agentEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_realtime.TrySendEvent(agentEvent))
        {
            _logger.LogDebug("Agent event {Type} dropped (WebSocket not connected or queue full)", agentEvent.Type);
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>The start-up's game take-back (D-99), resolved lazily like the session-end teardown below.</summary>
internal sealed class GameReadoptionAdapter : IGameReadoption
{
    private readonly IServiceProvider _services;

    public GameReadoptionAdapter(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public Task<int> ReadoptAsync(CancellationToken cancellationToken) =>
        _services.GetRequiredService<GameLaunchService>().ReadoptAsync(cancellationToken);
}

/// <summary>
/// Session-end teardown for <see cref="SessionCleanup"/>: kills every running game and releases the account-pool
/// leases. Dependencies are resolved lazily because <see cref="GameLaunchService"/> transitively depends on the
/// session service that owns the cleanup.
/// </summary>
internal sealed class SessionGameCleanupAdapter : ClubShell.Agent.Session.IGameSessionCleanup
{
    private readonly IServiceProvider _services;

    public SessionGameCleanupAdapter(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public Task KillAllAsync(ClubShell.Contracts.Sessions.SessionEndReason reason, bool graceful, CancellationToken cancellationToken) =>
        _services.GetRequiredService<GameLaunchService>().KillAllAsync(reason, graceful, cancellationToken);

    public Task ReleaseLeasesAsync(ClubShell.Contracts.Sessions.SessionEndReason reason, CancellationToken cancellationToken) =>
        _services.GetRequiredService<AccountPool>().ReleaseAllAsync(AccountLeaseReleaseReason.SessionEnd, cancellationToken);
}

/// <summary>Adapts the anti-cheat monitor (<see cref="ClubShell.Agent.AntiCheat.IAntiCheatGate"/>) to the array-returning gate the Games module expects.</summary>
internal sealed class AntiCheatGateAdapter : ClubShell.Agent.Games.IAntiCheatGate
{
    private readonly ClubShell.Agent.AntiCheat.IAntiCheatGate _monitor;

    public AntiCheatGateAdapter(ClubShell.Agent.AntiCheat.IAntiCheatGate monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        _monitor = monitor;
    }

    public async Task<AntiCheatCheckResult[]> CheckForLaunchAsync(Game game, CancellationToken cancellationToken)
    {
        IReadOnlyList<AntiCheatCheckResult> results = await _monitor.CheckForLaunchAsync(game, cancellationToken).ConfigureAwait(false);
        return results as AntiCheatCheckResult[] ?? results.ToArray();
    }
}

/// <summary>
/// Lets the anti-cheat monitor enumerate and kill running games at runtime (<see cref="IAntiCheatGameControl"/>).
/// Resolved lazily to break the monitor → <see cref="GameLaunchService"/> → gate → monitor cycle.
/// </summary>
internal sealed class AntiCheatGameControlAdapter : IAntiCheatGameControl
{
    private readonly IServiceProvider _services;

    public AntiCheatGameControlAdapter(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public IReadOnlyList<RunningGame> Running => _services.GetRequiredService<GameLaunchService>().Running().Items;

    public Task KillAsync(int pid, bool force, CancellationToken cancellationToken) =>
        _services.GetRequiredService<GameLaunchService>().KillAsync(new GamesKillRequest(Pid: pid, Force: force), cancellationToken);
}

/// <summary>
/// Processes the allowlist enforcement must never touch: the Agent process, the kiosk Shell, every running game and
/// everything in a game's job object (its helpers and anti-cheat, started after the job was assigned). The children of
/// the Agent and of a game are protected through <see cref="ProtectsChildrenOf"/>, the latter for a game whose job
/// could not be assigned.
/// Dependencies are held directly (neither depends on the allowlist module, so there is no cycle).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ProtectedProcessesAdapter : IProtectedProcesses
{
    private readonly ShellLauncher _launcher;
    private readonly GameSessionTracker _games;

    public ProtectedProcessesAdapter(ShellLauncher launcher, GameSessionTracker games)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(games);
        _launcher = launcher;
        _games = games;
    }

    public bool IsProtected(int pid) =>
        pid == Environment.ProcessId
        || pid == _launcher.Current?.Pid
        || _games.Find(pid) is not null
        || InGameJob(pid)
        || IsRunningGameImage(pid);

    public bool ProtectsChildrenOf(int pid) => pid == Environment.ProcessId || _games.Find(pid) is not null || InGameJob(pid);

    /// <summary>
    /// A process with a configured game image name (<c>war3.exe</c>, <see cref="Game.GameProcessNames"/>) of a game
    /// running now: a launcher may start it outside the game's job (through a broker), before the tracker follows it.
    /// </summary>
    private bool IsRunningGameImage(int pid)
    {
        List<string> names = _games.All().SelectMany(r => GameImages.Configured(r.Game)).ToList();
        if (names.Count == 0)
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return GameImages.Matches(process.ProcessName, names);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private bool InGameJob(int pid)
    {
        foreach (GameLaunchRecord record in _games.All())
        {
            try
            {
                if (record.Job.IsInJob(pid))
                {
                    return true;
                }
            }
            catch (ObjectDisposedException)
            {
                // The game exited while we looked.
            }
        }

        return false;
    }
}

/// <summary>
/// Idle detector of the power scheduler (<see cref="IIdleMonitor"/>), which reads <see cref="Idle"/> for its own
/// <c>idleShutdownMin</c> threshold. It also implements <see cref="IIdleSignal"/> but is not registered as one: from
/// session 0 it never sees the player's input (D-99).
/// </summary>
/// <remarks>
/// The Agent runs in session 0, so <c>GetLastInputInfo</c> cannot observe the interactive user's input directly; this
/// is a known limitation of a session-0 detector and can be superseded by the Shell's <c>kiosk://idle</c> signal.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class IdleMonitorAdapter : IIdleMonitor, IIdleSignal, IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DefaultThreshold = TimeSpan.FromMinutes(5);

    private readonly ClubShell.Windows.Input.IdleDetector _detector;
    private readonly IDisposable? _settingsSubscription;
    private int _disposed;

    public IdleMonitorAdapter(IOptionsMonitor<AgentSettings> settings, ILogger<IdleMonitorAdapter> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _detector = new ClubShell.Windows.Input.IdleDetector(ThresholdFor(settings.CurrentValue), logger: logger);
        _detector.IdleStateChanged += (_, idle) => IdleChanged?.Invoke(this, idle);
        _settingsSubscription = settings.OnChange((updated, _) => _detector.IdleThreshold = ThresholdFor(updated));
        _detector.Start();
    }

    public event EventHandler<bool>? IdleChanged;

    public bool IsIdle => _detector.IsIdle;

    public TimeSpan Idle => _detector.Idle;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _settingsSubscription?.Dispose();
        await _detector.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _settingsSubscription?.Dispose();
        _detector.DisposeAsync().AsTask().GetAwaiter().GetResult();
        GC.SuppressFinalize(this);
    }

    private static TimeSpan ThresholdFor(AgentSettings settings)
    {
        int seconds = settings.Session.AutoLockOnIdleSec;
        return seconds > 0 ? TimeSpan.FromSeconds(seconds) : DefaultThreshold;
    }
}
