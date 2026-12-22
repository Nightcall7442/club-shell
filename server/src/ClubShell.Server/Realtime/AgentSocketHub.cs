using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Serialization;
using ClubShell.Server.Agents;
using ClubShell.Server.Auth;
using ClubShell.Server.Infrastructure;
using Npgsql;

namespace ClubShell.Server.Realtime;

/// <summary><c>Realtime:*</c> (DESIGN §2.5).</summary>
public sealed class RealtimeOptions
{
    public int PingSec { get; set; } = 20;

    /// <summary>
    /// D-118: 20 s (was 10). Any frame from the agent counts as its answer too: a pong queued behind a large frame on a
    /// slow club uplink is no dead connection.
    /// </summary>
    public int PongTimeoutSec { get; set; } = 20;

    /// <summary>D-140: one frame has this long to leave the server; an agent that stopped reading is dropped, not waited for.</summary>
    public int SendTimeoutSec { get; set; } = 30;

    public int MaxFrameBytes { get; set; } = WsFrame.MaxFrameBytes;
}

/// <summary>
/// <c>/ws/agent</c> (DESIGN §6; port of club-server <c>Realtime/AgentSocketHub.cs</c>, AsyncAPI §1–§10). A bad token
/// is refused before the upgrade with HTTP 401 (the agent refreshes); the <c>clubshell.v1</c> subprotocol is required
/// (else close 4426). One connection per PC: a new one replaces the old (close 1000). On connect every pending command
/// is delivered, oldest first. The server pings every <see cref="RealtimeOptions.PingSec"/> and drops a connection
/// whose pong does not come within <see cref="RealtimeOptions.PongTimeoutSec"/>; the token's <c>exp</c>, a revocation
/// or a Bearer/<c>?token=</c> mismatch close it with 4401, a frame over 1 MiB with 1009, server shutdown with 1001.
/// Agent events are stored, acks go to <see cref="CommandRepository"/>, unknown frame types are ignored. Single instance
/// (D-20): the registry lives in memory, commands in the database, so a restart loses nothing.
/// </summary>
public sealed class AgentSocketHub(
    TokenService tokens,
    PcRepository pcs,
    CommandRepository commands,
    RealtimeOptions options,
    TimeProvider clock,
    IHostApplicationLifetime host,
    ILogger<AgentSocketHub> logger)
{
    public const WebSocketCloseStatus Unauthorized = (WebSocketCloseStatus)4401;
    public const WebSocketCloseStatus SubprotocolRequired = (WebSocketCloseStatus)4426;

    /// <summary>N1: a command the live socket carried within this window is not counted in <c>pendingCommands</c>.</summary>
    private static readonly TimeSpan LiveDeliveryWindow = TimeSpan.FromMinutes(5);

    /// <summary>D-118: handshake header with the agent's account of how its previous link ended (<c>RealtimeClient.LinkReport</c>).</summary>
    public const string LinkReportHeader = "X-ClubShell-Link";

    /// <summary>
    /// Close descriptions of an agent that replaces its socket at once (a fresh token, a reconnect it was asked for, a server
    /// it gave up on): it is not stopping, so no goodbye is recorded (SHELL_CHANGES 44).
    /// </summary>
    private static readonly string[] ReconnectDescriptions = ["refresh", "reconnect", "receiveTimeout"];

    /// <summary>The agent's own close descriptions that are planned (a stop, a reboot, a socket replaced for a fresh token).</summary>
    private static readonly string[] PlannedAgentCloses = ["closing", "reboot", "shutdown", "refresh", "reconnect"];

    private readonly ConcurrentDictionary<Guid, Connection> _connections = new();

    public bool IsConnected(Guid pcId) => _connections.ContainsKey(pcId);

    /// <summary>Commands delivered over the PC's current socket within the last 5 min (heartbeat rule N1, §6.4).</summary>
    public IReadOnlyCollection<Guid> LiveDelivered(Guid pcId)
    {
        if (!_connections.TryGetValue(pcId, out var connection))
        {
            return [];
        }

        var since = clock.GetUtcNow() - LiveDeliveryWindow;
        return connection.Delivered.Where(d => d.Value > since).Select(d => d.Key).ToList();
    }

    /// <summary>
    /// Sends a queued command if the PC is connected; a failure loses nothing, the command stays queued. A connection
    /// still delivering its backlog is waited for: a live command must not overtake older pending ones (§6.2, oldest
    /// first; the agent honours <c>supersedes</c> only for a command it already has).
    /// </summary>
    public async Task<bool> TrySendCommandAsync(Guid pcId, ServerCommandEnvelope command)
    {
        if (!_connections.TryGetValue(pcId, out var connection))
        {
            return false;
        }

        try
        {
            await connection.Ready.Task.WaitAsync(connection.Lifetime.Token);
            // Queued between this socket's registration and its backlog read: the backlog carried it already, and a
            // second frame would run it twice on the PC (a reboot, a message).
            if (!connection.Delivered.ContainsKey(command.Id))
            {
                await DeliverAsync(connection, [command], connection.Lifetime.Token);
            }

            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// A push frame (<c>WsPushFrame</c>, DESIGN §6.5) to the PC if it is connected: at most once, never queued — the agent
    /// reconciles over REST (<c>GET /sessions/current</c>, <c>GET /wallet/…/balance</c>) and the tick resyncs sessions.
    /// </summary>
    public async Task<bool> TryPushAsync(Guid pcId, WsPushKind kind, JsonElement payload)
    {
        if (!_connections.TryGetValue(pcId, out var connection))
        {
            return false;
        }

        try
        {
            await connection.Ready.Task.WaitAsync(connection.Lifetime.Token);
            await connection.SendAsync(new WsFrame(WsFrameType.Push, Guid.NewGuid(), clock.GetUtcNow(), kind.ToWireName(), payload), connection.Lifetime.Token);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Credentials revoked (<c>cv</c> bumped, PC deleted): the socket closes with 4401 at once (§6.7).</summary>
    public Task RevokeAsync(Guid pcId) =>
        _connections.TryGetValue(pcId, out var connection) ? connection.CloseAsync(Unauthorized, "credentials revoked", "revoked") : Task.CompletedTask;

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            throw ApiException.Validation("upgrade", "required", "WebSocket upgrade required");
        }

        var header = AgentAuthMiddleware.BearerToken(context);
        var query = context.Request.Query["token"].ToString();
        var agent = await AgentAuthMiddleware.AuthenticateTokenAsync(header ?? query, tokens, pcs);

        if (!context.WebSockets.WebSocketRequestedProtocols.Contains(WsFrame.Subprotocol))
        {
            using var rejected = await context.WebSockets.AcceptWebSocketAsync();
            await CloseQuietlyAsync(rejected, SubprotocolRequired, "subprotocol clubshell.v1 required");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            SubProtocol = WsFrame.Subprotocol,
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        });

        if (header is not null && query.Length > 0 && query != header)
        {
            await CloseQuietlyAsync(socket, Unauthorized, "Authorization and ?token= differ");
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var connection = new Connection(socket, lifetime, clock.GetUtcNow(), TimeSpan.FromSeconds(options.SendTimeoutSec));
        Connection? previous = null;
        _connections.AddOrUpdate(agent.Pc.Id, connection, (_, old) =>
        {
            previous = old;
            return connection;
        });
        if (previous is not null)
        {
            await previous.CloseAsync(WebSocketCloseStatus.NormalClosure, "replaced by a new connection", "replaced");
        }

        logger.LogInformation("Agent {PcId} connected over WebSocket", agent.Pc.Id);
        await NoteLinkReportAsync(agent, context.Request.Headers[LinkReportHeader].ToString());
        using var stopping = host.ApplicationStopping.Register(() => _ = connection.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "server stopping", "serverStopping"));
        Task[] background = [];
        try
        {
            // A revocation committed between the token check above and the registration found no socket to close
            // (RevokeAsync runs after the commit): cv is read again now that RevokeAsync would see this one (§6.7).
            if (await pcs.FindAsync(agent.Pc.Id) is not { DeletedAt: null } pc || pc.CredentialsVersion != agent.Principal.CredentialsVersion)
            {
                await connection.CloseAsync(Unauthorized, "credentials revoked", "revoked");
            }
            else
            {
                // Registered before the backlog is read, so no command falls in between; live sends wait for Ready and
                // skip what the backlog already carried.
                await DeliverAsync(connection, await commands.PendingAsync(agent.Pc.Id), lifetime.Token);
                connection.Ready.TrySetResult();

                // Back after a stop it announced: its next offline is judged on its own (SHELL_CHANGES 44).
                await pcs.SetGoodbyeAsync(agent.Pc.Id, null);

                // Keepalive and expiry only send our close frame; the receive loop reads the peer's answer and ends
                // the connection (CloseAsync drops it after a grace period when the peer stays silent). Acks and events
                // are stored by their own loop (D-118), so a slow database never holds up the pongs behind them.
                background = [KeepAliveLoopAsync(connection, lifetime.Token), ExpiryAsync(agent, connection, lifetime.Token), StoreLoopAsync(agent, connection)];
            }

            await Swallow(ReceiveLoopAsync(agent, connection, lifetime.Token));
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // The peer vanished during redelivery; the commands stay queued.
        }
        catch (NpgsqlException ex)
        {
            // Past the upgrade the error middleware cannot answer; the agent reconnects and gets the backlog again.
            logger.LogWarning(ex, "Database error on the socket of {PcId}", agent.Pc.Id);
        }
        finally
        {
            connection.Work.Writer.TryComplete();
            await lifetime.CancelAsync();
            await Task.WhenAll(background.Select(Swallow));
            _connections.TryRemove(new KeyValuePair<Guid, Connection>(agent.Pc.Id, connection));
            await NoteDropAsync(agent, connection);
        }
    }

    /// <summary>
    /// D-118: every connection that ends is logged with who ended it, why, its close status and how long it was up; one that
    /// ended unplanned — not a server restart, not an agent that stopped, rebooted or replaced its socket for a fresh token
    /// — is also kept as <c>telemetry_events kind=linkDrop</c>, which «Состояние ПК» counts per PC over 24 h.
    /// </summary>
    private async Task NoteDropAsync(AgentContext agent, Connection connection)
    {
        var now = clock.GetUtcNow();
        var up = now - connection.ConnectedAt;
        var socket = connection.Socket;
        string by;
        string reason;
        bool planned;
        if (connection.CloseReason is { } ours)
        {
            by = "server";
            reason = ours;
            planned = ours is "serverStopping" or "revoked" or "subprotocol";
        }
        else if (connection.AgentClose is { } theirs)
        {
            by = "agent";
            reason = theirs.Length == 0 ? "closing" : theirs;
            planned = PlannedAgentCloses.Contains(reason, StringComparer.Ordinal);
        }
        else
        {
            by = "network";
            reason = "connectionLost";
            planned = false;
        }

        var status = socket.CloseStatus is { } s ? (int?)s : null;
        if (planned)
        {
            logger.LogInformation("Agent {PcId} disconnected after {Up}: {By} {Reason} ({Status})", agent.Pc.Id, up, by, reason, status);
            return;
        }

        logger.LogWarning("Agent {PcId} disconnected after {Up}: {By} {Reason} ({Status})", agent.Pc.Id, up, by, reason, status);
        try
        {
            await pcs.RecordLinkDropAsync(agent.Pc.ClubId, agent.Pc.Id, now, new { by, reason, status, upSec = (long)up.TotalSeconds });
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or ObjectDisposedException)
        {
            // A diagnostic only; the server may be shutting down.
            logger.LogDebug(ex, "linkDrop of {PcId} not stored", agent.Pc.Id);
        }
    }

    /// <summary>
    /// D-118: the agent's account of its previous link (<see cref="LinkReportHeader"/>: <c>down=ms;attempts=n;reason=…</c>)
    /// is logged and kept with the drop the server saw last (within the hour), so the console shows both sides.
    /// </summary>
    private async Task NoteLinkReportAsync(AgentContext agent, string header)
    {
        if (header.Length == 0)
        {
            return;
        }

        var report = header.Length > 200 ? header[..200] : header;
        logger.LogInformation("Agent {PcId} reconnected; its link report: {Report}", agent.Pc.Id, report);
        try
        {
            await pcs.AttachLinkReportAsync(agent.Pc.Id, clock.GetUtcNow(), report);
        }
        catch (NpgsqlException ex)
        {
            logger.LogDebug(ex, "Link report of {PcId} not stored", agent.Pc.Id);
        }
    }

    /// <summary>Stores the acks and events the receive loop queued, in order, off the receive loop (D-118).</summary>
    /// <remarks>
    /// It drains what was queued once the connection ends (the queue is completed then), so an ack that came in just before
    /// a drop is still stored. A frame that fails is logged and skipped: a dead store loop would fill the queue and stall
    /// the reads of a socket that looks alive.
    /// </remarks>
    private async Task StoreLoopAsync(AgentContext agent, Connection connection)
    {
        await foreach (var frame in connection.Work.Reader.ReadAllAsync(CancellationToken.None))
        {
            try
            {
                await HandleFrameAsync(agent, connection, frame, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
            {
                // A pong for a socket that is gone.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Frame {Type} {Name} of {PcId} not stored", frame.Type, frame.Name, agent.Pc.Id);
            }
        }
    }

    /// <summary>A command frame (<c>WsCommandFrame</c>): the envelope without <c>issuedBy</c>, <c>payload</c> always present.</summary>
    public static WsFrame CommandFrame(ServerCommandEnvelope command) =>
        new(WsFrameType.Command, command.Id, command.Ts, command.Name, command.Payload, null, command.Supersedes, command.ExpiresAt);

    private async Task DeliverAsync(Connection connection, IReadOnlyList<ServerCommandEnvelope> batch, CancellationToken cancellationToken)
    {
        foreach (var command in batch)
        {
            await connection.SendAsync(CommandFrame(command), cancellationToken);
            connection.Delivered[command.Id] = clock.GetUtcNow();
        }

        if (batch.Count > 0)
        {
            try
            {
                await commands.MarkDeliveredAsync(batch.Select(c => c.Id).ToList());
            }
            catch (NpgsqlException ex)
            {
                // The frames went out: a missing delivered_at only lets a later supersedes miss them, nothing is lost.
                // Throwing would fail EnqueueAsync for a command that is queued and delivered, and a retry duplicates it.
                logger.LogWarning(ex, "delivered_at not stored for {Count} command(s)", batch.Count);
            }
        }
    }

    private async Task ReceiveLoopAsync(AgentContext agent, Connection connection, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        while (!cancellationToken.IsCancellationRequested)
        {
            buffer.Clear();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await connection.Socket.ReceiveAsync(buffer.GetMemory(16 * 1024), cancellationToken);
                buffer.Advance(result.Count);
                if (buffer.WrittenCount > options.MaxFrameBytes)
                {
                    await connection.CloseAsync(WebSocketCloseStatus.MessageTooBig, "frame larger than 1 MiB", "tooBig");
                    return;
                }
            }
            while (!result.EndOfMessage);

            connection.MarkReceived(clock.GetUtcNow());
            if (result.MessageType == WebSocketMessageType.Close)
            {
                // The agent closed first (our close frame not sent: CloseReceived, not Closed): it is stopping, which a
                // PC that then goes offline is not an incident for (SHELL_CHANGES 44). Its answer to our close is not.
                // Nor is a socket it replaces at once (D-118: a fresh token, a server it gave up on).
                if (connection.Socket.State == WebSocketState.CloseReceived)
                {
                    var description = connection.Socket.CloseStatusDescription ?? "";
                    connection.AgentClose ??= description;
                    if (!ReconnectDescriptions.Contains(description, StringComparer.Ordinal))
                    {
                        await RecordGoodbyeAsync(agent.Pc.Id, description);
                    }
                }

                await connection.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye");
                return;
            }

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            WsFrame? frame;
            try
            {
                frame = JsonDefaults.Deserialize<WsFrame>(buffer.WrittenSpan);
            }
            catch (JsonException ex)
            {
                logger.LogWarning("Malformed WS frame from {PcId}: {Error}", agent.Pc.Id, ex.Message);
                continue;
            }

            // After a 4401 the token no longer speaks for the PC: frames arriving within the close grace are dropped.
            if (frame is null || connection.Revoked)
            {
                continue;
            }

            if (frame.Type is WsFrameType.Ack or WsFrameType.Event or WsFrameType.Ping)
            {
                // Stored by StoreLoopAsync, in order; a full queue (the database stalled) holds the reads, as before. The
                // agent's own ping goes the same way: its pong still means every frame before it was handled.
                await connection.Work.Writer.WriteAsync(frame, cancellationToken);
            }
            else
            {
                await HandleFrameAsync(agent, connection, frame, cancellationToken);
            }
        }
    }

    private async Task HandleFrameAsync(AgentContext agent, Connection connection, WsFrame frame, CancellationToken cancellationToken)
    {
        switch (frame.Type)
        {
            case WsFrameType.Pong:
                connection.OnPong(frame.Id);
                break;
            case WsFrameType.Ping:
                await connection.SendAsync(WsFrame.PongFor(frame, clock.GetUtcNow()), cancellationToken);
                break;
            case WsFrameType.Ack when frame.Ack is { } ack:
                try
                {
                    if (!await commands.AckAsync(agent.Pc.Id, ack.Id, new CommandAck(ack.Ok, ack.Error, ack.Result)))
                    {
                        logger.LogWarning("Agent {PcId} acked unknown command {CommandId}", agent.Pc.Id, ack.Id);
                    }
                }
                catch (NpgsqlException ex)
                {
                    // As for events below: the socket stays, the command stays pending and its redelivery is re-acked.
                    logger.LogWarning(ex, "Ack of {CommandId} from {PcId} not stored", ack.Id, agent.Pc.Id);
                }

                break;
            case WsFrameType.Event when frame.Name is { Length: > 0 } name && char.IsAsciiLetter(name[0])
                && Enum.TryParse<AgentEventType>(name, ignoreCase: true, out var type) && Enum.IsDefined(type):
                try
                {
                    await pcs.WriteAgentEventAsync(agent.Pc, type, name, frame.Ts, frame.Payload ?? JsonElement.Parse("null"), clock.GetUtcNow());
                }
                catch (NpgsqlException ex)
                {
                    // An event that cannot be stored must not cost the command channel; there is no ack for events.
                    logger.LogWarning(ex, "Event {Name} of {PcId} not stored", name, agent.Pc.Id);
                }

                break;
            default:
                // Unknown types, unknown events and server-side frames (command, push) from the agent are ignored.
                logger.LogDebug("Ignoring WS frame {Type} {Name} from {PcId}", frame.Type, frame.Name, agent.Pc.Id);
                break;
        }
    }

    /// <summary>Ping every <c>PingSec</c>; the next ping waits for the previous pong, a missing pong drops the connection.</summary>
    private async Task KeepAliveLoopAsync(Connection connection, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(options.PingSec), clock, cancellationToken);
            var ping = WsFrame.Ping(clock.GetUtcNow());
            var pong = connection.ExpectPong(ping.Id);
            await connection.SendAsync(ping, cancellationToken);
            var sentAt = clock.GetUtcNow();
            try
            {
                await pong.WaitAsync(TimeSpan.FromSeconds(options.PongTimeoutSec), clock, cancellationToken);
            }
            catch (TimeoutException) when (connection.LastReceivedAt > sentAt)
            {
                // D-118: no pong, but the agent is talking: its pong is behind other frames, the connection is alive.
            }
            catch (TimeoutException)
            {
                await connection.CloseAsync(WebSocketCloseStatus.PolicyViolation, "pong timeout", "pongTimeout");
                return;
            }
        }
    }

    /// <summary>4401 when the access token expires (§6.7): the agent refreshes 2 min before <c>exp</c> and reconnects.</summary>
    private async Task ExpiryAsync(AgentContext agent, Connection connection, CancellationToken cancellationToken)
    {
        var left = agent.Principal.ExpiresAt - clock.GetUtcNow();
        if (left > TimeSpan.Zero)
        {
            await Task.Delay(left, clock, cancellationToken);
        }

        await connection.CloseAsync(Unauthorized, "token expired", "tokenExpired");
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
        }
    }

    private async Task RecordGoodbyeAsync(Guid pcId, string? reason)
    {
        try
        {
            await pcs.SetGoodbyeAsync(pcId, clock.GetUtcNow(), reason);
        }
        catch (NpgsqlException ex)
        {
            // Only the planned stop is lost: the PC's offline then counts as an incident.
            logger.LogWarning(ex, "Could not record that agent {PcId} closed its socket", pcId);
        }
    }

    private static async Task CloseQuietlyAsync(WebSocket socket, WebSocketCloseStatus status, string description)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.CloseAsync(status, description, timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private sealed class Connection(WebSocket socket, CancellationTokenSource lifetime, DateTimeOffset connectedAt, TimeSpan sendTimeout)
    {
        /// <summary>After our close frame the peer has this long to answer before the connection is dropped.</summary>
        private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly Lock _pongLock = new();
        private (Guid Id, TaskCompletionSource Pong) _ping;
        private long _lastReceivedTicks = connectedAt.UtcTicks;
        private string? _closeReason;

        public WebSocket Socket { get; } = socket;

        public DateTimeOffset ConnectedAt { get; } = connectedAt;

        /// <summary>Acks and events waiting to be stored (D-118), handled by <c>StoreLoopAsync</c> in order.</summary>
        public Channel<WsFrame> Work { get; } = Channel.CreateBounded<WsFrame>(new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true });

        /// <summary>When the last frame (any type) came from the agent.</summary>
        public DateTimeOffset LastReceivedAt => new(Interlocked.Read(ref _lastReceivedTicks), TimeSpan.Zero);

        /// <summary>Why the server closed this connection (the first reason wins); <see langword="null"/> — it did not.</summary>
        public string? CloseReason => Volatile.Read(ref _closeReason);

        /// <summary>The agent's close description when it closed first; <see langword="null"/> — it did not.</summary>
        public string? AgentClose { get; set; }

        public void MarkReceived(DateTimeOffset at) => Interlocked.Exchange(ref _lastReceivedTicks, at.UtcTicks);

        public CancellationTokenSource Lifetime { get; } = lifetime;

        private bool _revoked;

        /// <summary>Command id → when this socket delivered it.</summary>
        public ConcurrentDictionary<Guid, DateTimeOffset> Delivered { get; } = new();

        /// <summary>Set once the backlog of pending commands went out; live sends wait for it.</summary>
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>A 4401 close has started: incoming frames are no longer handled.</summary>
        public bool Revoked => Volatile.Read(ref _revoked);

        public Task ExpectPong(Guid pingId)
        {
            lock (_pongLock)
            {
                _ping = (pingId, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                return _ping.Pong.Task;
            }
        }

        public void OnPong(Guid id)
        {
            lock (_pongLock)
            {
                if (_ping.Id == id)
                {
                    _ping.Pong?.TrySetResult();
                }
            }
        }

        public async Task SendAsync(WsFrame frame, CancellationToken cancellationToken)
        {
            var bytes = JsonDefaults.SerializeToUtf8Bytes(frame);
            await _send.WaitAsync(cancellationToken);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime.Token);
                timeout.CancelAfter(sendTimeout);
                try
                {
                    await Socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, timeout.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !Lifetime.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref _closeReason, "sendTimeout", null);
                    await Lifetime.CancelAsync();
                    throw;
                }
            }
            finally
            {
                _send.Release();
            }
        }

        /// <summary>
        /// Sends our close frame (once the socket still allows it) and drops the connection if the peer stays silent;
        /// <paramref name="reason"/> is what the drop is logged and counted as (D-118).
        /// </summary>
        public async Task CloseAsync(WebSocketCloseStatus status, string description, string? reason = null)
        {
            if (AgentClose is null)
            {
                Interlocked.CompareExchange(ref _closeReason, reason ?? description, null);
            }

            if (status == Unauthorized)
            {
                Volatile.Write(ref _revoked, true);
            }

            try
            {
                // Before the wait for the lock: a frame stuck in front of ours holds it until the lifetime ends (D-140).
                Lifetime.CancelAfter(CloseGrace);
                await _send.WaitAsync(Lifetime.Token);
                try
                {
                    if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        await Socket.CloseOutputAsync(status, description, Lifetime.Token);
                    }
                }
                finally
                {
                    _send.Release();
                }

                Lifetime.CancelAfter(CloseGrace);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }
}
