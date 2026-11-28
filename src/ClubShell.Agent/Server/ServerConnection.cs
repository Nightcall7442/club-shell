using System.Text.Json.Nodes;
using System.Runtime.Versioning;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Http;
using ClubShell.Core.Realtime;
using ClubShell.Core.Security;
using ClubShell.Windows.Hardware;
using ClubShell.Windows.Network;
using ClubShell.Windows.Registry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClubShell.Agent.Server;

/// <summary>
/// Receives normalized <see cref="ServerCommand"/>s (from the WebSocket or the REST fallback poll) and dispatches
/// them. Implemented by the command receiver; declared here so <see cref="ServerConnection"/> and
/// <see cref="HeartbeatService"/> can route commands without a compile-time dependency on it.
/// </summary>
public interface IServerCommandSink
{
    /// <summary>Handles one command and returns the ack sent back to the server.</summary>
    Task<CommandAck> HandleAsync(ServerCommand command, CancellationToken cancellationToken);
}

/// <summary>Delivers server pushes (<see cref="WsPushKind"/>) to the Shell over IPC.</summary>
public interface IServerPushSink
{
    /// <summary>Publishes a decoded push; <paramref name="payload"/> is the raw frame body.</summary>
    ValueTask PublishAsync(WsPushKind kind, System.Text.Json.JsonElement? payload, CancellationToken cancellationToken);
}

/// <summary>Forwards connectivity transitions to the Shell as <c>sys.connectivity</c> events.</summary>
public interface IConnectivityEventSink
{
    /// <summary>Publishes a connectivity transition.</summary>
    ValueTask PublishAsync(ConnectivityEvent connectivity, CancellationToken cancellationToken);
}

/// <summary>
/// What the IPC handlers read of the server link: whether the server is reachable now and the PC's id. Implemented by
/// <see cref="ServerConnection"/>; a seam for tests, which cannot open the WebSocket.
/// </summary>
public interface IServerLinkState
{
    /// <summary>Current connectivity (driven by the WebSocket).</summary>
    ConnectivityState Connectivity { get; }

    /// <summary>Time of the last connectivity transition.</summary>
    DateTimeOffset ConnectivitySince { get; }

    /// <summary>Assigned PC id once registered; <see langword="null"/> before then.</summary>
    Guid? PcId { get; }
}

/// <summary>
/// Owns the Agent's relationship with the central server (SERVER_API.md §2, §6): reuses or refreshes stored tokens and
/// registers the PC only without them or when the server rejects the refresh (D-78), keeps the access token fresh
/// (refreshing it shortly before <c>exp</c> and reconnecting the live socket with
/// it), and runs the <see cref="RealtimeClient"/> WebSocket under a <see cref="Reconnector"/>. Commands are routed to <see cref="IServerCommandSink"/>, pushes to
/// <see cref="IServerPushSink"/>, and connectivity transitions to <see cref="IConnectivityEventSink"/>. Registered as
/// a singleton and as an <see cref="IHostedService"/>; other services take it to read <see cref="PcId"/>,
/// <see cref="IsOnline"/> and <see cref="ServerTimeOffset"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServerConnection : IHostedService, IServerLinkState, IDisposable
{
    private const string IdentityFileName = "agent-identity.json";
    private static readonly TimeSpan TokenRefreshLeeway = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Floor on the wait before a proactive refresh + reconnect. A token that still looks expired right after a refresh
    /// (clock offset not learned yet) would otherwise refresh and reconnect in a tight loop.
    /// </summary>
    public static readonly TimeSpan MinRefreshDelay = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan MaxTimerWait = TimeSpan.FromDays(1);

    private readonly IServerClient _server;
    private readonly ITokenStore _tokens;
    private readonly RealtimeClient _realtime;
    private readonly HardwareInventory _hardware;
    private readonly Hwid _hwid;
    private readonly NetworkProbe _network;
    private readonly IClock _clock;
    private readonly IOptionsMonitor<AgentSettings> _settings;
    private readonly IServerCommandSink _commandSink;
    private readonly IServerPushSink _pushSink;
    private readonly IConnectivityEventSink _connectivitySink;
    private readonly IOfflineQueueDepth _queueDepth;
    private readonly ILogger<ServerConnection> _logger;
    private readonly Reconnector _reconnector;

    private CancellationTokenSource? _cts;
    private Task? _runner;
    private Guid? _pcId;
    private ConnectivityState _connectivity = ConnectivityState.Offline;
    private DateTimeOffset _connectivitySince;
    private int _disposed;

    /// <summary>Creates the connection. All dependencies are singletons.</summary>
    public ServerConnection(
        IServerClient server,
        ITokenStore tokens,
        RealtimeClient realtime,
        HardwareInventory hardware,
        Hwid hwid,
        NetworkProbe network,
        IClock clock,
        IOptionsMonitor<AgentSettings> settings,
        IServerCommandSink commandSink,
        IServerPushSink pushSink,
        IConnectivityEventSink connectivitySink,
        IOfflineQueueDepth queueDepth,
        ILogger<ServerConnection> logger,
        ILogger<Reconnector> reconnectorLogger)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(realtime);
        ArgumentNullException.ThrowIfNull(hardware);
        ArgumentNullException.ThrowIfNull(hwid);
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(commandSink);
        ArgumentNullException.ThrowIfNull(pushSink);
        ArgumentNullException.ThrowIfNull(connectivitySink);
        ArgumentNullException.ThrowIfNull(queueDepth);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(reconnectorLogger);

        _server = server;
        _tokens = tokens;
        _realtime = realtime;
        _hardware = hardware;
        _hwid = hwid;
        _network = network;
        _clock = clock;
        _settings = settings;
        _commandSink = commandSink;
        _pushSink = pushSink;
        _connectivitySink = connectivitySink;
        _queueDepth = queueDepth;
        _logger = logger;
        _reconnector = new Reconnector(clock, reconnectorLogger);
        _connectivitySince = clock.UtcNow;
    }

    /// <summary>Raised on every connectivity transition (online/offline).</summary>
    public event EventHandler<ConnectivityState>? StateChanged;

    /// <summary>Current connectivity state, driven by the WebSocket connection.</summary>
    public ConnectivityState Connectivity => _connectivity;

    /// <inheritdoc />
    public DateTimeOffset ConnectivitySince => _connectivitySince;

    /// <summary><see langword="true"/> while the WebSocket is connected.</summary>
    public bool IsOnline => _realtime.IsConnected;

    /// <summary>Assigned PC id once registered (or loaded from the identity file); <see langword="null"/> before then.</summary>
    public Guid? PcId => _pcId ?? _tokens.Agent?.PcId;

    /// <summary>Estimated server-clock offset (positive when the server clock is ahead).</summary>
    public TimeSpan ServerTimeOffset => _server.ServerTimeOffset;

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = new CancellationTokenSource();
        _pcId = LoadPersistedPcId();

        _reconnector.StateChanged += OnReconnectorStateChanged;
        _realtime.ConnectivityChanged += OnRealtimeConnectivityChanged;
        _realtime.PushReceived += OnPushReceived;
        _realtime.CommandHandler = (command, ct) => _commandSink.HandleAsync(command, ct);

        // The registration + connect loop runs in the background so the host starts promptly.
        _runner = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _reconnector.StateChanged -= OnReconnectorStateChanged;
        _realtime.ConnectivityChanged -= OnRealtimeConnectivityChanged;
        _realtime.PushReceived -= OnPushReceived;
        _realtime.CommandHandler = null;

        if (_cts is { } cts)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (_runner is { } runner)
        {
            try
            {
                await runner.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stop timed out or was cancelled; the runner observes its own token.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Server connection runner faulted during shutdown");
            }
        }

        SetConnectivity(ConnectivityState.Offline);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _cts?.Dispose();
        _reconnector.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        // D-110: an unexpected error no longer ends the link for the life of the process (the PC would stay offline until a
        // restart); the loop starts over after a pause. Stored tokens are reused, so this never registers on its own.
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _tokens.LoadAsync(cancellationToken).ConfigureAwait(false);
                await DropForeignIdentityAsync(cancellationToken).ConfigureAwait(false);
                await EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);
                await _reconnector.RunAsync(ConnectAndRunAsync, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return; // Normal shutdown.
            }
            catch (Exception ex)
            {
                var delay = SupervisedHostedService.DelayFor(++failures);
                _logger.LogError(ex, "Server connection loop stopped unexpectedly; starting it again in {Delay}", delay);
                try
                {
                    await _clock.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// A disk cloned from another PC without <c>prepare-image</c> carries that PC's tokens and id: once the hardware id says
    /// the kept identity is another machine's (<see cref="Hwid.ForeignIdentityDiscarded"/>, D-110), they are dropped and this
    /// PC registers as itself, instead of working as — and fighting over the record of — the PC it was cloned from.
    /// </summary>
    private async Task DropForeignIdentityAsync(CancellationToken cancellationToken)
    {
        await _hwid.GetAsync(cancellationToken).ConfigureAwait(false);
        if (!_hwid.ForeignIdentityDiscarded)
        {
            return;
        }

        _logger.LogWarning("This disk was cloned from PC {PcId}; its tokens and PC id are dropped and this PC registers as itself", PcId);
        await _tokens.ClearAsync(cancellationToken).ConfigureAwait(false);
        _pcId = null;
        try
        {
            File.Delete(IdentityPath());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the agent identity file at {Path}", IdentityPath());
        }
    }

    /// <summary>Refresh first, register only when the refresh is rejected (D-78, <see cref="AgentCredentials"/>).</summary>
    private async Task EnsureRegisteredAsync(CancellationToken cancellationToken)
    {
        await AgentCredentials.EnsureAsync(_server, _tokens, RegisterOnceAsync, _clock, TokenRefreshLeeway, _logger, cancellationToken).ConfigureAwait(false);
        if (_tokens.Agent is { } tokens && tokens.PcId != _pcId)
        {
            _pcId = tokens.PcId;
            await PersistPcIdAsync(tokens.PcId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether Windows setup is still running (<see cref="WindowsSetup.IsInProgress()"/>); replaceable for tests. A
    /// registration waits while it is, polled every <see cref="WindowsSetupPollInterval"/>.
    /// </summary>
    public Func<bool> WindowsSetupInProgress { get; set; } = WindowsSetup.IsInProgress;

    /// <summary>Poll interval of <see cref="WindowsSetupInProgress"/> while a registration waits.</summary>
    public static TimeSpan WindowsSetupPollInterval { get; } = TimeSpan.FromSeconds(15);

    private async Task RegisterOnceAsync(CancellationToken cancellationToken)
    {
        await WaitForWindowsSetupAsync(cancellationToken).ConfigureAwait(false);
        var hardware = await _hardware.GetAsync(cancellationToken).ConfigureAwait(false);
        var hwid = await _hwid.GetAsync(cancellationToken).ConfigureAwait(false);
        var net = _network.GetInfo();
        // D-110: the machine identity the server recognises this PC by if its HWID ever changes; a clone shares the
        // MachineGuid but not the MACs.
        var request = new AgentRegisterRequest(
            hwid,
            Environment.MachineName,
            ClubShellVersion.Current,
            hardware,
            net.Ip,
            net.Mac,
            _pcId,
            _hardware.MachineGuid,
            _hardware.PhysicalMacs());

        var response = await _server.RegisterAsync(request, cancellationToken).ConfigureAwait(false);
        _pcId = response.PcId;
        await PersistPcIdAsync(response.PcId, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Registered as PC {PcId} ({PcName}, zone {Zone})", response.PcId, response.Pc.Name, response.Pc.Zone);
    }

    /// <summary>
    /// Holds a registration while Windows setup (specialize, OOBE) is still running on a freshly imaged PC: the machine
    /// still has a temporary name then and would be registered under it, with a HWID read before setup finished
    /// (SHELL_CHANGES 35).
    /// </summary>
    private async Task WaitForWindowsSetupAsync(CancellationToken cancellationToken)
    {
        var logged = false;
        while (WindowsSetupInProgress())
        {
            if (!logged)
            {
                _logger.LogInformation("Windows setup is still running; registration waits until it finishes");
                logged = true;
            }

            await _clock.Delay(WindowsSetupPollInterval, cancellationToken).ConfigureAwait(false);
        }

        if (logged)
        {
            _logger.LogInformation("Windows setup finished; registering");
        }
    }

    /// <summary>
    /// Waits until <paramref name="leeway"/> before the current agent token expires (by <paramref name="serverNow"/>, as
    /// <c>exp</c> is server time), but at least <see cref="MinRefreshDelay"/>, refreshes it (unless another caller
    /// already replaced it) and calls <paramref name="reconnect"/> so the open WebSocket switches to the new token before
    /// the server closes it with 4401 at <c>exp</c>.
    /// </summary>
    public static async Task RefreshBeforeExpiryAsync(
        ITokenStore tokens,
        Func<CancellationToken, Task> refresh,
        Action reconnect,
        IClock clock,
        Func<DateTimeOffset> serverNow,
        TimeSpan leeway,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(refresh);
        ArgumentNullException.ThrowIfNull(reconnect);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(serverNow);
        if (tokens.Agent is not { } current)
        {
            return;
        }

        var wait = current.ExpiresAt - leeway - serverNow();
        if (wait < MinRefreshDelay)
        {
            wait = MinRefreshDelay;
        }

        do
        {
            await clock.Delay(wait < MaxTimerWait ? wait : MaxTimerWait, cancellationToken).ConfigureAwait(false);
        }
        while ((wait = current.ExpiresAt - leeway - serverNow()) > TimeSpan.Zero);

        if (tokens.Agent?.AccessToken == current.AccessToken)
        {
            await refresh(cancellationToken).ConfigureAwait(false);
        }

        reconnect();
    }

    private async Task ConnectAndRunAsync(CancellationToken cancellationToken)
    {
        await EnsureFreshTokenAsync(cancellationToken).ConfigureAwait(false);

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var refresher = RefreshLiveTokenAsync(connection.Token);
        try
        {
            await _realtime.RunAsync(_reconnector.MarkConnected, cancellationToken).ConfigureAwait(false);
        }
        catch (ServerApiException ex) when (ex.IsAuthFailure)
        {
            _logger.LogWarning("WebSocket rejected the token; refreshing before the next attempt");
            await RefreshOrReregisterAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await connection.CancelAsync().ConfigureAwait(false);
            await refresher.ConfigureAwait(false);
        }
    }

    private async Task RefreshLiveTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshBeforeExpiryAsync(_tokens, RefreshOrReregisterAsync, _reconnector.TriggerReconnect, _clock, () => _server.ServerNow, TokenRefreshLeeway, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Agent token refreshed before expiry; reconnecting the WebSocket with the new token");
        }
        catch (OperationCanceledException)
        {
            // The connection ended first.
        }
        catch (Exception ex)
        {
            // Not fatal: the server closes the socket with 4401 at exp and the reconnect path refreshes then.
            _logger.LogWarning(ex, "Refreshing the agent token before expiry failed");
        }
    }

    private async Task EnsureFreshTokenAsync(CancellationToken cancellationToken)
    {
        if (_tokens.Agent is not { } tokens)
        {
            await EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (tokens.IsExpired(_server.ServerNow, TokenRefreshLeeway))
        {
            await RefreshOrReregisterAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshOrReregisterAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _server.RefreshAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Access token refreshed");
        }
        catch (ServerApiException ex) when (AgentCredentials.IsDefinitiveRejection(ex))
        {
            // Only a rejection for good (expired, reused, revoked) re-registers; a 403, a clock problem or a 5xx is thrown to the
            // reconnect backoff (D-110).
            _logger.LogWarning(ex, "Token refresh rejected ({Reason}); re-registering", ex.Reason ?? ex.Code.ToString());
            await RegisterOnceAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void OnRealtimeConnectivityChanged(object? sender, ConnectivityState state) => SetConnectivity(state);

    private void OnReconnectorStateChanged(object? sender, ConnectionState state)
    {
        // The Reconnector reports backoff/disconnect independently of the socket; treat anything but Connected as offline
        // only when the socket itself is not connected, so a brief handoff does not flap the Shell overlay.
        if (state != ConnectionState.Connected && !_realtime.IsConnected)
        {
            SetConnectivity(ConnectivityState.Offline);
        }
    }

    private void SetConnectivity(ConnectivityState state)
    {
        if (_connectivity == state)
        {
            return;
        }

        _connectivity = state;
        _connectivitySince = _clock.UtcNow;
        _logger.LogInformation("Server connectivity: {State}", state);

        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "StateChanged listener threw");
        }

        var evt = new ConnectivityEvent(state, _connectivitySince, _queueDepth.Count);
        _ = PublishConnectivityAsync(evt);
    }

    private async Task PublishConnectivityAsync(ConnectivityEvent evt)
    {
        try
        {
            await _connectivitySink.PublishAsync(evt, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Publishing connectivity event to the Shell failed");
        }
    }

    private void OnPushReceived(object? sender, WsFrame frame)
    {
        if (!frame.TryGetPushKind(out var kind))
        {
            _logger.LogDebug("Ignoring push with unknown kind {Name}", frame.Name);
            return;
        }

        _ = PublishPushAsync(kind, frame.Payload);
    }

    private async Task PublishPushAsync(WsPushKind kind, System.Text.Json.JsonElement? payload)
    {
        try
        {
            await _pushSink.PublishAsync(kind, payload, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Publishing push {Kind} to the Shell failed", kind);
        }
    }

    private string IdentityPath() => _settings.CurrentValue.ResolvePersistentPath(IdentityFileName);

    private Guid? LoadPersistedPcId()
    {
        var path = IdentityPath();
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var node = JsonNode.Parse(File.ReadAllText(path));
            var value = node?["pcId"]?.GetValue<string>();
            return Guid.TryParse(value, out var pcId) ? pcId : null;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not read the agent identity file at {Path}", path);
            return null;
        }
    }

    private async Task PersistPcIdAsync(Guid pcId, CancellationToken cancellationToken)
    {
        var path = IdentityPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var node = new JsonObject
            {
                ["pcId"] = pcId.ToString("D"),
                ["updatedAt"] = _clock.UtcNow.ToString("O"),
            };
            // Atomic (temp + move, D-110): a crash or power cut mid-write must not leave a torn file that reads as no PC id.
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, node.ToJsonString(), cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not persist the agent identity file at {Path}", path);
        }
    }
}
