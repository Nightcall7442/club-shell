using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Http;
using ClubShell.Core.Realtime;
using ClubShell.Server.Realtime;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit.Abstractions;

namespace ClubShell.Server.Tests;

/// <summary>The Kestrel server with a production-like keepalive (ping every 2 s, pong within 5 s) for <see cref="LinkSoakTests"/>.</summary>
public sealed class SoakServerFixture : KestrelServerFixture
{
    public SoakServerFixture()
    {
        Settings["Realtime:PingSec"] = "2";
        Settings["Realtime:PongTimeoutSec"] = "5";
    }
}

/// <summary>
/// D-118 soak: a club of 60 PCs behind one address (a TCP relay in front of the server, as Railway's proxy is) with the
/// real agent client — <see cref="RealtimeClient"/> under a <see cref="Reconnector"/> with the agent's backoff, heartbeats
/// over <see cref="ServerClient"/> with its retry and circuit breaker. The relay drops every connection at once and refuses
/// new ones for 10 s (a redeploy: the old instance gone, the new one not up yet); then every PC must be back on the
/// WebSocket within 20 s, its REST heartbeat must go through at once (the breaker the outage opened is closed on the
/// reconnect), and every PC's drop is recorded once with the agent's own account attached.
/// </summary>
public sealed class LinkSoakTests(SoakServerFixture server, ITestOutputHelper output) : IClassFixture<SoakServerFixture>
{
    private const int Pcs = 60;

    /// <summary>The agent's backoff (<c>ServerConnection.ReconnectOptions</c>).</summary>
    private static ReconnectorOptions AgentBackoff => new() { MinDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(10) };

    [Fact]
    [Trait("Category", "Soak")]
    public async Task Sixty_pcs_behind_one_address_are_all_back_quickly_after_every_connection_dropped()
    {
        await using var relay = new TcpRelay(new IPEndPoint(IPAddress.Loopback, server.BaseAddress.Port));
        var hub = server.Services.GetRequiredService<AgentSocketHub>();
        var agents = await Task.WhenAll(Enumerable.Range(0, Pcs).Select(_ => AgentHarness.CreateAsync(server, relay.Root)));
        var pcIds = await Task.WhenAll(agents.Select(async a => (await a.Client.RegisterAsync(a.RegisterRequest(), CancellationToken.None)).PcId));
        using var stop = new CancellationTokenSource();
        var connectedAt = new ConcurrentDictionary<int, DateTimeOffset>();
        var beatAt = new ConcurrentDictionary<int, DateTimeOffset>();
        var loops = new List<Task>();
        var reconnectors = new List<Reconnector>();
        for (var i = 0; i < Pcs; i++)
        {
            var (agent, pcId, index) = (agents[i], pcIds[i], i);
            var reconnector = new Reconnector(agent.Services.GetRequiredService<IClock>(), null, AgentBackoff);
            reconnectors.Add(reconnector);
            var circuit = agent.Services.GetRequiredService<ServerCircuit>();
            loops.Add(reconnector.RunAsync(
                ct =>
                {
                    if (agent.Realtime.LastDrop is { } drop)
                    {
                        agent.Realtime.LinkReport = "reason=" + drop.Reason;
                    }

                    return agent.Realtime.RunAsync(
                        () =>
                        {
                            reconnector.MarkConnected();
                            agent.Realtime.LinkReport = null;
                            _ = circuit.CloseAsync();
                            connectedAt[index] = DateTimeOffset.UtcNow;
                        },
                        ct);
                },
                stop.Token));
            loops.Add(BeatAsync(agent, pcId, index, beatAt, stop.Token));
        }

        try
        {
            await WaitAsync(() => pcIds.All(hub.IsConnected), TimeSpan.FromSeconds(30), "all PCs connected at the start");

            relay.Down();
            await WaitAsync(() => !pcIds.Any(hub.IsConnected), TimeSpan.FromSeconds(15), "the server saw every connection drop");
            await Task.Delay(TimeSpan.FromSeconds(10));

            var up = DateTimeOffset.UtcNow;
            var watch = Stopwatch.StartNew();
            relay.Up();
            await WaitAsync(() => pcIds.All(hub.IsConnected), TimeSpan.FromSeconds(20), "every PC back on the WebSocket");
            output.WriteLine($"all {Pcs} PCs reconnected {watch.Elapsed.TotalSeconds:F1} s after the relay was back");

            // The breaker the outage opened must not keep the REST calls failing once the socket is back.
            await WaitAsync(() => Enumerable.Range(0, Pcs).All(i => beatAt.TryGetValue(i, out var at) && at > connectedAt[i]), TimeSpan.FromSeconds(10),
                "a heartbeat through after each reconnect");

            await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
            async Task<int> Reported() => await c.QuerySingleAsync<int>(
                "SELECT count(*)::int FROM telemetry_events WHERE kind = 'linkDrop' AND pc_id = ANY(@pcIds) AND data -> 'agent' IS NOT NULL", new { pcIds });
            for (var i = 0; i < 100 && await Reported() < Pcs; i++)
            {
                await Task.Delay(100);
            }

            var drops = (await c.QueryAsync<(Guid PcId, string By, string Reason)>(
                "SELECT pc_id, data ->> 'by', data ->> 'reason' FROM telemetry_events WHERE kind = 'linkDrop' AND pc_id = ANY(@pcIds)", new { pcIds })).ToList();
            Assert.Equal(Pcs, drops.Count);
            Assert.Equal(Pcs, drops.Select(d => d.PcId).Distinct().Count());
            Assert.All(drops, d => Assert.Equal(("network", "connectionLost"), (d.By, d.Reason)));
            Assert.Equal(Pcs, await Reported());
            Assert.True(connectedAt.Values.All(at => at >= up));
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(loops.Select(async t =>
            {
                try
                {
                    await t;
                }
                catch (OperationCanceledException)
                {
                }
            }));
            foreach (var reconnector in reconnectors)
            {
                reconnector.Dispose();
            }

            foreach (var agent in agents)
            {
                await agent.DisposeAsync();
            }
        }
    }

    /// <summary>A heartbeat every 2–3 s, like the agent's (30 s) but faster; failures are expected while the relay is down.</summary>
    private static async Task BeatAsync(AgentHarness agent, Guid pcId, int index, ConcurrentDictionary<int, DateTimeOffset> beatAt, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(2000 + Random.Shared.Next(1000)), cancellationToken);
                await agent.Client.HeartbeatAsync(pcId, AgentHarness.Heartbeat(), cancellationToken);
                beatAt[index] = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // The relay is down; the next beat tries again.
            }
        }
    }

    private static async Task WaitAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < timeout, $"not within {timeout}: {what}");
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// A plain TCP relay on 127.0.0.1 in front of the server. <see cref="Down"/> resets every relayed connection and every
    /// new one until <see cref="Up"/>: from the agents' side the server went away and refuses them, as a proxy does while
    /// the service behind it restarts.
    /// </summary>
    private sealed class TcpRelay : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly IPEndPoint _target;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<Guid, (TcpClient Client, TcpClient Server)> _pairs = new();
        private readonly Task _accept;
        private volatile bool _down;

        public TcpRelay(IPEndPoint target)
        {
            _target = target;
            _listener.Start(512);
            _accept = AcceptAsync();
        }

        public Uri Root => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

        public void Down()
        {
            _down = true;
            foreach (var (id, pair) in _pairs)
            {
                if (_pairs.TryRemove(id, out _))
                {
                    Reset(pair.Client);
                    Reset(pair.Server);
                }
            }
        }

        public void Up() => _down = false;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            Down();
            try
            {
                await _accept;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }

            _stop.Dispose();
        }

        private static void Reset(TcpClient client)
        {
            try
            {
                if (client.Client is { } socket)
                {
                    socket.LingerState = new LingerOption(true, 0);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }

            client.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                if (_down)
                {
                    Reset(client);
                    continue;
                }

                _ = RelayAsync(client);
            }
        }

        private async Task RelayAsync(TcpClient client)
        {
            var server = new TcpClient();
            var id = Guid.NewGuid();
            try
            {
                await server.ConnectAsync(_target, _stop.Token);
                _pairs[id] = (client, server);
                await using var a = client.GetStream();
                await using var b = server.GetStream();
                await Task.WhenAny(a.CopyToAsync(b, _stop.Token), b.CopyToAsync(a, _stop.Token));
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // Reset by Down(), or a peer went away.
            }
            finally
            {
                _pairs.TryRemove(id, out _);
                client.Dispose();
                server.Dispose();
            }
        }
    }
}
