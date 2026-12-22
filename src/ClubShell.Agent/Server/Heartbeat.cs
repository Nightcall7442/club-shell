using System.ComponentModel;
using System.Runtime.Versioning;
using ClubShell.Agent.AntiCheat;
using ClubShell.Agent.Storage;
using ClubShell.Agent.Users;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Sessions;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Windows.Hardware;
using ClubShell.Windows.Network;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Server;

/// <summary>Snapshot of the games currently running, used to populate the heartbeat.</summary>
public interface IRunningGamesSource
{
    /// <summary>The games running right now (empty when none).</summary>
    IReadOnlyList<HeartbeatRunningGame> Snapshot();
}

/// <summary>Current size of the offline outbox.</summary>
public interface IOfflineQueueDepth
{
    /// <summary>Number of events/requests waiting to be replayed.</summary>
    int Count { get; }
}

/// <summary>Whether the Shell's named-pipe connection is alive.</summary>
public interface IShellConnectionState
{
    /// <summary><see langword="true"/> while the Shell is connected over the pipe.</summary>
    bool IsConnected { get; }
}

/// <summary>Re-fetches and applies the server policy (heartbeat <c>policyVersion</c> mismatch).</summary>
public interface IPolicyRefresh
{
    /// <summary>Fetches <c>GET /agents/{pcId}/policies</c> and applies it.</summary>
    Task RefreshAsync(CancellationToken cancellationToken);
}

/// <summary>Re-fetches server config / catalogue caches (heartbeat version mismatch).</summary>
public interface IConfigRefresh
{
    /// <summary>
    /// Refreshes the caches selected by <paramref name="command"/> (all when empty); returns the names of those that were
    /// (<c>config</c>, <c>games</c> …): a failure is logged and leaves its name out.
    /// </summary>
    Task<IReadOnlyList<string>> RefreshAsync(RefreshConfigCommand command, CancellationToken cancellationToken);
}

/// <summary>
/// The config and catalogue versions this Agent holds against those a heartbeat names: a newer one is fetched. A version
/// counts as held only once its refresh worked, so a server that failed right then is asked again on the next beat.
/// </summary>
public sealed class CacheVersions(IConfigRefresh refresh, ILogger logger)
{
    private int _config = -1;
    private string? _catalog;

    /// <summary>Fetches what <paramref name="response"/> says is newer.</summary>
    public async Task ApplyAsync(HeartbeatResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        // The first heartbeat refreshes both: the start-up catalogue load may have run before the server link was up
        // (then only the cached copy, possibly empty, was served), and nothing fetches the server config before it.
        var configChanged = response.ConfigVersion != _config;
        var catalogChanged = !string.Equals(response.CatalogVersion, _catalog, StringComparison.Ordinal);
        if (!configChanged && !catalogChanged)
        {
            return;
        }

        var command = new RefreshConfigCommand(
            Config: configChanged ? true : null,
            Games: catalogChanged ? true : null,
            Apps: catalogChanged ? true : null);

        logger.LogInformation("Cache versions changed (config={Config}, catalog={Catalog}); refreshing", configChanged, catalogChanged);
        try
        {
            var refreshed = await refresh.RefreshAsync(command, cancellationToken).ConfigureAwait(false);
            if (refreshed.Contains("config"))
            {
                _config = response.ConfigVersion;
            }

            if (refreshed.Contains("games"))
            {
                _catalog = response.CatalogVersion;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Config refresh failed");
        }
    }
}

/// <summary>
/// Sends <c>POST /agents/{pcId}/heartbeat</c> every <c>session.heartbeatSec</c> (SERVER_API.md §4.1) and reacts to the
/// response: a newer <c>policyVersion</c> triggers <see cref="IPolicyRefresh"/>; a changed <c>configVersion</c> /
/// <c>catalogVersion</c> triggers <see cref="IConfigRefresh"/>; <c>pendingCommands &gt; 0</c> pulls
/// <c>GET /agents/{pcId}/commands</c> and dispatches each to <see cref="IServerCommandSink"/>; the returned
/// <c>serverTime</c> is used to log clock skew. Each beat also carries the games library state
/// (<see cref="GamesShareMounter.VolumeState"/>), the Vanguard / Secure Boot / TPM state and the kiosk account state
/// (<see cref="TempUserProvisioner.Status"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HeartbeatService : BackgroundService
{
    private readonly Readiness.PcReadinessService? _readiness;
    private readonly ServerPcFlags? _flags;
    private readonly ClubShell.Agent.Session.SignInGuard? _signIn;
    private readonly ProfileResetService? _profileReset;
    private readonly KioskLogonGuard? _logonGuard;
    private readonly ClubShell.Core.Updates.Cleanup.UpdateCleanup? _cleanup;
    private readonly ServerConnection _connection;
    private readonly IServerClient _server;
    private readonly ISessionService _sessions;
    private readonly IPolicyEnforcer _policy;
    private readonly IRunningGamesSource _runningGames;
    private readonly IOfflineQueueDepth _queueDepth;
    private readonly IShellConnectionState _shell;
    private readonly IServerCommandSink _commandSink;
    private readonly IPolicyRefresh _policyRefresh;
    private readonly CacheVersions _cacheVersions;
    private readonly NetworkProbe _network;
    private readonly GamesShareMounter _gamesVolume;
    private readonly WmiQueries _wmi;
    private readonly TempUserProvisioner _kiosk;
    private readonly IClock _clock;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly ILogger<HeartbeatService> _logger;

    private bool? _tpmPresent;

    /// <summary>Creates the heartbeat service.</summary>
    public HeartbeatService(
        ServerConnection connection,
        IServerClient server,
        ISessionService sessions,
        IPolicyEnforcer policy,
        IRunningGamesSource runningGames,
        IOfflineQueueDepth queueDepth,
        IShellConnectionState shell,
        IServerCommandSink commandSink,
        IPolicyRefresh policyRefresh,
        IConfigRefresh configRefresh,
        NetworkProbe network,
        GamesShareMounter gamesVolume,
        WmiQueries wmi,
        TempUserProvisioner kiosk,
        IClock clock,
        IOptionsMonitor<AgentSettings> settings,
        ILogger<HeartbeatService> logger,
        Readiness.PcReadinessService? readiness = null,
        ServerPcFlags? flags = null,
        ProfileResetService? profileReset = null,
        KioskLogonGuard? logonGuard = null,
        ClubShell.Agent.Session.SignInGuard? signIn = null,
        ClubShell.Core.Updates.Cleanup.UpdateCleanup? cleanup = null)
    {
        _signIn = signIn;
        _cleanup = cleanup;
        _readiness = readiness;
        _flags = flags;
        _profileReset = profileReset;
        _logonGuard = logonGuard;
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(runningGames);
        ArgumentNullException.ThrowIfNull(queueDepth);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(commandSink);
        ArgumentNullException.ThrowIfNull(policyRefresh);
        ArgumentNullException.ThrowIfNull(configRefresh);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(gamesVolume);
        ArgumentNullException.ThrowIfNull(wmi);
        ArgumentNullException.ThrowIfNull(kiosk);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);

        _connection = connection;
        _server = server;
        _sessions = sessions;
        _policy = policy;
        _runningGames = runningGames;
        _queueDepth = queueDepth;
        _shell = shell;
        _commandSink = commandSink;
        _policyRefresh = policyRefresh;
        _cacheVersions = new CacheVersions(configRefresh, logger);
        _network = network;
        _gamesVolume = gamesVolume;
        _wmi = wmi;
        _kiosk = kiosk;
        _clock = clock;
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromSeconds(Math.Max(5, _settings.CurrentValue.Session.HeartbeatSec));
            try
            {
                // D-118: ±10 % jitter, so the PCs of a club switched on (or reconnected) together do not beat in lockstep.
                await Task.Delay(interval * (0.9 + (System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 2001) / 10_000.0)), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_connection.PcId is not { } pcId)
            {
                continue;
            }

            try
            {
                await BeatOnceAsync(pcId, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ServerApiException ex)
            {
                _logger.LogWarning("Heartbeat failed: {Code} {Message}", ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Heartbeat failed unexpectedly");
            }
        }
    }

    /// <summary>D-122: the last automatic cleanup that did something, for «Состояние ПК».</summary>
    private HeartbeatCleanup? CleanupStatus() => _cleanup?.LastReport is { } r
        ? new HeartbeatCleanup(r.At, r.BytesFreed, r.FilesDeleted + r.DirectoriesDeleted, r.ProcessesEnded, r.LowDisk, r.FreeBytes)
        : null;

    private async Task BeatOnceAsync(Guid pcId, CancellationToken cancellationToken)
    {
        var appliedPolicy = _policy.Current?.Version ?? 0;
        var request = new HeartbeatRequest(
            MapStatus(),
            _sessions.Current?.Id,
            ClubShell.Core.Http.ClubShellVersion.Current,
            _server.ShellVersion,
            Environment.TickCount64 / 1000,
            _network.GetInfo().Ip,
            appliedPolicy,
            _runningGames.Snapshot(),
            _queueDepth.Count,
            _shell.IsConnected,
            _gamesVolume.VolumeState(),
            await AntiCheatStateAsync(cancellationToken).ConfigureAwait(false),
            KioskStatus(),
            _readiness?.Current,
            CleanupStatus());

        var sentAt = _clock.UtcNow;
        var response = await _server.HeartbeatAsync(pcId, request, cancellationToken).ConfigureAwait(false);
        var receivedAt = _clock.UtcNow;

        var skew = response.ServerTime - receivedAt;
        var latencyMs = (int)Math.Clamp((receivedAt - sentAt).TotalMilliseconds, 0, int.MaxValue);
        if (Math.Abs(skew.TotalSeconds) > _settings.CurrentValue.Server.ClockSkewToleranceSec)
        {
            _logger.LogWarning("Clock skew {Skew} exceeds tolerance (heartbeat latency {Latency} ms)", skew, latencyMs);
        }

        if (response.PolicyVersion > appliedPolicy)
        {
            _logger.LogInformation("Server policy {Server} newer than applied {Applied}; refreshing", response.PolicyVersion, appliedPolicy);
            await SafeRefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
        }

        _flags?.Update(response.Stateless);
        if (_signIn is not null)
        {
            try
            {
                // D-100: the player token's expiry as the server slid it; a stale local copy would sign an all-nighter out.
                await _signIn.ApplyServerTokenAsync(response.PlayerToken, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "The server's player token expiry was not taken");
            }
        }

        await _cacheVersions.ApplyAsync(response, cancellationToken).ConfigureAwait(false);

        if (response.PendingCommands > 0)
        {
            await DrainPendingCommandsAsync(pcId, response.PendingCommands, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Vanguard and FACEIT drivers, Secure Boot and TPM; a probe that fails leaves its field unknown instead of failing the beat.</summary>
    private async Task<HeartbeatAntiCheat> AntiCheatStateAsync(CancellationToken cancellationToken)
    {
        // TPM presence only changes across a reboot, which restarts the Agent, so one answered WMI query is kept.
        _tpmPresent ??= await _wmi.GetTpmPresentAsync(cancellationToken).ConfigureAwait(false);
        bool? installed = null;
        bool? loaded = null;
        try
        {
            var vgk = AntiCheatProbe.QueryService(VanguardChecker.DriverName);
            installed = vgk.Installed && vgk.ImageExists;
            loaded = vgk.IsRunning;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or Win32Exception)
        {
            _logger.LogDebug(ex, "Vanguard driver state unknown");
        }

        bool? faceit = null;
        try
        {
            faceit = FaceitChecker.IsInstalled();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or Win32Exception)
        {
            _logger.LogDebug(ex, "FACEIT driver state unknown");
        }

        return new HeartbeatAntiCheat(installed, loaded, WmiQueries.GetSecureBootEnabled(), _tpmPresent, faceit);
    }

    /// <summary>The kiosk account with how its profile is reset and what went wrong with that (SHELL_CHANGES 76–78).</summary>
    private HeartbeatKioskUser KioskStatus()
    {
        HeartbeatKioskUser status = _kiosk.Status;
        return status with
        {
            ResetMode = _profileReset?.ResetMode,
            LogonLost = _logonGuard?.LogonLost == true ? true : null,
            ProfileResetFailed = _profileReset?.ResetFailed == true ? true : null,
        };
    }

    private PcStatus MapStatus()
    {
        if (_sessions.Current is null)
        {
            return PcStatus.Free;
        }

        return _sessions.State switch
        {
            SessionState.Locked => PcStatus.Locked,
            SessionState.Starting or SessionState.Active or SessionState.Paused or SessionState.Ending => PcStatus.Busy,
            _ => PcStatus.Free,
        };
    }

    private async Task SafeRefreshPolicyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _policyRefresh.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Policy refresh failed");
        }
    }

    private Task DrainPendingCommandsAsync(Guid pcId, int pending, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Fetching {Pending} pending command(s) over REST", pending);
        return DrainCommandsAsync(_server, _commandSink, _logger, pcId, cancellationToken);
    }

    /// <summary>
    /// Pulls <c>GET /agents/{pcId}/commands</c> and acks every item through <c>POST /agents/{pcId}/commands/{id}/ack</c>:
    /// known commands go to <paramref name="sink"/>, expired ones are acked <c>timeout</c> and names this agent does not
    /// know <c>notFound</c> (like the WebSocket path), so one item never blocks the rest of the batch.
    /// </summary>
    /// <param name="server">Server client; its server-corrected clock decides expiry.</param>
    /// <param name="sink">Command dispatcher.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="pcId">This PC.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task that completes once every fetched command has been acked (or its ack failed).</returns>
    public static async Task DrainCommandsAsync(IServerClient server, IServerCommandSink sink, ILogger logger, Guid pcId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(logger);

        ServerCommandsResponse commands;
        try
        {
            commands = await server.GetCommandsAsync(pcId, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerApiException ex)
        {
            logger.LogWarning("Fetching pending commands failed: {Code}", ex.Code);
            return;
        }

        foreach (var envelope in commands.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ack = await ExecuteAsync(envelope, sink, server.ServerNow, logger, cancellationToken).ConfigureAwait(false);
            try
            {
                await server.AckCommandAsync(pcId, envelope.Id, ack, cancellationToken).ConfigureAwait(false);
            }
            catch (ServerApiException ex)
            {
                logger.LogWarning("Acking command {Id} failed: {Code}", envelope.Id, ex.Code);
            }
        }
    }

    private static async Task<CommandAck> ExecuteAsync(ServerCommandEnvelope envelope, IServerCommandSink sink, DateTimeOffset serverNow, ILogger logger, CancellationToken cancellationToken)
    {
        ServerCommand command;
        try
        {
            command = ServerCommand.FromEnvelope(envelope);
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning("Unknown pending command {Name} ({Id}): {Message}", envelope.Name, envelope.Id, ex.Message);
            return CommandAck.Failure(IpcError.Of(ErrorCode.NotFound, $"Unknown command '{envelope.Name}'"));
        }

        if (command.IsExpired(serverNow))
        {
            return CommandAck.Failure(IpcError.Timeout("Command expired before delivery"));
        }

        try
        {
            return await sink.HandleAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (IpcException ex)
        {
            return CommandAck.Failure(ex.Error);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Pending command {Id} ({Type}) handler threw", command.Id, command.Type);
            return CommandAck.Failure(IpcError.Internal(command.Id.ToString("D")));
        }
    }
}
