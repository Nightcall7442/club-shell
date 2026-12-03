using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ClubShell.Server.Tests;

/// <summary>
/// Registration, refresh, heartbeat and telemetry (DESIGN §3.1–3.2, §11 S1; port of club-server <c>AgentApiTests</c>).
/// Every response passes the contract check of <see cref="ServerFixture.Http"/>.
/// </summary>
public sealed class AgentApiTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Register_issues_credentials_and_the_pc_with_its_hwid()
    {
        var agent = await TestAgent.CreateAsync(server);
        var pc = agent.Registration.GetProperty("pc");
        Assert.Equal(agent.PcId, pc.GetProperty("id").GetGuid());
        Assert.Equal(agent.Hwid, pc.GetProperty("hwid").GetString());
        Assert.Equal(32, agent.Secret.Length);
        Assert.Equal("default", agent.Registration.GetProperty("config").GetProperty("shell").GetProperty("theme").GetString());

        using var heartbeat = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), TestAgent.Heartbeat());
        Assert.Equal(200, (int)heartbeat.StatusCode);
    }

    [Theory]
    [InlineData("PC-917", 917)]
    [InlineData("pc918", 918)]
    [InlineData("ПК-0919", 919)]
    [InlineData(" 920 ", 920)]
    [InlineData("CLUB-PC", null)]
    [InlineData("DESKTOP-4F2K9QX", null)]
    [InlineData("PC-0", null)]
    [InlineData("PC-1000", null)]
    public void A_windows_name_like_a_seat_gives_its_number(string machineName, int? number) =>
        Assert.Equal(number, ClubShell.Server.Agents.PcRepository.SeatNumberOf(machineName));

    [Fact]
    public async Task A_clone_named_after_its_seat_registers_with_that_number_unless_it_is_taken()
    {
        // Clones of one image register in boot order; the Windows name the owner gave each PC keeps its seat.
        var first = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(TestAgent.RandomHwid(), TestAgent.RandomMac(), machineName: "PC-937"));
        var taken = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(TestAgent.RandomHwid(), TestAgent.RandomMac(), machineName: "pc937"));
        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        try
        {
            var a = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pc");
            var b = (await taken.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pc");
            Assert.Equal(("PC-937", 937), (a.GetProperty("name").GetString(), await c.QuerySingleAsync<int>("SELECT number FROM pcs WHERE id = @id", new { id = a.GetProperty("id").GetGuid() })));
            Assert.NotEqual(937, await c.QuerySingleAsync<int>("SELECT number FROM pcs WHERE id = @id", new { id = b.GetProperty("id").GetGuid() }));
        }
        finally
        {
            // Out of the way of the other tests' "next free number".
            await c.ExecuteAsync("UPDATE pcs SET deleted_at = now() WHERE number >= 937 AND deleted_at IS NULL");
            first.Dispose();
            taken.Dispose();
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"features":{"shop":true}}""", true)]
    [InlineData("""{"features":{"gpuPanel":true,"shop":true}}""", true)]
    [InlineData("""{"features":{"gpuPanel":false}}""", false)]
    public void The_graphics_panel_follows_the_owner_and_qr_login_stays_off(string? settings, bool gpuPanel)
    {
        var features = ClubShell.Server.Agents.AgentConfig.FeaturesOf(settings);
        Assert.Equal(gpuPanel, features.GetProperty("gpuPanel").GetBoolean());
        Assert.False(features.GetProperty("qrLogin").GetBoolean());
        Assert.False(features.GetProperty("shop").GetBoolean()); // v1 still serves no shop, whatever the owner chose
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"features":{"callAdmin":false}}""", true)]
    [InlineData("""{"features":{"lockScreenPower":false}}""", false)]
    public void Lock_screen_power_is_on_unless_the_owner_turns_it_off(string? settings, bool power) =>
        Assert.Equal(power, ClubShell.Server.Agents.AgentConfig.FeaturesOf(settings).GetProperty("lockScreenPower").GetBoolean());

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"limits":{"minorAge":18}}""", true)]
    [InlineData("""{"limits":{"browserIncognito":true}}""", true)]
    [InlineData("""{"limits":{"browserIncognito":false}}""", false)]
    public void Browsers_are_private_unless_the_owner_turns_it_off(string? settings, bool incognito)
    {
        // D-112: agent.json → games.browser.incognito, next to the account pool and cloud saves (still off).
        var games = ClubShell.Server.Agents.AgentConfig.GamesOf(settings);
        Assert.Equal(incognito, games.GetProperty("browser").GetProperty("incognito").GetBoolean());
        Assert.False(games.GetProperty("accountPool").GetProperty("enabled").GetBoolean());
        Assert.False(games.GetProperty("cloudSave").GetProperty("enabled").GetBoolean());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("""{"limits":{"gpuPanelOtherVendors":false}}""", false)]
    [InlineData("""{"limits":{"gpuPanelOtherVendors":true}}""", true)]
    public void Amd_and_intel_panels_are_players_only_when_the_owner_says_so(string? settings, bool others) =>
        // D-127: agent.json → games.gpuPanel.otherVendorsForPlayers (their settings are not rolled back at boot).
        Assert.Equal(others, ClubShell.Server.Agents.AgentConfig.GamesOf(settings).GetProperty("gpuPanel").GetProperty("otherVendorsForPlayers").GetBoolean());

    [Fact]
    public async Task A_pending_clone_renamed_in_windows_moves_to_that_seat()
    {
        // A pending PC (here: the MAC of a live PC, so it waits even though the fixture auto-approves) keeps its generated
        // name; registering again under the Windows name "PC-947" moves it to seat 947.
        var mac = TestAgent.RandomMac();
        var old = await TestAgent.CreateAsync(server, mac: mac);
        var hwid = TestAgent.RandomHwid();
        using (var pending = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(hwid, mac)))
        {
            await Contract.ReadErrorAsync(pending, 403, "forbidden", "pendingApproval");
        }

        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        try
        {
            using (var renamed = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(hwid, mac, machineName: "PC-947")))
            {
                await Contract.ReadErrorAsync(renamed, 403, "forbidden", "pendingApproval");
            }

            Assert.Equal((947, "PC-947"), await c.QuerySingleAsync<(int, string)>("SELECT number, name FROM pcs WHERE hwid = @hwid AND deleted_at IS NULL", new { hwid }));
            Assert.NotEqual(947, await c.QuerySingleAsync<int>("SELECT number FROM pcs WHERE id = @id", new { id = old.PcId }));
        }
        finally
        {
            await c.ExecuteAsync("UPDATE pcs SET deleted_at = now() WHERE number >= 937 AND deleted_at IS NULL");
        }
    }

    [Theory]
    [InlineData("hwid")]
    [InlineData("macAddress")]
    [InlineData("hardware")]
    public async Task Register_requires_its_fields(string field)
    {
        var body = JsonElement.Parse(TestAgent.RegisterBody(TestAgent.RandomHwid(), TestAgent.RandomMac()));
        var without = JsonSerializer.Serialize(body.EnumerateObject().Where(p => p.Name != field).ToDictionary(p => p.Name, p => p.Value));
        using var response = await TestAgent.RegisterAsync(server, without);
        var error = await Contract.ReadErrorAsync(response, 400, "validation");
        Assert.Equal(field, error.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
    }

    [Fact]
    public async Task Unknown_hwid_with_only_the_mac_of_a_live_pc_is_a_pending_duplicate_with_a_free_seat()
    {
        // Disk replacement without the PC's credentials (DESIGN §9): the HWID changed, the MAC did not, and nothing proves the
        // machine is that PC. It waits for the owner even though the fixture auto-approves, marked as a duplicate of the PC
        // to merge into it — with a number of its own: never a second live PC with the same number (D-110).
        var mac = TestAgent.RandomMac();
        var old = await TestAgent.CreateAsync(server, mac: mac);
        using var response = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(TestAgent.RandomHwid(), mac.ToLowerInvariant().Replace(':', '-'), old.PcId));
        var error = await Contract.ReadErrorAsync(response, 403, "forbidden", "pendingApproval");
        var pending = error.GetProperty("error").GetProperty("details").GetProperty("pcId").GetGuid();
        Assert.NotEqual(old.PcId, pending);

        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        var rows = (await c.QueryAsync<(Guid Id, int Number, bool Approved, bool Maintenance, byte[]? Secret, Guid? DuplicateOf)>(
            "SELECT id, number, approved, maintenance, signing_secret, duplicate_of FROM pcs WHERE id = ANY(@ids)", new { ids = new[] { old.PcId, pending } })).ToDictionary(r => r.Id);
        Assert.NotEqual(rows[old.PcId].Number, rows[pending].Number);
        Assert.False(rows[pending].Approved);
        Assert.True(rows[pending].Maintenance);
        Assert.Null(rows[pending].Secret);
        Assert.Equal(old.PcId, rows[pending].DuplicateOf);

        // A repeat keeps answering pendingApproval with the same PC.
        using var again = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(await c.QuerySingleAsync<string>("SELECT hwid FROM pcs WHERE id = @pending", new { pending }), mac));
        var repeat = await Contract.ReadErrorAsync(again, 403, "forbidden", "pendingApproval");
        Assert.Equal(pending, repeat.GetProperty("error").GetProperty("details").GetProperty("pcId").GetGuid());
    }

    [Fact]
    public async Task Same_hwid_keeps_the_pc_and_revokes_the_previous_credentials()
    {
        var first = await TestAgent.CreateAsync(server);
        var second = await TestAgent.CreateAsync(server, first.Hwid);
        Assert.Equal(first.PcId, second.PcId);
        Assert.NotEqual(first.Secret, second.Secret);

        using (var stale = await first.SendAsync(HttpMethod.Get, first.Path("config")))
        {
            await Contract.ReadErrorAsync(stale, 401, "unauthorized", "revoked");
        }

        using (var staleRefresh = await first.RefreshAsync())
        {
            await Contract.ReadErrorAsync(staleRefresh, 401, "unauthorized", "revoked");
        }

        using var fresh = await second.SendAsync(HttpMethod.Get, second.Path("config"));
        Assert.Equal(200, (int)fresh.StatusCode);
    }

    [Fact]
    public async Task Hwid_of_another_club_is_409()
    {
        var hwid = TestAgent.RandomHwid();
        await using (var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        {
            await c.ExecuteAsync(
                """
                WITH club AS (
                    INSERT INTO clubs (id, network_id, name) SELECT gen_random_uuid(), network_id, 'Other' FROM clubs LIMIT 1 RETURNING id)
                INSERT INTO pcs (id, club_id, number, name, hwid) SELECT gen_random_uuid(), id, 1, 'PC-01', @hwid FROM club
                """,
                new { hwid });
        }

        using var response = await TestAgent.RegisterAsync(server, TestAgent.RegisterBody(hwid, TestAgent.RandomMac()));
        await Contract.ReadErrorAsync(response, 409, "conflict");
    }

    [Fact]
    public async Task Refresh_rotates_once_and_reuse_revokes_everything()
    {
        var agent = await TestAgent.CreateAsync(server);
        var original = agent.RefreshToken;

        using var rotated = await agent.RefreshAsync();
        var body = await rotated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(200, (int)rotated.StatusCode);
        Assert.False(body.TryGetProperty("signingSecret", out _));
        var next = body.GetProperty("refreshToken").GetString()!;
        Assert.NotEqual(original, next);
        agent.AccessToken = body.GetProperty("accessToken").GetString()!;
        using (var ok = await agent.SendAsync(HttpMethod.Get, agent.Path("commands")))
        {
            Assert.Equal(200, (int)ok.StatusCode);
        }

        using (var reused = await agent.RefreshAsync(original))
        {
            await Contract.ReadErrorAsync(reused, 401, "unauthorized", "reused");
        }

        using (var afterReuse = await agent.RefreshAsync(next))
        {
            await Contract.ReadErrorAsync(afterReuse, 401, "unauthorized", "revoked");
        }

        using var access = await agent.SendAsync(HttpMethod.Get, agent.Path("commands"));
        await Contract.ReadErrorAsync(access, 401, "unauthorized", "revoked");
    }

    [Fact]
    public async Task Refresh_rejects_another_hwid_an_expired_token_and_a_deleted_pc()
    {
        var agent = await TestAgent.CreateAsync(server);
        using (var otherHwid = await agent.RefreshAsync(hwid: TestAgent.RandomHwid()))
        {
            await Contract.ReadErrorAsync(otherHwid, 401, "unauthorized", "revoked");
        }

        var expiring = await TestAgent.CreateAsync(server);
        server.Clock.Advance(TimeSpan.FromDays(30) + TimeSpan.FromSeconds(1));
        using (var expired = await expiring.RefreshAsync())
        {
            await Contract.ReadErrorAsync(expired, 401, "unauthorized", "expired");
        }

        var deleted = await TestAgent.CreateAsync(server);
        await using (var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        {
            await c.ExecuteAsync("UPDATE pcs SET deleted_at = now() WHERE id = @id", new { id = deleted.PcId });
        }

        using (var gone = await deleted.RefreshAsync())
        {
            await Contract.ReadErrorAsync(gone, 401, "unauthorized", "revoked");
        }

        using (var heartbeat = await deleted.SendAsync(HttpMethod.Post, deleted.Path("heartbeat"), TestAgent.Heartbeat()))
        {
            // Never 404 (DESIGN §3.1): the agent re-registers after the refresh is refused.
            await Contract.ReadErrorAsync(heartbeat, 401, "unauthorized", "revoked");
        }

        using var unknown = await agent.RefreshAsync(token: "never-issued");
        await Contract.ReadErrorAsync(unknown, 401, "unauthorized", "revoked");
    }

    [Theory]
    [InlineData("heartbeat", "POST")]
    [InlineData("telemetry", "POST")]
    [InlineData("config", "GET")]
    [InlineData("policies", "GET")]
    [InlineData("commands", "GET")]
    [InlineData("commands/0197a0b0-0000-7000-8000-000000000001/ack", "POST")]
    public async Task Another_pcs_path_is_403_pcMismatch(string rest, string method)
    {
        var agent = await TestAgent.CreateAsync(server);
        var other = await TestAgent.CreateAsync(server);
        var body = method == "POST" ? rest == "heartbeat" ? TestAgent.Heartbeat() : """{"samples":[],"events":[],"ok":true}""" : null;
        using var response = await agent.SendAsync(new HttpMethod(method), other.Path(rest), body);
        await Contract.ReadErrorAsync(response, 403, "forbidden", "pcMismatch");
    }

    [Fact]
    public async Task Heartbeat_is_stored_and_answers_the_versions()
    {
        var agent = await TestAgent.CreateAsync(server);
        using var response = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), TestAgent.Heartbeat());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("free", body.GetProperty("pcStatus").GetString());
        Assert.Equal(1, body.GetProperty("configVersion").GetInt32());
        Assert.Equal(1, body.GetProperty("policyVersion").GetInt32());
        Assert.Equal("1", body.GetProperty("catalogVersion").GetString());
        Assert.Equal(0, body.GetProperty("pendingCommands").GetInt32());

        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        var (at, shell) = await c.QuerySingleAsync<(DateTimeOffset, string)>("SELECT last_heartbeat_at, last_heartbeat->>'shellVersion' FROM pcs WHERE id = @id", new { id = agent.PcId });
        Assert.Equal(server.Clock.GetUtcNow(), at);
        Assert.Equal("1.4.2", shell);

        using var invalid = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), "{}");
        await Contract.ReadErrorAsync(invalid, 400, "validation");
    }

    [Fact]
    public async Task Heartbeat_accepts_an_empty_ip_and_shell_version()
    {
        // The agent sends "" when no usable IPv4 adapter exists; the contract requires the keys, not a value.
        var agent = await TestAgent.CreateAsync(server);
        var body = TestAgent.Heartbeat().Replace("\"ipAddress\":\"10.0.0.12\"", "\"ipAddress\":\"\"").Replace("\"shellVersion\":\"1.4.2\"", "\"shellVersion\":\"\"");
        using var response = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), body);
        Assert.Equal(200, (int)response.StatusCode);
    }

    [Fact]
    public async Task Telemetry_with_a_nul_character_is_stored_not_failed()
    {
        // jsonb rejects \u0000: without the replacement the batch fails with 500 and the agent retries it forever.
        var agent = await TestAgent.CreateAsync(server);
        var now = server.Clock.GetUtcNow();
        var batch = JsonSerializer.Serialize(new
        {
            samples = Array.Empty<object>(),
            events = new[] { new { kind = "shellCrash", at = now, data = new { module = "shell\0.dll", path = "C:\\u0000" } } },
        });
        using (var response = await agent.SendAsync(HttpMethod.Post, agent.Path("telemetry"), batch))
        {
            Assert.Equal(204, (int)response.StatusCode);
        }

        await using var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        var (module, path) = await c.QuerySingleAsync<(string, string)>("SELECT data->>'module', data->>'path' FROM telemetry_events WHERE pc_id = @id", new { id = agent.PcId });
        Assert.Equal("shell\ufffd.dll", module);
        Assert.Equal("C:\\u0000", path);
    }

    [Fact]
    public async Task Telemetry_takes_120_samples_and_1024_events_and_keeps_callAdmin()
    {
        var agent = await TestAgent.CreateAsync(server);
        var now = server.Clock.GetUtcNow();
        var samples = Enumerable.Range(0, 120).Select(i => new
        {
            cpuPct = 12.5, gpuPct = 40.0, ramUsedMb = 8000, temps = new { cpu = 55.0, gpu = 60.0 }, fps = (double?)null,
            netMbps = new { up = 1.0, down = 20.0 }, uptimeSec = 3600L + i, at = now.AddSeconds(-i),
        }).ToList();
        var callAdmin = new { kind = "callAdmin", at = now, data = new { pcId = agent.PcId, userId = (Guid?)null, category = "other", message = "help", at = now } };
        var events = Enumerable.Range(0, 1023).Select(i => (object)new { kind = "shellCrash", at = now, data = new { attempt = i } }).Append(callAdmin).ToList();
        var hardware = JsonElement.Parse(TestAgent.RegisterBody("x", "aa:bb:cc:dd:ee:ff")).GetProperty("hardware");
        var batch = JsonSerializer.Serialize(new { samples, events, hardware, logsTail = new[] { "WRN something" } });

        using (var response = await agent.SendAsync(HttpMethod.Post, agent.Path("telemetry"), batch))
        {
            Assert.Equal(204, (int)response.StatusCode);
        }

        await using (var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        {
            Assert.Equal(120, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM pc_metrics WHERE pc_id = @id", new { id = agent.PcId }));
            Assert.Equal(1024, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM telemetry_events WHERE pc_id = @id", new { id = agent.PcId }));
            Assert.Equal("help", await c.ExecuteScalarAsync<string>("SELECT data->>'message' FROM telemetry_events WHERE pc_id = @id AND kind = 'callAdmin'", new { id = agent.PcId }));
            Assert.Equal(16384, await c.ExecuteScalarAsync<int>("SELECT (hardware->>'ramMb')::int FROM pcs WHERE id = @id", new { id = agent.PcId }));
        }

        var tooMany = JsonSerializer.Serialize(new { samples = samples.Append(samples[0]), events = Array.Empty<object>() });
        using var rejected = await agent.SendAsync(HttpMethod.Post, agent.Path("telemetry"), tooMany);
        var error = await Contract.ReadErrorAsync(rejected, 400, "validation");
        Assert.Equal("samples", error.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
    }
}
