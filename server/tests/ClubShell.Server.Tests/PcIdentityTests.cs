using System.Text.Json;
using Dapper;
using FluentMigrator.Runner;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// One PC per machine (D-110): an agent whose HWID drifted, or that was reinstalled, comes back to its own PC by its machine
/// identity — a MAC in common and either a registration signed with that PC's secret or the same Windows MachineGuid — and
/// keeps its seat; a cloned image (same MachineGuid, other MACs) is a PC of its own even with copied credentials; a MAC
/// alone gives a pending duplicate with a free number that the owner merges. No two live PCs share a number or a name,
/// and M0032 cleans up the duplicates registered before.
/// </summary>
public sealed class PcIdentityTests(ServerFixture server, EnforceServerFixture enforce)
    : IClassFixture<ServerFixture>, IClassFixture<EnforceServerFixture>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_drifted_hwid_signed_with_the_pcs_secret_keeps_the_pc_its_seat_and_its_place(bool enforced)
    {
        var fixture = enforced ? enforce : server;
        var mac = TestAgent.RandomMac();
        var guid = Guid.NewGuid().ToString();
        var agent = await RegisterAsync(fixture, TestAgent.RandomHwid(), mac, machineGuid: guid);
        await ExecuteAsync(fixture, "UPDATE pcs SET zone = 'VIP', x = 150, y = 150 WHERE id = @PcId", new { agent.PcId });
        var before = await SeatAsync(fixture, agent.PcId);

        // Agents before 1.0.33 send neither the MachineGuid nor the MAC list: the proof and the primary MAC are enough.
        var drifted = TestAgent.RandomHwid();
        using var response = await TestAgent.RegisterSignedAsync(fixture, TestAgent.RegisterBody(drifted, mac, agent.PcId), agent.Secret);
        var again = new TestAgent(fixture, await Players.ReadAsync(response, 200), drifted);

        Assert.Equal(agent.PcId, again.PcId);
        Assert.Equal(agent.Secret, again.Secret);
        Assert.Equal(before, await SeatAsync(fixture, agent.PcId));
        Assert.Equal(drifted, await ScalarAsync<string>(fixture, "SELECT hwid FROM pcs WHERE id = @PcId", new { agent.PcId }));
        Assert.Equal(1, await LiveWithMacAsync(fixture, mac));
        Assert.Equal(guid, await ScalarAsync<string>(fixture, "SELECT machine_guid FROM pcs WHERE id = @PcId", new { agent.PcId }));

        // The old tokens are gone, the new ones work.
        using (var stale = await agent.RefreshAsync())
        {
            await Contract.ReadErrorAsync(stale, 401, "unauthorized", "revoked");
        }

        using var config = await again.SendAsync(HttpMethod.Get, again.Path("config"));
        Assert.Equal(200, (int)config.StatusCode);
    }

    [Fact]
    public async Task The_same_machine_guid_and_mac_name_the_pc_without_a_proof_as_its_hwid_would()
    {
        // Audit: re-issued as for a known HWID (a warning in the log). Enforce: refused as for a known HWID, nothing written.
        var mac = TestAgent.RandomMac();
        var guid = Guid.NewGuid().ToString();
        var audited = await RegisterAsync(server, TestAgent.RandomHwid(), mac, machineGuid: guid, macAddresses: [mac, TestAgent.RandomMac()]);
        var otherMacOfTheSameMachine = TestAgent.RandomMac();
        await ExecuteAsync(server, "UPDATE pcs SET mac_addresses = mac_addresses || @m::text WHERE id = @PcId", new { m = AgentMac(otherMacOfTheSameMachine), audited.PcId });

        // Another adapter is primary now (the MAC component of the HWID changed with it): the MAC list still meets.
        using (var response = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(TestAgent.RandomHwid(), otherMacOfTheSameMachine, machineGuid: guid.ToUpperInvariant())))
        {
            Assert.Equal(audited.PcId, (await Players.ReadAsync(response, 200)).GetProperty("pcId").GetGuid());
        }

        var refused = await RegisterAsync(enforce, TestAgent.RandomHwid(), mac, machineGuid: guid);
        var hwid = refused.Hwid;
        using (var response = await TestAgent.RegisterAsync(enforce, TestAgent.RegisterBody(TestAgent.RandomHwid(), mac, machineGuid: guid)))
        {
            var error = await Contract.ReadErrorAsync(response, 403, "forbidden", "pendingApproval");
            Assert.Equal(refused.PcId, error.GetProperty("error").GetProperty("details").GetProperty("pcId").GetGuid());
        }

        Assert.Equal(hwid, await ScalarAsync<string>(enforce, "SELECT hwid FROM pcs WHERE id = @PcId", new { refused.PcId }));
        Assert.Equal(1, await LiveWithMacAsync(enforce, mac));
    }

    [Fact]
    public async Task A_clone_with_the_machine_guid_and_the_copied_credentials_of_another_pc_is_a_pc_of_its_own()
    {
        // A disk image cloned without sysprep and without prepare-image: same MachineGuid, the reference PC's tokens and
        // identity file, but its own network card. It must not take the reference PC's record (they would fight over it).
        var guid = Guid.NewGuid().ToString();
        var reference = await RegisterAsync(server, TestAgent.RandomHwid(), TestAgent.RandomMac(), machineGuid: guid);
        var cloneMac = TestAgent.RandomMac();
        using var response = await TestAgent.RegisterSignedAsync(
            server, TestAgent.RegisterBody(TestAgent.RandomHwid(), cloneMac, reference.PcId, machineGuid: guid, macAddresses: [cloneMac]), reference.Secret);
        var clone = (await Players.ReadAsync(response, 200)).GetProperty("pcId").GetGuid();

        Assert.NotEqual(reference.PcId, clone);
        Assert.Equal(reference.Hwid, await ScalarAsync<string>(server, "SELECT hwid FROM pcs WHERE id = @PcId", new { reference.PcId }));
        Assert.NotEqual(await ScalarAsync<int>(server, "SELECT number FROM pcs WHERE id = @PcId", new { reference.PcId }),
            await ScalarAsync<int>(server, "SELECT number FROM pcs WHERE id = @clone", new { clone }));
        Assert.Null(await ScalarAsync<Guid?>(server, "SELECT duplicate_of FROM pcs WHERE id = @clone", new { clone }));

        using var config = await reference.SendAsync(HttpMethod.Get, reference.Path("config"));
        Assert.Equal(200, (int)config.StatusCode);
    }

    [Fact]
    public async Task Flapping_hwids_of_one_machine_never_add_a_pc()
    {
        // The field bug: a HWID that changes from boot to boot made a new PC each time («два ПК с номером 17»).
        var mac = TestAgent.RandomMac();
        var agent = await RegisterAsync(server, TestAgent.RandomHwid(), mac);
        string[] hwids = [TestAgent.RandomHwid(), agent.Hwid, TestAgent.RandomHwid(), agent.Hwid];
        foreach (var hwid in hwids)
        {
            using var response = await TestAgent.RegisterSignedAsync(server, TestAgent.RegisterBody(hwid, mac, agent.PcId), agent.Secret);
            Assert.Equal(agent.PcId, (await Players.ReadAsync(response, 200)).GetProperty("pcId").GetGuid());
            server.Clock.Advance(TimeSpan.FromSeconds(1)); // a new signature each time, as the agent's backoff makes
        }

        Assert.Equal(1, await LiveWithMacAsync(server, mac));
    }

    [Fact]
    public async Task A_mac_alone_gives_a_pending_duplicate_with_a_free_number_that_the_owner_merges()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var mac = TestAgent.RandomMac();
        var kept = await RegisterAsync(server, TestAgent.RandomHwid(), mac, machineGuid: Guid.NewGuid().ToString());
        var seat = await SeatAsync(server, kept.PcId);

        // Windows reinstalled (a new MachineGuid) and the HWID changed too, no credentials left: only the MAC is in common.
        var hwid = TestAgent.RandomHwid();
        var guid = Guid.NewGuid().ToString();
        Guid duplicate;
        using (var response = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(hwid, mac, machineGuid: guid)))
        {
            var error = await Contract.ReadErrorAsync(response, 403, "forbidden", "pendingApproval");
            duplicate = error.GetProperty("error").GetProperty("details").GetProperty("pcId").GetGuid();
        }

        Assert.NotEqual(kept.PcId, duplicate);
        var hall = (await ExpectAsync(server, 200, HttpMethod.Get, "/pcs", owner)).GetProperty("items").EnumerateArray().ToList();
        var row = hall.Single(p => p.GetProperty("id").GetGuid() == duplicate);
        Assert.Equal(kept.PcId, row.GetProperty("duplicateOf").GetGuid());
        Assert.False(row.GetProperty("approved").GetBoolean());
        Assert.NotEqual(seat.Number, row.GetProperty("number").GetInt32());
        Assert.Single(hall, p => p.GetProperty("number").GetInt32() == seat.Number);

        // Number and name stay unique among live PCs, the pending one included: no 409 is declared there, so 400 taken.
        foreach (var (change, field) in new (object, string)[] { (new { number = row.GetProperty("number").GetInt32() }, "number"), (new { name = row.GetProperty("name").GetString()!.ToLowerInvariant() }, "name") })
        {
            var taken = await ExpectAsync(server, 400, HttpMethod.Patch, $"/pcs/{kept.PcId}", owner, change);
            Assert.Equal((field, "taken"), (taken.GetProperty("error").GetProperty("details").GetProperty("field").GetString(), taken.GetProperty("error").GetProperty("details").GetProperty("reason").GetString()));
        }

        await RawExpectAsync(server, 400, HttpMethod.Post, $"/pcs/{duplicate}/merge", owner, new { intoPcId = duplicate });
        await RawExpectAsync(server, 400, HttpMethod.Post, $"/pcs/{duplicate}/merge", owner, new { });
        await RawExpectAsync(server, 404, HttpMethod.Post, $"/pcs/{duplicate}/merge", owner, new { intoPcId = Guid.NewGuid() });
        var merged = await RawExpectAsync(server, 200, HttpMethod.Post, $"/pcs/{duplicate}/merge", owner, new { intoPcId = kept.PcId });
        Assert.Equal((kept.PcId, seat.Number), (merged.GetProperty("pc").GetProperty("id").GetGuid(), merged.GetProperty("pc").GetProperty("number").GetInt32()));
        Assert.Equal(1, await ScalarAsync<int>(server, "SELECT count(*)::int FROM audit_entries WHERE action = 'pcMerge' AND pc_id = @PcId", new { kept.PcId }));

        // The agent, still asking with its backoff, gets the kept PC's credentials: its seat, zone and place unchanged.
        using (var response = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(hwid, mac, machineGuid: guid)))
        {
            Assert.Equal(kept.PcId, (await Players.ReadAsync(response, 200)).GetProperty("pcId").GetGuid());
        }

        Assert.Equal(seat, await SeatAsync(server, kept.PcId));
        Assert.Equal(1, await LiveWithMacAsync(server, mac));
        using (var stale = await kept.RefreshAsync())
        {
            await Contract.ReadErrorAsync(stale, 401, "unauthorized", "revoked");
        }
    }

    [Fact]
    public async Task A_new_pc_takes_a_free_number_whose_generated_name_is_free_too()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var top = await ScalarAsync<int>(server, "SELECT max(number) FROM pcs WHERE deleted_at IS NULL");

        // The owner named a seat like the next generated name: the new PC skips that number.
        var renamed = await RegisterAsync(server, TestAgent.RandomHwid(), TestAgent.RandomMac());
        await ExpectAsync(server, 200, HttpMethod.Patch, $"/pcs/{renamed.PcId}", owner, new { name = ClubShell.Server.Agents.PcRepository.GeneratedName(top + 2) });
        var next = await RegisterAsync(server, TestAgent.RandomHwid(), TestAgent.RandomMac());
        Assert.Equal(top + 3, await ScalarAsync<int>(server, "SELECT number FROM pcs WHERE id = @PcId", new { next.PcId }));
    }

    private static async Task<TestAgent> RegisterAsync(
        ServerFixture fixture, string hwid, string mac, Guid? previousPcId = null, string? machineGuid = null, string[]? macAddresses = null)
    {
        using var response = await TestAgent.RegisterAsync(fixture, TestAgent.RegisterBody(hwid, mac, previousPcId, machineGuid: machineGuid, macAddresses: macAddresses));
        return new TestAgent(fixture, await Players.ReadAsync(response, 200), hwid);
    }

    private static string AgentMac(string mac) => ClubShell.Server.Agents.AgentEndpoints.NormalizeMac(mac);

    private static Task<int> LiveWithMacAsync(ServerFixture fixture, string mac) =>
        ScalarAsync<int>(fixture, "SELECT count(*)::int FROM pcs WHERE mac_address = @mac AND deleted_at IS NULL", new { mac = AgentMac(mac) });

    private static async Task<(int Number, string Name, string Zone, int X, int Y)> SeatAsync(ServerFixture fixture, Guid pcId)
    {
        await using var c = await fixture.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        return await c.QuerySingleAsync<(int, string, string, int, int)>("SELECT number, name, zone, x, y FROM pcs WHERE id = @pcId", new { pcId });
    }

    private static Task<T> ScalarAsync<T>(ServerFixture fixture, string sql, object? args = null) => Players.ScalarAsync<T>(fixture, sql, args);

    private static async Task ExecuteAsync(ServerFixture fixture, string sql, object args)
    {
        await using var c = await fixture.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await c.ExecuteAsync(sql, args);
    }
}

/// <summary>
/// M0032 (D-110) on the duplicates registered before it: per club and number the approved PC stays; a pending copy with its
/// MAC and no history is retired, any other renumbered and marked <c>duplicate_of</c>; equal names get «#number»; the
/// sessions of every PC stay where they were.
/// </summary>
public sealed class PcDedupeMigrationTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task M0032_retires_or_renumbers_the_duplicates_and_keeps_their_history()
    {
        using var scope = server.Services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        var club = await c.QuerySingleAsync<Guid>("SELECT id FROM clubs ORDER BY created_at LIMIT 1");
        var user = await c.QuerySingleAsync<Guid>("SELECT id FROM users ORDER BY created_at LIMIT 1");
        var tariff = await c.QuerySingleAsync<Guid>("SELECT id FROM tariffs WHERE club_id = @club LIMIT 1", new { club });
        runner.MigrateDown(2026112801);

        Guid kept = Guid.NewGuid(), copy = Guid.NewGuid(), foreign = Guid.NewGuid(), used = Guid.NewGuid(), twin = Guid.NewGuid();
        await c.ExecuteAsync(
            """
            INSERT INTO pcs (id, club_id, number, name, hwid, mac_address, approved, maintenance, last_heartbeat_at, created_at) VALUES
              (@kept,    @club, 817, 'PC-817', 'h-kept',    'aa:00:00:00:08:17', true,  false, now(), now() - interval '9 days'),
              (@copy,    @club, 817, 'PC-817', 'h-copy',    'aa:00:00:00:08:17', false, true,  NULL,  now() - interval '2 days'),
              (@foreign, @club, 817, 'PC-817', 'h-foreign', 'bb:00:00:00:08:17', false, true,  NULL,  now() - interval '1 day'),
              (@used,    @club, 817, 'PC-817', 'h-used',    'aa:00:00:00:08:17', false, true,  NULL,  now()),
              (@twin,    @club, 818, 'pc-817', 'h-twin',    'cc:00:00:00:08:18', true,  false, NULL,  now());
            """,
            new { kept, copy, foreign, used, twin, club });
        var session = Guid.NewGuid();
        await c.ExecuteAsync(
            """
            INSERT INTO sessions (id, club_id, pc_id, user_id, tariff_id, state, is_prepaid, origin, started_at, ended_at, end_reason,
                                  last_transition_at, price_per_hour_snapshot, day_pct, discount_pct, created_at, updated_at)
            VALUES (@session, @club, @used, @user, @tariff, 'ended', true, 'cashier', now() - interval '3 hours', now() - interval '2 hours', 'user',
                    now() - interval '2 hours', 10000, 100, 0, now() - interval '3 hours', now() - interval '2 hours')
            """,
            new { session, club, user, used, tariff });

        runner.MigrateUp();

        var rows = (await c.QueryAsync<(Guid Id, int Number, string Name, bool Deleted, Guid? DuplicateOf)>(
            "SELECT id, number, name, deleted_at IS NOT NULL, duplicate_of FROM pcs WHERE id = ANY(@ids)",
            new { ids = new[] { kept, copy, foreign, used, twin } })).ToDictionary(r => r.Id);
        Assert.Equal((817, "PC-817", false, (Guid?)null), (rows[kept].Number, rows[kept].Name, rows[kept].Deleted, rows[kept].DuplicateOf));
        Assert.Equal((true, (Guid?)kept), (rows[copy].Deleted, rows[copy].DuplicateOf));
        foreach (var id in new[] { foreign, used })
        {
            Assert.False(rows[id].Deleted);
            Assert.Equal(kept, rows[id].DuplicateOf);
            Assert.True(rows[id].Number > 818);
            Assert.Equal(ClubShell.Server.Agents.PcRepository.GeneratedName(rows[id].Number), rows[id].Name);
        }

        Assert.NotEqual(rows[foreign].Number, rows[used].Number);
        Assert.Equal("pc-817 #818", rows[twin].Name);
        Assert.Equal(used, await c.QuerySingleAsync<Guid>("SELECT pc_id FROM sessions WHERE id = @session", new { session }));
        Assert.Equal<string[]>(["aa:00:00:00:08:17"], await c.QuerySingleAsync<string[]>("SELECT mac_addresses FROM pcs WHERE id = @kept", new { kept }));

        // From now on the database itself refuses a second live PC with that number or name.
        var dup = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(
            "INSERT INTO pcs (id, club_id, number, name) VALUES (gen_random_uuid(), @club, 817, 'Another')", new { club }));
        Assert.Equal("pcs_number", dup.ConstraintName);
        dup = await Assert.ThrowsAsync<PostgresException>(() => c.ExecuteAsync(
            "INSERT INTO pcs (id, club_id, number, name) VALUES (gen_random_uuid(), @club, 899, 'PC-817')", new { club }));
        Assert.Equal("pcs_name", dup.ConstraintName);
    }
}
