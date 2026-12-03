using System.Net.Http.Json;
using System.Text.Json;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Serialization;
using ClubShell.Server.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace ClubShell.Server.Tests;

/// <summary>
/// <c>GET /agents/{pcId}/config</c> and <c>/policies</c> (DESIGN §5.9, §7.3): features that answer 501 are sent as an
/// explicit <c>false</c>, versions equal the heartbeat's, strong ETags <c>"c&lt;v&gt;"</c>/<c>"p&lt;v&gt;"</c> with 304, and
/// the policy seed bumps <c>policyVersion</c> only when it changes.
/// </summary>
public sealed class ConfigTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Config_sends_every_unimplemented_feature_as_false_and_the_heartbeat_version()
    {
        var agent = await TestAgent.CreateAsync(server);
        using var response = await agent.SendAsync(HttpMethod.Get, agent.Path("config"));
        var config = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("\"c1\"", response.Headers.ETag!.ToString());

        var features = config.GetProperty("shell").GetProperty("features");
        foreach (var feature in new[] { "shop", "chat", "booking", "tournaments", "topup", "apps" })
        {
            Assert.False(features.GetProperty(feature).GetBoolean(), feature);
        }

        // Cash desk part 3 (D-62): the call-admin route and the desk's inbox exist, so the owner's switch decides, on by default.
        Assert.True(features.GetProperty("profile").GetBoolean());
        Assert.True(features.GetProperty("callAdmin").GetBoolean());
        Assert.False(config.GetProperty("games").GetProperty("accountPool").GetProperty("enabled").GetBoolean());
        Assert.False(config.GetProperty("games").GetProperty("cloudSave").GetProperty("enabled").GetBoolean());
        // D-112: browsers always private unless the owner turns it off.
        Assert.True(config.GetProperty("games").GetProperty("browser").GetProperty("incognito").GetBoolean());
        Assert.False(config.GetProperty("updates").GetProperty("enabled").GetBoolean());
        Assert.True(config.GetProperty("anticheat").GetProperty("reportViolations").GetBoolean());
        Assert.Equal(60, config.GetProperty("session").GetProperty("graceSec").GetInt32());
        // D-109: the low-time marks the owner has not set (the agent adds the last minute).
        Assert.Equal([10, 7, 5], config.GetProperty("session").GetProperty("warningMinutes").EnumerateArray().Select(m => m.GetInt32()));
        Assert.Equal(240, config.GetProperty("offline").GetProperty("maxOfflineMinutes").GetInt32());
        Assert.Equal("ClubShell", config.GetProperty("shell").GetProperty("club").GetProperty("name").GetString());
        Assert.Equal(agent.Registration.GetProperty("pc").GetProperty("number").GetInt32(), config.GetProperty("number").GetInt32());
        Assert.Equal(config.GetRawText(), agent.Registration.GetProperty("config").GetRawText());

        using var heartbeat = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), TestAgent.Heartbeat());
        Assert.Equal(config.GetProperty("version").GetInt32(), (await heartbeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("configVersion").GetInt32());

        using var cached = agent.Request(HttpMethod.Get, agent.Path("config"));
        cached.Headers.TryAddWithoutValidation("If-None-Match", "\"c1\"");
        using (var notModified = await server.Http.SendAsync(cached))
        {
            Assert.Equal(304, (int)notModified.StatusCode);
        }

        // A restart may carry other Agents:*/Sessions:* values: the version moves, so agents refetch and "c1" is stale.
        await server.Services.GetRequiredService<ClubRepository>().EnsureAsync(server.Services.GetRequiredService<ClubOptions>());
        using (var restarted = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), TestAgent.Heartbeat()))
        {
            Assert.Equal(2, (await restarted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("configVersion").GetInt32());
        }

        using var stale = agent.Request(HttpMethod.Get, agent.Path("config"));
        stale.Headers.TryAddWithoutValidation("If-None-Match", "\"c1\"");
        using var fresh = await server.Http.SendAsync(stale);
        Assert.Equal(200, (int)fresh.StatusCode);
        Assert.Equal("\"c2\"", fresh.Headers.ETag!.ToString());
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("""{"features":{"shop":true}}""", true)]
    [InlineData("""{"features":{"callAdmin":true}}""", true)]
    [InlineData("""{"features":{"callAdmin":false}}""", false)]
    public void Served_callAdmin_follows_the_owner_setting_default_true(string? settings, bool callAdmin) =>
        Assert.Equal(callAdmin, Agents.AgentConfig.FeaturesOf(settings).GetProperty("callAdmin").GetBoolean());

    [Theory]
    [InlineData(null, "10,7,5")]
    [InlineData("""{"limits":{"minorAge":18}}""", "10,7,5")]
    [InlineData("""{"limits":{"warningMinutes":null}}""", "10,7,5")]
    [InlineData("""{"limits":{"warningMinutes":[]}}""", "")]
    [InlineData("""{"limits":{"warningMinutes":[5,15,1,15]}}""", "15,5")]
    public void The_pc_gets_the_owners_low_time_marks_without_the_last_minute(string? settings, string marks) =>
        Assert.Equal(marks, string.Join(",", Sessions.Billing.ClubPricing.WarningMinutesOf(settings)));

    [Fact]
    public async Task Policies_carry_the_seed_with_an_etag_and_a_reseed_bumps_the_version()
    {
        var agent = await TestAgent.CreateAsync(server);
        using var response = await agent.SendAsync(HttpMethod.Get, agent.Path("policies"));
        var policy = await response.Content.ReadFromJsonAsync<JsonElement>();
        var version = policy.GetProperty("version").GetInt32();
        Assert.Equal($"\"p{version}\"", response.Headers.ETag!.ToString());
        Assert.Equal("deny", policy.GetProperty("processAllowlist").GetProperty("mode").GetString());

        using (var heartbeat = await agent.SendAsync(HttpMethod.Post, agent.Path("heartbeat"), TestAgent.Heartbeat()))
        {
            Assert.Equal(version, (await heartbeat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("policyVersion").GetInt32());
        }

        using (var request = agent.Request(HttpMethod.Get, agent.Path("policies")))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", $"\"p{version}\"");
            using var notModified = await server.Http.SendAsync(request);
            Assert.Equal(304, (int)notModified.StatusCode);
            Assert.Equal($"\"p{version}\"", notModified.Headers.ETag!.ToString());
        }

        // The same seed on the next start changes nothing; an edited seed is a new version.
        var clubs = server.Services.GetRequiredService<ClubRepository>();
        var seed = JsonDefaults.Deserialize<Policy>(policy.GetRawText())!;
        Assert.Equal(0, await clubs.SeedPolicyAsync(seed with { Version = 99 }));
        Assert.Equal(1, await clubs.SeedPolicyAsync(seed with { Kiosk = seed.Kiosk with { IdleTimeoutSec = 600 } }));

        using var reseeded = await agent.SendAsync(HttpMethod.Get, agent.Path("policies"));
        var next = await reseeded.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(version + 1, next.GetProperty("version").GetInt32());
        Assert.Equal(600, next.GetProperty("kiosk").GetProperty("idleTimeoutSec").GetInt32());
        Assert.Equal($"\"p{version + 1}\"", reseeded.Headers.ETag!.ToString());
    }
}

/// <summary>
/// «Позвать администратора» follows the owner's switch (cash desk part 3, D-62): on by default — in the served config and in
/// the console's default <c>features</c> — and off once the owner saves it off (a new config version reaches the PCs).
/// </summary>
public sealed class CallAdminConfigTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Served_callAdmin_follows_the_owner_switch()
    {
        var owner = await Staff.LoginAsync(server, Staff.OwnerPin);
        var agent = await TestAgent.CreateAsync(server);
        Assert.True((await Staff.ExpectAsync(server, 200, HttpMethod.Get, "/club", owner)).GetProperty("features").GetProperty("callAdmin").GetBoolean());
        Assert.True(await CallAdminAsync(agent));

        object Features(bool callAdmin) => new
        {
            features = new { shop = false, chat = false, booking = false, tournaments = false, profile = true, topup = false, apps = false, callAdmin, gpuPanel = false },
        };
        var version = await Players.ScalarAsync<int>(server, "SELECT config_version FROM clubs");
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Features(false));
        Assert.False(await CallAdminAsync(agent));
        Assert.Equal(version + 1, await Players.ScalarAsync<int>(server, "SELECT config_version FROM clubs"));
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Features(true));
        Assert.True(await CallAdminAsync(agent));
    }

    private static async Task<bool> CallAdminAsync(TestAgent agent)
    {
        using var response = await agent.SendAsync(HttpMethod.Get, agent.Path("config"));
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("shell").GetProperty("features").GetProperty("callAdmin").GetBoolean();
    }
}

/// <summary>
/// D-112: «Браузер всегда в режиме инкогнито» (<c>limits.browserIncognito</c>): on by default in the console and in the
/// served config, off once the owner saves it off — a new config version reaches the PCs.
/// </summary>
public sealed class BrowserIncognitoConfigTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Served_browser_incognito_follows_the_owner_switch()
    {
        var owner = await Staff.LoginAsync(server, Staff.OwnerPin);
        var agent = await TestAgent.CreateAsync(server);
        var club = await Staff.ExpectAsync(server, 200, HttpMethod.Get, "/club", owner);
        Assert.True(club.GetProperty("limits").GetProperty("browserIncognito").GetBoolean());
        Assert.True(await IncognitoAsync(agent));

        var version = await Players.ScalarAsync<int>(server, "SELECT config_version FROM clubs");
        var limits = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(club.GetProperty("limits").GetRawText())!;
        object Limits(bool on) => new { limits = new Dictionary<string, object>(limits.Select(p => KeyValuePair.Create(p.Key, (object)p.Value))) { ["browserIncognito"] = on } };
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Limits(false));
        Assert.False(await IncognitoAsync(agent));
        Assert.Equal(version + 1, await Players.ScalarAsync<int>(server, "SELECT config_version FROM clubs"));
        Assert.False((await Staff.ExpectAsync(server, 200, HttpMethod.Get, "/club", owner)).GetProperty("limits").GetProperty("browserIncognito").GetBoolean());

        await Staff.ExpectAsync(server, 400, HttpMethod.Patch, "/club", owner, new { limits = new { browserIncognito = "yes" } });
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Limits(true));
        Assert.True(await IncognitoAsync(agent));
    }

    private static async Task<bool> IncognitoAsync(TestAgent agent)
    {
        using var response = await agent.SendAsync(HttpMethod.Get, agent.Path("config"));
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("games").GetProperty("browser").GetProperty("incognito").GetBoolean();
    }
}

/// <summary>
/// D-127: «Игроки могут открывать панель видеокарты» (<c>features.gpuPanel</c>) on by default, and «Игроки могут
/// открывать панели AMD и Intel» (<c>limits.gpuPanelOtherVendors</c>, beyond the contract) off by default; saving either
/// bumps the config version so the PCs get it.
/// </summary>
public sealed class GpuPanelConfigTests(ServerFixture server) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Served_gpu_panel_switches_follow_the_owner()
    {
        var owner = await Staff.LoginAsync(server, Staff.OwnerPin);
        var agent = await TestAgent.CreateAsync(server);
        var club = await Staff.ExpectAsync(server, 200, HttpMethod.Get, "/club", owner);
        Assert.False(club.GetProperty("limits").GetProperty("gpuPanelOtherVendors").GetBoolean());
        var config = await ConfigAsync(agent);
        Assert.False(config.GetProperty("games").GetProperty("gpuPanel").GetProperty("otherVendorsForPlayers").GetBoolean());

        var version = await Players.ScalarAsync<int>(server, "SELECT config_version FROM clubs");
        var limits = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(club.GetProperty("limits").GetRawText())!;
        object Limits(object on) => new { limits = new Dictionary<string, object>(limits.Select(p => KeyValuePair.Create(p.Key, (object)p.Value))) { ["gpuPanelOtherVendors"] = on } };
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Limits(true));
        Assert.True((await ConfigAsync(agent)).GetProperty("games").GetProperty("gpuPanel").GetProperty("otherVendorsForPlayers").GetBoolean());
        Assert.Equal(version + 1, await Players.ScalarAsync<int>(server, "SELECT config_version FROM clubs"));
        await Staff.ExpectAsync(server, 400, HttpMethod.Patch, "/club", owner, Limits("yes"));
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Limits(false));

        object Features(bool gpuPanel) => new
        {
            features = new { shop = false, chat = false, booking = false, tournaments = false, profile = true, topup = false, apps = false, callAdmin = true, gpuPanel },
        };
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Features(false));
        Assert.False((await ConfigAsync(agent)).GetProperty("shell").GetProperty("features").GetProperty("gpuPanel").GetBoolean());
        await Staff.ExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Features(true));
        Assert.True((await ConfigAsync(agent)).GetProperty("shell").GetProperty("features").GetProperty("gpuPanel").GetBoolean());
    }

    private static async Task<JsonElement> ConfigAsync(TestAgent agent)
    {
        using var response = await agent.SendAsync(HttpMethod.Get, agent.Path("config"));
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
