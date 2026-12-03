using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Realtime;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// D-121 (incident 2026-11-28): every request of the console wrote its staff token's row, so a dozen parallel requests queued
/// on one row lock and a stalled database held them for the 30 s command timeout. The touch is now throttled and never
/// waits; a lock wait past <c>lock_timeout</c> is <c>503 serverUnavailable</c> and its blocker is logged.
/// </summary>
public sealed class LockStallTests(CatalogServerFixture server) : IClassFixture<CatalogServerFixture>
{
    [Fact]
    public async Task A_staff_token_is_touched_at_most_once_a_minute()
    {
        var token = await LoginAsync(server, OwnerPin);
        var issued = await LastUsedAsync(token);

        server.Clock.Advance(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 3; i++)
        {
            await ExpectAsync(server, 200, HttpMethod.Get, "/me", token);
        }

        Assert.Equal(issued, await LastUsedAsync(token));

        server.Clock.Advance(TimeSpan.FromSeconds(31));
        await ExpectAsync(server, 200, HttpMethod.Get, "/me", token);
        var touched = await LastUsedAsync(token);
        Assert.Equal(server.Clock.GetUtcNow().ToUnixTimeMilliseconds(), touched.ToUnixTimeMilliseconds());

        server.Clock.Advance(TimeSpan.FromSeconds(10));
        await ExpectAsync(server, 200, HttpMethod.Get, "/me", token);
        Assert.Equal(touched, await LastUsedAsync(token));
    }

    [Fact]
    public async Task A_locked_token_row_does_not_hold_up_the_request()
    {
        var token = await LoginAsync(server, OwnerPin);
        server.Clock.Advance(TimeSpan.FromMinutes(2));
        var before = await LastUsedAsync(token);

        // Another transaction holds the token's row, as a parallel request of the same console touching it did.
        await using (var holder = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        await using (var tx = await holder.BeginTransactionAsync())
        {
            await holder.ExecuteAsync("SELECT 1 FROM staff_tokens WHERE token_hash = @hash FOR UPDATE", new { hash = Hash(token) }, tx);
            var watch = Stopwatch.StartNew();
            await ExpectAsync(server, 200, HttpMethod.Get, "/me", token);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"the request waited {watch.Elapsed} for the row");
            await tx.RollbackAsync();
        }

        Assert.Equal(before, await LastUsedAsync(token));

        // Released: the next request touches it.
        await ExpectAsync(server, 200, HttpMethod.Get, "/me", token);
        Assert.True(await LastUsedAsync(token) > before);
    }

    [Fact]
    public async Task A_lock_wait_past_the_timeout_is_503_serverUnavailable_and_its_blocker_is_known()
    {
        var agent = await TestAgent.CreateAsync(server);
        var game = CatalogServerFixture.GameId(5);
        var db = server.Services.GetRequiredService<NpgsqlDataSource>();
        await using var holder = await db.OpenConnectionAsync();
        await using var tx = await holder.BeginTransactionAsync();

        // FOR UPDATE on the PC's row conflicts with the key-share lock the report's foreign key takes.
        await holder.ExecuteAsync("SELECT 1 FROM pcs WHERE id = @PcId FOR UPDATE /* d121-holder */", new { agent.PcId }, tx);
        var watch = Stopwatch.StartNew();
        var report = agent.PostAsync($"/api/v1/games/{game}/launch-report", LaunchReportTests.Report(Guid.NewGuid(), Guid.NewGuid(), server.Clock.GetUtcNow(), ok: true, "launch"));

        // While it waits, the diagnostics see who blocks it.
        IReadOnlyList<string> snapshot = [];
        for (var i = 0; i < 20 && !snapshot.Any(l => l.Contains("d121-holder", StringComparison.Ordinal)); i++)
        {
            await Task.Delay(100);
            snapshot = await server.Services.GetRequiredService<DbDiagnostics>().SnapshotAsync();
        }

        Assert.Contains(snapshot, l => l.Contains("launch_reports", StringComparison.Ordinal) && l.Contains("blocked by pid " + holder.ProcessID, StringComparison.Ordinal)
            && l.Contains("d121-holder", StringComparison.Ordinal));

        using var response = await report;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"answered after {watch.Elapsed}");
        await Contract.ReadErrorAsync(response, 503, "serverUnavailable", "database");
        Assert.True(response.Headers.RetryAfter is not null);
        await tx.RollbackAsync();

        // The agent repeats it once the lock is gone.
        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{game}/launch-report",
            LaunchReportTests.Report(Guid.NewGuid(), Guid.NewGuid(), server.Clock.GetUtcNow(), ok: true, "launch")), 204);
    }

    [Fact]
    public void Lock_and_statement_timeouts_are_stalls()
    {
        Assert.True(DbStall.IsLockTimeout(new PostgresException("lock", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable)));
        Assert.True(DbStall.Is(new InvalidOperationException("wrapped", new PostgresException("timeout", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled))));
        Assert.True(DbStall.IsCommandTimeout(new NpgsqlException("Exception while reading from stream", new TimeoutException("Timeout during reading attempt"))));
        Assert.False(DbStall.Is(new PostgresException("dup", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)));
    }

    [Fact]
    public void Pooled_connections_get_lock_and_statement_timeouts_and_an_instance_name()
    {
        var pooled = new NpgsqlConnectionStringBuilder(Database.WithPoolDefaults("Host=db;Username=u"));
        Assert.Equal("-c lock_timeout=5000 -c statement_timeout=25000 -c idle_in_transaction_session_timeout=60000", pooled.Options);
        Assert.StartsWith("clubshell/", pooled.ApplicationName, StringComparison.Ordinal);

        // What the connection string says wins.
        var given = new NpgsqlConnectionStringBuilder(Database.WithPoolDefaults("Host=db;Options=-c lock_timeout=1000;Application Name=mine"));
        Assert.Equal("-c lock_timeout=1000 -c statement_timeout=25000 -c idle_in_transaction_session_timeout=60000", given.Options);
        Assert.Equal("mine", given.ApplicationName);

        var migrate = new NpgsqlConnectionStringBuilder(Database.ForMigrations("Host=db"));
        Assert.Equal("-c lock_timeout=15000 -c statement_timeout=0", migrate.Options);
    }

    [Fact]
    public async Task The_settings_reach_the_database_session()
    {
        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        Assert.Equal("5s", await c.ExecuteScalarAsync<string>("SHOW lock_timeout"));
        Assert.Equal("25s", await c.ExecuteScalarAsync<string>("SHOW statement_timeout"));
        Assert.Equal("1min", await c.ExecuteScalarAsync<string>("SHOW idle_in_transaction_session_timeout"));
    }

    /// <summary>
    /// Two server instances on one database: only the holder of CSHub runs a worker; when its lock connection is lost and the
    /// other instance takes CSHub, the first stops being the leader and the worker moves over.
    /// </summary>
    [Fact]
    public async Task Only_the_leader_runs_the_workers_and_a_lost_lock_moves_them()
    {
        var db = server.Services.GetRequiredService<NpgsqlDataSource>();
        var logs = server.Services.GetRequiredService<ILoggerFactory>();
        var key = AdvisoryLocks.Key("CSTest") + Random.Shared.Next(1000);
        await using var a = new HubLock(db, logs.CreateLogger<HubLock>());
        await using var b = new HubLock(db, logs.CreateLogger<HubLock>(), TimeSpan.FromSeconds(10));
        await a.AcquireAsync();
        await using var workerA = new WorkerLock(db, a, key, "test worker A", logs.CreateLogger("test"));
        await using var workerB = new WorkerLock(db, b, key, "test worker B", logs.CreateLogger("test"));

        var startB = b.AcquireAsync();
        Assert.True(await workerA.HoldAsync());
        Assert.False(await workerB.HoldAsync()); // b waits for CSHub: not the leader
        Assert.True(b.Enabled && !b.IsHeld);
        Assert.Equal(HubLock.State.Held, await a.CheckAsync());

        // The network drops a's lock connection: the database ends that session and its locks.
        await using (var admin = await db.OpenConnectionAsync())
        {
            await admin.ExecuteAsync("SELECT pg_terminate_backend(@pid)", new { pid = a.BackendPid!.Value });
        }

        await startB;
        Assert.True(b.IsHeld);
        Assert.Equal(HubLock.State.Lost, await a.CheckAsync());
        Assert.False(a.IsHeld);
        Assert.False(await workerA.HoldAsync());
        Assert.True(await workerB.HoldAsync());
    }

    [Fact]
    public async Task A_lost_lock_connection_is_taken_again_when_nobody_else_has_it()
    {
        var db = server.Services.GetRequiredService<NpgsqlDataSource>();
        var logs = server.Services.GetRequiredService<ILoggerFactory>();
        await using var only = new HubLock(db, logs.CreateLogger<HubLock>());

        // Other tests of the class may hold CSHub for a moment.
        await WaitForHubAsync(only);
        var pid = only.BackendPid!.Value;
        await using (var admin = await db.OpenConnectionAsync())
        {
            await admin.ExecuteAsync("SELECT pg_terminate_backend(@pid)", new { pid });
        }

        await Task.Delay(200);
        Assert.Equal(HubLock.State.Held, await only.CheckAsync());
        Assert.True(only.IsHeld);
        Assert.NotEqual(pid, only.BackendPid);
    }

    private static async Task WaitForHubAsync(HubLock hub)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                await hub.AcquireAsync();
                return;
            }
            catch (InvalidOperationException) when (i < 50)
            {
                await Task.Delay(200);
            }
        }
    }

    private Task<DateTimeOffset> LastUsedAsync(string token) =>
        Players.ScalarAsync<DateTimeOffset>(server, "SELECT last_used_at FROM staff_tokens WHERE token_hash = @hash", new { hash = Hash(token) });

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
