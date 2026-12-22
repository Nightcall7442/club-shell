using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClubShell.Agent.Games;
using ClubShell.Agent.Policy;
using ClubShell.Agent.Power;
using ClubShell.Agent.Remote;
using ClubShell.Agent.Session;
using ClubShell.Agent.Updates;
using ClubShell.Agent.Watchdog;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Sessions;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.IO;
using ClubShell.Core.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PcPolicy = ClubShell.Contracts.Pcs.Policy;
using ServerConfig = ClubShell.Contracts.Pcs.AgentServerConfig;
using ShellSettingsStore = ClubShell.Agent.Ipc.Handlers.ShellSettingsStore;

namespace ClubShell.Agent.Server;

/// <summary>
/// Sends a <see cref="ShellCommand"/> to the Shell over IPC (<c>shell.command</c> event). Declared here because the
/// IPC layer is written in parallel; the DI phase binds this to the pipe bridge. Used for <c>lock</c>/<c>unlock</c>
/// mirror events and <c>showAds</c>.
/// </summary>
public interface IShellCommandSender
{
    /// <summary>Delivers <paramref name="command"/> to the connected Shell (no-op / best-effort when the Shell is offline).</summary>
    ValueTask SendAsync(ShellCommand command, CancellationToken cancellationToken);
}

/// <summary>Sets the endpoint audio volume for the interactive session.</summary>
public interface IVolumeController
{
    /// <summary>Applies <paramref name="request"/> and returns the resulting state.</summary>
    ValueTask<VolumeState> SetAsync(SetVolumeRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Central dispatcher for <see cref="ServerCommand"/>s arriving over the WebSocket (<see cref="ServerConnection"/>) or
/// the REST heartbeat poll (<see cref="HeartbeatService"/>). Implements <see cref="IServerCommandSink"/> plus
/// <see cref="IPolicyRefresh"/> / <see cref="IConfigRefresh"/> (both declared in <c>Heartbeat.cs</c>). Every command is
/// deduplicated by id for <see cref="DedupeWindow"/> (at-least-once delivery), checked for expiry, honours
/// <c>supersedes</c> (cancels the still-running earlier command), runs under a per-command timeout and is audit-logged
/// with its <c>issuedBy</c>. Acks of executed <c>reboot</c>/<c>shutdown</c> commands are also kept on disk
/// (<see cref="PowerAckStore"/>), so a power command redelivered after the reboot it caused is answered, not re-run.
/// Handlers translate results into <see cref="CommandAck.Success{TResult}"/> /
/// <see cref="CommandAck.Failure"/> (<see cref="IpcException"/> maps to its <see cref="IpcError"/>). The ack itself is
/// sent by the transport: <see cref="ServerConnection"/> over the WS, <see cref="HeartbeatService"/> via
/// <c>POST /commands/{id}/ack</c> for the REST path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CommandReceiver : IServerCommandSink, IPolicyRefresh, IConfigRefresh
{
    /// <summary>How long a command id stays deduplicated (SERVER_API.md §6: 24 h).</summary>
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromHours(24);

    private const int MaxDedupeEntries = 1024;
    private const string PowerAcksFileName = "power-acks.json";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(5);

    private readonly ITokenStore _tokens;
    private readonly IServerClient _server;
    private readonly SettingsLoader _settingsLoader;
    private readonly SessionManager _sessions;
    private readonly SessionLock _sessionLock;
    private readonly AdminMessageService _adminMessages;
    private readonly PowerCommands _power;
    private readonly PowerScheduler _powerScheduler;
    private readonly GameLaunchService _games;
    private readonly GameLibrary _library;
    private readonly PolicyStore _policyStore;
    private readonly IPolicyEnforcer _policyEnforcer;
    private readonly ScreenCapture _screen;
    private readonly RemoteInputService _remoteInput;
    private readonly AgentUpdater _updater;
    private readonly IShellCommandSender _shell;
    private readonly IVolumeController? _volume;
    private readonly ShellSettingsStore? _shellSettings;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IClock _clock;
    private readonly ILogger<CommandReceiver> _logger;
    private volatile bool _configRejected;

    private readonly ConcurrentDictionary<Guid, SeenEntry> _seen = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _inflight = new();
    private readonly PowerAckStore _powerAcks;
    private readonly AdminMaintenance? _maintenance;
    private readonly IServiceProvider? _services;

    /// <summary>Creates the receiver. All dependencies are singletons.</summary>
    public CommandReceiver(
        ITokenStore tokens,
        IServerClient server,
        SettingsLoader settingsLoader,
        SessionManager sessions,
        SessionLock sessionLock,
        AdminMessageService adminMessages,
        PowerCommands power,
        PowerScheduler powerScheduler,
        GameLaunchService games,
        GameLibrary library,
        PolicyStore policyStore,
        IPolicyEnforcer policyEnforcer,
        ScreenCapture screen,
        RemoteInputService remoteInput,
        AgentUpdater updater,
        IShellCommandSender shell,
        IOptionsMonitor<AgentSettings> settings,
        IClock clock,
        ILogger<CommandReceiver> logger,
        IVolumeController? volume = null,
        ShellSettingsStore? shellSettings = null,
        AdminMaintenance? maintenance = null,
        IServiceProvider? services = null)
    {
        _maintenance = maintenance;
        _services = services;
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(settingsLoader);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(sessionLock);
        ArgumentNullException.ThrowIfNull(adminMessages);
        ArgumentNullException.ThrowIfNull(power);
        ArgumentNullException.ThrowIfNull(powerScheduler);
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(policyStore);
        ArgumentNullException.ThrowIfNull(policyEnforcer);
        ArgumentNullException.ThrowIfNull(screen);
        ArgumentNullException.ThrowIfNull(remoteInput);
        ArgumentNullException.ThrowIfNull(updater);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);

        _tokens = tokens;
        _server = server;
        _settingsLoader = settingsLoader;
        _sessions = sessions;
        _sessionLock = sessionLock;
        _adminMessages = adminMessages;
        _power = power;
        _powerScheduler = powerScheduler;
        _games = games;
        _library = library;
        _policyStore = policyStore;
        _policyEnforcer = policyEnforcer;
        _screen = screen;
        _remoteInput = remoteInput;
        _updater = updater;
        _shell = shell;
        _volume = volume;
        _shellSettings = shellSettings;
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _powerAcks = new PowerAckStore(Path.Combine(settings.CurrentValue.ResolvePersistentPath(settings.CurrentValue.Paths.Cache), PowerAcksFileName), clock, logger);
    }

    /// <inheritdoc />
    public async Task<CommandAck> HandleAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        PruneSeen();

        if (_seen.TryGetValue(command.Id, out var existing))
        {
            _logger.LogDebug("Duplicate command {Id} ({Type}); returning cached ack", command.Id, command.Type);
            return await existing.Result.ConfigureAwait(false);
        }

        if (_powerAcks.TryGet(command.Id, out var executed))
        {
            _logger.LogInformation("Power command {Id} ({Type}) was executed before a restart; returning its ack", command.Id, command.Type);
            Remember(command.Id, Task.FromResult(executed));
            return executed;
        }

        if (command.Supersedes is { } superseded && _inflight.TryGetValue(superseded, out var supersededCts))
        {
            _logger.LogInformation("Command {Id} supersedes {Superseded}; cancelling the earlier command", command.Id, superseded);
            try
            {
                supersededCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The superseded command already completed.
            }
        }

        if (command.IsExpired(_server.ServerNow))
        {
            _logger.LogInformation("Command {Id} ({Type}) expired before delivery", command.Id, command.Type);
            var expiredAck = CommandAck.Failure(IpcError.Timeout("Command expired before delivery"));
            Remember(command.Id, Task.FromResult(expiredAck));
            return expiredAck;
        }

        var completion = new TaskCompletionSource<CommandAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_seen.TryAdd(command.Id, new SeenEntry(completion.Task, _clock.UtcNow)))
        {
            return await _seen[command.Id].Result.ConfigureAwait(false);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(CommandTimeout);
        _inflight[command.Id] = cts;

        _logger.LogInformation("Server command {Id} {Type} issuedBy={IssuedBy}", command.Id, command.Type, command.IssuedBy ?? "-");
        CommandAck ack;
        try
        {
            ack = await DispatchAsync(command, cts.Token).ConfigureAwait(false);
        }
        catch (IpcException ex)
        {
            ack = CommandAck.Failure(ex.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _inflight.TryRemove(command.Id, out _);
            _seen.TryRemove(command.Id, out _);
            completion.TrySetCanceled(cancellationToken);
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Command {Id} ({Type}) timed out or was superseded", command.Id, command.Type);
            ack = CommandAck.Failure(IpcError.Timeout("Command timed out or was superseded"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Command {Id} ({Type}) handler threw", command.Id, command.Type);
            ack = CommandAck.Failure(IpcError.Internal(command.Id.ToString("D")));
        }
        finally
        {
            _inflight.TryRemove(command.Id, out _);
        }

        if (command.Type is ServerCommandType.Reboot or ServerCommandType.Shutdown)
        {
            _powerAcks.Save(command.Id, ack);
        }

        completion.TrySetResult(ack);
        return ack;
    }

    /// <inheritdoc />
    public Task RefreshAsync(CancellationToken cancellationToken) => RefreshPolicyAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> RefreshAsync(RefreshConfigCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        _configRejected = false;
        var refreshed = await RefreshConfigInternalAsync(command, cancellationToken).ConfigureAwait(false);

        // Asking again would bring the same document: the heartbeat waits for the owner's next change instead.
        return _configRejected ? [.. refreshed, "config"] : refreshed;
    }

    private Task<CommandAck> DispatchAsync(ServerCommand command, CancellationToken cancellationToken) => command.Type switch
    {
        ServerCommandType.Lock => LockAsync(command, cancellationToken),
        ServerCommandType.Unlock => UnlockAsync(cancellationToken),
        ServerCommandType.Message => MessageAsync(command, cancellationToken),
        ServerCommandType.Reboot => PowerAsync(command, reboot: true, cancellationToken),
        ServerCommandType.Shutdown => PowerAsync(command, reboot: false, cancellationToken),
        ServerCommandType.Wake => WakeAsync(command, cancellationToken),
        ServerCommandType.EndSession => EndSessionAsync(command, cancellationToken),
        ServerCommandType.ExtendSession => ExtendSessionAsync(command, cancellationToken),
        ServerCommandType.LaunchGame => LaunchGameAsync(command, cancellationToken),
        ServerCommandType.KillGame => KillGameAsync(command, cancellationToken),
        ServerCommandType.SetPolicy => SetPolicyAsync(command, cancellationToken),
        ServerCommandType.ReloadPolicy => ReloadPolicyAsync(cancellationToken),
        ServerCommandType.Screenshot => ScreenshotAsync(command, cancellationToken),
        ServerCommandType.RemoteControlStart => RemoteControlStartAsync(command, cancellationToken),
        ServerCommandType.RemoteControlStop => RemoteControlStopAsync(command, cancellationToken),
        ServerCommandType.Update => UpdateAsync(command, cancellationToken),
        ServerCommandType.ShowAds => ShowAdsAsync(command, cancellationToken),
        ServerCommandType.SetVolume => SetVolumeAsync(command, cancellationToken),
        ServerCommandType.RefreshConfig => RefreshConfigAsync(command, cancellationToken),
        ServerCommandType.ResetProfile => ResetProfileAsync(command, cancellationToken),
        _ => throw new IpcException(IpcError.UnknownMessage(command.Type.ToWireName())),
    };

    /// <summary>«Сбросить профиль игрока» from the cash desk (SHELL_CHANGES 76): acked once the reset has started.</summary>
    private async Task<CommandAck> ResetProfileAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        // Resolved here, not injected: the reset service reaches the Shell's pipe, which reaches this receiver.
        if (_services?.GetService(typeof(Users.IProfileResetTrigger)) is not Users.IProfileResetTrigger reset)
        {
            throw new IpcException(IpcError.UnknownMessage(command.Type.ToWireName()));
        }

        string by = command.IssuedBy is { Length: > 0 } who ? $"the cash desk ({who})" : "the cash desk";
        return CommandAck.Success(await reset.ResetForStaffAsync(by, cancellationToken).ConfigureAwait(false));
    }

    private async Task<CommandAck> LockAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = command.PayloadAs<LockCommand>() ?? new LockCommand();
        // The cash desk wants this PC sealed: an administrator's maintenance window ends too (SHELL_CHANGES 49).
        _maintenance?.End("locked from the cash desk");
        if (_sessions.State.IsOpen())
        {
            // A staff lock: the player's PIN or password does not open it, only the cash desk's unlock (G5).
            _ = await _sessionLock.LockByStaffAsync(payload.Reason, cancellationToken).ConfigureAwait(false);
        }

        await _shell.SendAsync(ShellCommand.Of(ShellCommandKind.Lock, payload, Guid.NewGuid()), cancellationToken).ConfigureAwait(false);
        return CommandAck.Success();
    }

    private async Task<CommandAck> UnlockAsync(CancellationToken cancellationToken)
    {
        if (_sessions.State == SessionState.Locked)
        {
            _ = await _sessionLock.UnlockByStaffAsync(cancellationToken).ConfigureAwait(false);
        }

        await _shell.SendAsync(new ShellCommand(ShellCommandKind.Unlock, null, Guid.NewGuid()), cancellationToken).ConfigureAwait(false);
        return CommandAck.Success();
    }

    private async Task<CommandAck> MessageAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var message = Require<MessageCommand>(command);
        var result = await _adminMessages.DeliverAsync(message, cancellationToken).ConfigureAwait(false);
        if (message.RequiresAck)
        {
            // The first ack reports delivery; a second, out-of-band ack is sent when the user acknowledges.
            _ = Task.Run(() => SendUserAckAsync(command.Id, message.Id), CancellationToken.None);
        }

        return CommandAck.Success(result);
    }

    private async Task SendUserAckAsync(Guid commandId, Guid messageId)
    {
        try
        {
            var result = await _adminMessages.WaitForAckAsync(messageId, CancellationToken.None).ConfigureAwait(false);
            if (result.AckedAt is null || _tokens.Agent?.PcId is not { } pcId)
            {
                return;
            }

            await _server.AckCommandAsync(pcId, commandId, CommandAck.Success(result), CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("Sent user acknowledgement for admin message command {CommandId}", commandId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Sending the user acknowledgement for command {CommandId} failed", commandId);
        }
    }

    private async Task<CommandAck> PowerAsync(ServerCommand command, bool reboot, CancellationToken cancellationToken)
    {
        var payload = Require<PowerCommand>(command);
        var result = reboot
            ? await _power.RebootAsync(payload.DelaySec, payload.Message, payload.Force, cancellationToken).ConfigureAwait(false)
            : await _power.ShutdownAsync(payload.DelaySec, payload.Message, payload.Force, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(result);
    }

    private async Task<CommandAck> WakeAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<WakeCommand>(command);
        if (!_settings.CurrentValue.Power.WolEnabled)
        {
            return CommandAck.Failure(IpcError.PolicyDenied("power.wolEnabled"));
        }

        var sent = await _powerScheduler.WakeAsync(payload.TargetMac, cancellationToken).ConfigureAwait(false);
        return sent
            ? CommandAck.Success()
            : CommandAck.Failure(IpcError.Of(ErrorCode.ServerUnavailable, $"Wake-on-LAN packet to {payload.TargetMac} could not be sent"));
    }

    /// <summary>
    /// <c>endSession</c>: the session ends here; the ack waits until the player's saves are handed back
    /// (<c>profile.detach</c>, at most the detach timeout + 20 s): a sign-in on another PC that ended this session lays them
    /// out only after this ack (SHELL_CHANGES 92, <c>GET /sessions/{id}/handoff</c>).
    /// </summary>
    private async Task<CommandAck> EndSessionAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<EndSessionCommand>(command);
        if (_sessions.Current is { } current && current.Id != payload.SessionId)
        {
            await WaitSavesReleasedAsync(cancellationToken).ConfigureAwait(false);
            return CommandAck.Failure(IpcError.NotFound($"Session {payload.SessionId}"));
        }

        var result = await _sessions.EndAsync(payload.Reason, cancellationToken).ConfigureAwait(false);
        await WaitSavesReleasedAsync(cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(new SessionResult(result.Session));
    }

    private async Task WaitSavesReleasedAsync(CancellationToken cancellationToken)
    {
        // Resolved here, not injected: the saves service reaches the Shell's pipe, which reaches this receiver.
        if (_services?.GetService(typeof(Saves.IPlayerSaves)) is not Saves.IPlayerSaves saves || !saves.Busy)
        {
            return;
        }

        var max = TimeSpan.FromSeconds(_settings.CurrentValue.Games.PlayerSaves.DetachTimeoutSec + 20);
        if (!await saves.WaitReleasedAsync(max, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("endSession acked before the saves were handed back (not within {Max})", max);
        }
    }

    private async Task<CommandAck> ExtendSessionAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<ExtendSessionCommand>(command);
        if (_sessions.Current is { } current && current.Id != payload.SessionId)
        {
            return CommandAck.Failure(IpcError.NotFound($"Session {payload.SessionId}"));
        }

        if (!payload.Charge)
        {
            // SERVER_API.md §6.1: already billed server-side, so adopt the server's view (GET /sessions/current)
            // instead of POST /extend, which would charge the wallet a second time.
            await _sessions.SyncWithServerAsync(cancellationToken).ConfigureAwait(false);
            var adopted = _sessions.Current ?? throw new IpcException(IpcError.SessionNotActive());
            return CommandAck.Success(new SessionResult(adopted));
        }

        var session = await _sessions.ExtendAsync(payload.Minutes, null, command.Id, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(new SessionResult(session));
    }

    private async Task<CommandAck> LaunchGameAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var request = Require<LaunchRequest>(command);
        var result = await _games.LaunchAsync(request, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(result);
    }

    private async Task<CommandAck> KillGameAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<KillGameCommand>(command);
        var response = await _games.KillAsync(new GamesKillRequest(payload.GameId, payload.Pid, payload.Force), cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(response);
    }

    private async Task<CommandAck> SetPolicyAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var policy = Require<PcPolicy>(command);
        var problems = PolicyStore.Validate(policy);
        if (problems.Count > 0)
        {
            return CommandAck.Failure(IpcError.Validation("policy", string.Join("; ", problems)));
        }

        await _policyStore.SaveAsync(policy, cancellationToken).ConfigureAwait(false);
        var applied = await _policyEnforcer.ApplyAsync(policy, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(new SetPolicyResult(policy.Version, applied.Applied));
    }

    private async Task<CommandAck> ReloadPolicyAsync(CancellationToken cancellationToken)
    {
        var version = await RefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(new ReloadPolicyResult(version));
    }

    private async Task<int> RefreshPolicyAsync(CancellationToken cancellationToken)
    {
        var (policy, source) = await _policyStore.LoadAsync(force: true, cancellationToken).ConfigureAwait(false);
        var applied = await _policyEnforcer.ApplyAsync(policy, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Policy v{Version} reloaded from {Source}; applied={Applied}", policy.Version, source, applied.Applied);
        return policy.Version;
    }

    private async Task<CommandAck> ScreenshotAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<ScreenshotCommand>(command);
        var result = await _screen.CaptureAndUploadAsync(payload, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(result);
    }

    private async Task<CommandAck> RemoteControlStartAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<RemoteControlStartCommand>(command);
        var result = await _remoteInput.StartAsync(payload, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(result);
    }

    private async Task<CommandAck> RemoteControlStopAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<RemoteControlStopCommand>(command);
        var result = await _remoteInput.StopAsync(payload, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(result);
    }

    private async Task<CommandAck> UpdateAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<UpdateCommand>(command);
        var result = await _updater.HandleCommandAsync(payload, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(result);
    }

    private async Task<CommandAck> ShowAdsAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<ShowAdsArgs>(command);
        await _shell.SendAsync(ShellCommand.Of(ShellCommandKind.ShowAds, payload, Guid.NewGuid()), cancellationToken).ConfigureAwait(false);
        return CommandAck.Success();
    }

    private async Task<CommandAck> SetVolumeAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = Require<SetVolumeRequest>(command);
        var level = Math.Clamp(payload.Level, 0, 100);
        // ponytail: audio lives in the interactive session, not session 0. When a session-side controller is bound we
        // apply through it; otherwise the level is echoed and the Shell applies it via its own sys.setVolume handler.
        if (_volume is { } volume)
        {
            var state = await volume.SetAsync(payload with { Level = level }, cancellationToken).ConfigureAwait(false);
            return CommandAck.Success(state);
        }

        _logger.LogInformation("SetVolume {Level} (muted={Muted}) recorded; applied by the Shell mixer", level, payload.Muted ?? false);
        return CommandAck.Success(new VolumeState(level, payload.Muted ?? false));
    }

    private async Task<CommandAck> RefreshConfigAsync(ServerCommand command, CancellationToken cancellationToken)
    {
        var payload = command.PayloadAs<RefreshConfigCommand>() ?? new RefreshConfigCommand();
        var refreshed = await RefreshConfigInternalAsync(payload, cancellationToken).ConfigureAwait(false);
        return CommandAck.Success(new RefreshConfigResult(refreshed));
    }

    private async Task<IReadOnlyList<string>> RefreshConfigInternalAsync(RefreshConfigCommand command, CancellationToken cancellationToken)
    {
        var refreshed = new List<string>();
        var all = command.IsAll;

        if ((all || command.Config == true) && await RefreshServerConfigAsync(cancellationToken).ConfigureAwait(false))
        {
            refreshed.Add("config");
        }

        if (all || command.Games == true || command.Apps == true)
        {
            try
            {
                if (await _library.HandleRefreshConfigAsync(command, cancellationToken).ConfigureAwait(false) || command.Games == true || all)
                {
                    refreshed.Add("games");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Refreshing the game catalogue failed");
            }
        }

        // tariffs, products and themes have no Agent-side cache; the Shell re-fetches them on demand.
        foreach (var (requested, name) in new[] { (command.Tariffs == true, "tariffs"), (command.Products == true, "products"), (command.Themes == true, "themes") })
        {
            if (requested)
            {
                refreshed.Add(name);
            }
        }

        _logger.LogInformation("RefreshConfig applied: {Refreshed}", refreshed.Count == 0 ? "-" : string.Join(", ", refreshed));
        return refreshed;
    }

    private async Task<bool> RefreshServerConfigAsync(CancellationToken cancellationToken)
    {
        if (_tokens.Agent?.PcId is not { } pcId)
        {
            return false;
        }

        try
        {
            var response = await _server.GetConfigAsync(pcId, null, cancellationToken).ConfigureAwait(false);
            if (response.Value is { } config)
            {
                // Shell first: an Agent section that fails validation must not leave every Shell feature switched on.
                ApplyShellOverride(config);
                _settingsLoader.ApplyServerOverrides(config);
                return true;
            }
        }
        catch (OptionsValidationException ex)
        {
            _configRejected = true;
            _logger.LogError(ex, "The server config has invalid agent settings; the previous ones stay in force");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Refreshing server config failed");
        }

        return false;
    }

    /// <summary>
    /// Writes the server's <c>shell</c> block (feature flags, theme, locale, ads, idle) into <c>shell.json</c>.
    /// <see cref="SettingsLoader.ApplyServerOverrides"/> only covers the Agent's own sections, so without this the
    /// UI keeps every feature on and calls endpoints the server never implemented.
    /// </summary>
    private void ApplyShellOverride(ServerConfig config)
    {
        if (config.Shell is not { } shell || _shellSettings is null)
        {
            return;
        }

        try
        {
            shell = WithServerMedia(shell, _settings.CurrentValue.Server?.BaseUrl);
            var applied = _shellSettings.ApplyServerOverride(shell);
            _logger.LogInformation("Shell config from the server applied: theme {Theme}, locale {Locale}, features {Features}", applied.Theme, applied.Locale, applied.Features);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Shell config from the server could not be written to shell.json");
        }
    }

    /// <summary>
    /// The club's own pictures (D-93) come as paths on the server (<c>/api/v1/media/{id}</c>): put the server's address
    /// in front, so the Shell loads them over the network instead of looking for a local file of that name.
    /// </summary>
    public static ClubShell.Contracts.Pcs.ShellConfigOverride WithServerMedia(ClubShell.Contracts.Pcs.ShellConfigOverride shell, string? serverBaseUrl)
    {
        if (shell.Club is not { } club || !Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var server))
        {
            return shell;
        }

        string? Abs(string? url) => OnServer(url, server);

        return shell with
        {
            Club = club with
            {
                LogoUrl = Abs(club.LogoUrl),
                WallpaperUrl = Abs(club.WallpaperUrl),
                Banners = club.Banners?.Select(b => b with { ImageUrl = Abs(b.ImageUrl) ?? b.ImageUrl }).ToList(),
                Screensaver = club.Screensaver is { } ss
                    ? ss with { Items = [.. ss.Items.Select(i => i with { Url = Abs(i.Url) ?? i.Url })] }
                    : null,
            },
        };
    }

    /// <summary>
    /// A path on the club's server (<c>/api/v1/media/{id}</c>, <c>/api/v1/trailers/{id}</c>) with the server's address in
    /// front; a full URL, a local path or nothing stays as it is.
    /// </summary>
    public static string? OnServer(string? url, Uri? server) =>
        server is not null && url is { Length: > 1 } && url[0] == '/' && url[1] != '/' ? new Uri(server, url).ToString() : url;

    private static TPayload Require<TPayload>(ServerCommand command)
        where TPayload : class
        => command.PayloadAs<TPayload>() ?? throw new IpcException(IpcError.Validation("payload", $"{command.Type.ToWireName()} requires a payload"));

    private void Remember(Guid id, Task<CommandAck> result) => _seen[id] = new SeenEntry(result, _clock.UtcNow);

    private void PruneSeen()
    {
        if (_seen.IsEmpty)
        {
            return;
        }

        var cutoff = _clock.UtcNow - DedupeWindow;
        foreach (var pair in _seen)
        {
            if (pair.Value.At < cutoff)
            {
                _seen.TryRemove(pair.Key, out _);
            }
        }

        if (_seen.Count <= MaxDedupeEntries)
        {
            return;
        }

        foreach (var pair in _seen.OrderBy(static e => e.Value.At).Take(_seen.Count - MaxDedupeEntries))
        {
            _seen.TryRemove(pair.Key, out _);
        }
    }

    private sealed record SeenEntry(Task<CommandAck> Result, DateTimeOffset At);
}

/// <summary>
/// Acks of executed <c>reboot</c>/<c>shutdown</c> commands, kept for <see cref="CommandReceiver.DedupeWindow"/> in one
/// small JSON file (<c>cache/power-acks.json</c>, rewritten atomically). When the ack did not leave before the PC went
/// down, the server redelivers the command after boot; it is then answered with this ack instead of rebooting again.
/// </summary>
public sealed class PowerAckStore
{
    private readonly string _path;
    private readonly IClock _clock;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Dictionary<Guid, (CommandAck Ack, DateTimeOffset At)>? _acks;

    /// <summary>Creates the store over <paramref name="path"/>; the file is read on first use.</summary>
    public PowerAckStore(string path, IClock clock, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _path = path;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The ack recorded for <paramref name="commandId"/> within the dedupe window.</summary>
    public bool TryGet(Guid commandId, [NotNullWhen(true)] out CommandAck? ack)
    {
        lock (_gate)
        {
            ack = Load().TryGetValue(commandId, out var entry) && entry.At > _clock.UtcNow - CommandReceiver.DedupeWindow ? entry.Ack : null;
            return ack is not null;
        }
    }

    /// <summary>Records <paramref name="ack"/> and rewrites the file without the entries older than the dedupe window.</summary>
    public void Save(Guid commandId, CommandAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        lock (_gate)
        {
            var acks = Load();
            var now = _clock.UtcNow;
            acks[commandId] = (ack, now);
            var root = new JsonObject();
            foreach (var (id, entry) in acks.ToList())
            {
                if (entry.At <= now - CommandReceiver.DedupeWindow)
                {
                    acks.Remove(id);
                    continue;
                }

                root[id.ToString("D")] = new JsonObject
                {
                    ["at"] = entry.At.ToString("O", CultureInfo.InvariantCulture),
                    ["ack"] = JsonNode.Parse(JsonDefaults.Serialize(entry.Ack)),
                };
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                AtomicFile.WriteAllText(_path, root.ToJsonString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not persist the ack of power command {Id} to {Path}", commandId, _path);
            }
        }
    }

    private Dictionary<Guid, (CommandAck Ack, DateTimeOffset At)> Load()
    {
        if (_acks is not null)
        {
            return _acks;
        }

        _acks = new();
        try
        {
            if (StateFile.Read(_path, static bytes => JsonNode.Parse(bytes), _logger) is JsonObject root)
            {
                foreach (var (key, node) in root)
                {
                    if (Guid.TryParse(key, out var id)
                        && DateTimeOffset.TryParse(node?["at"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                        && node?["ack"] is { } ackNode
                        && JsonDefaults.Deserialize<CommandAck>(ackNode.ToJsonString()) is { } ack)
                    {
                        _acks[id] = (ack, at);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            _logger.LogWarning(ex, "Could not read executed power commands from {Path}", _path);
        }

        return _acks;
    }
}
