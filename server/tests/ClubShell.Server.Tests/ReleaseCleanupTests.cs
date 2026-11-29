using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClubShell.Server.Updates;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// D-122: the owner's «Автоочистка» reaches the PCs as <c>storage.cleanup.enabled</c>, and the update storage keeps the last
/// releases of each channel only, never the current one, a newer one, one a PC runs, a fresh one or anything behind a link.
/// </summary>
public sealed class ReleaseCleanupTests(UpdateServerFixture server) : IClassFixture<UpdateServerFixture>
{
    [Fact]
    public void Plan_keeps_the_newest_up_to_the_current_one_and_what_is_in_use()
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-10);
        ReleaseStorageCleanup.VersionFolder F(string v, DateTimeOffset? at = null) => new(v, at ?? old);
        var folders = new[] { F("1.0.30"), F("1.0.31"), F("1.0.32"), F("1.0.33"), F("1.0.34"), F("1.0.35"), F("1.0.29", now.AddHours(-2)), F("1.0.28") };

        var plan = ReleaseStorageCleanup.Plan(folders, "1.0.34", 3, new HashSet<string> { "1.0.30" }, now);

        Assert.Equal(new[] { "1.0.31", "1.0.28" }, plan);
        Assert.Empty(ReleaseStorageCleanup.Plan(folders, null, 3, new HashSet<string>(), now));
        Assert.Equal(new[] { "1.0.33", "1.0.32", "1.0.31", "1.0.30", "1.0.28" }, ReleaseStorageCleanup.Plan(folders, "1.0.34", 0, new HashSet<string>(), now));
    }

    [Fact]
    public async Task Old_release_folders_go_and_the_rest_stays()
    {
        var storage = server.Services.GetRequiredService<UpdateOptions>().StoragePath;
        var stable = Path.Combine(storage, "stable");
        var outside = Directory.CreateTempSubdirectory("clubshell-outside-").FullName;
        File.WriteAllText(Path.Combine(outside, "precious.msi"), "keep");
        var old = DateTime.UtcNow.AddDays(-10);
        foreach (var version in new[] { "1.1.0", "1.2.0", "1.3.0", "1.4.0", "1.4.5", "1.5.0", "2.0.0", "junk" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(stable, version)).FullName;
            File.WriteAllText(Path.Combine(dir, $"ClubShell-{version}.msi"), version);
            File.SetLastWriteTimeUtc(Path.Combine(dir, $"ClubShell-{version}.msi"), old);
            Directory.SetLastWriteTimeUtc(dir, old);
        }

        File.WriteAllText(Path.Combine(stable, "1.4.0", "ClubShell-1.4.1.msi.part"), "partial");
        File.SetLastWriteTimeUtc(Path.Combine(stable, "1.4.0", "ClubShell-1.4.1.msi.part"), old);
        Directory.SetLastWriteTimeUtc(Path.Combine(stable, "1.4.0"), old);
        Directory.CreateSymbolicLink(Path.Combine(stable, "1.0.9"), outside);
        await server.Services.GetRequiredService<Releases>().SaveAsync(
            "stable", "1.5.0", JsonSerializer.SerializeToElement(new { version = "1.5.0", components = new { agent = new { url = "/stable/1.5.0/ClubShell-1.5.0.msi" } } }),
            DateTimeOffset.UtcNow);

        // A PC still runs 1.2.0.
        var agent = await TestAgent.CreateAsync(server);
        await using (var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        {
            await c.ExecuteAsync("UPDATE pcs SET shell_version = '1.2.0' WHERE id = @id", new { id = agent.PcId });
        }

        await server.Services.GetRequiredService<ReleaseStorageCleanup>().RunAsync(CancellationToken.None);

        string[] left = [.. Directory.EnumerateFileSystemEntries(stable).Select(Path.GetFileName).Order(StringComparer.Ordinal)!];
        Assert.Equal(new[] { "1.0.9", "1.2.0", "1.4.0", "1.4.5", "1.5.0", "2.0.0", "junk" }, left);
        Assert.False(File.Exists(Path.Combine(stable, "1.4.0", "ClubShell-1.4.1.msi.part")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "precious.msi")));
        Directory.Delete(outside, recursive: true);
    }

    [Fact]
    public async Task Automatic_cleanup_is_on_by_default_and_follows_the_owner()
    {
        using var raw = server.CreateDefaultClient();
        var agent = await TestAgent.CreateAsync(server);
        var owner = await LoginAsync(server, OwnerPin);

        var status = await Players.ReadAsync(await raw.SendAsync(Admin(HttpMethod.Get, owner)), 200);
        Assert.True(status.GetProperty("autoCleanup").GetBoolean());
        var config = await Players.ReadAsync(await agent.SendAsync(HttpMethod.Get, agent.Path("config")), 200);
        Assert.True(config.GetProperty("storage").GetProperty("cleanup").GetProperty("enabled").GetBoolean());
        var auto = status.GetProperty("auto").GetBoolean();

        var saved = await Players.ReadAsync(await raw.SendAsync(Admin(HttpMethod.Patch, owner, new { autoCleanup = false })), 200);
        Assert.False(saved.GetProperty("autoCleanup").GetBoolean());
        Assert.Equal(auto, saved.GetProperty("auto").GetBoolean());
        config = await Players.ReadAsync(await agent.SendAsync(HttpMethod.Get, agent.Path("config")), 200);
        Assert.False(config.GetProperty("storage").GetProperty("cleanup").GetProperty("enabled").GetBoolean());

        Assert.Equal(400, (int)(await raw.SendAsync(Admin(HttpMethod.Patch, owner, new { }))).StatusCode);
        Assert.Equal(400, (int)(await raw.SendAsync(Admin(HttpMethod.Patch, owner, new { autoCleanup = "no" }))).StatusCode);
        Assert.Equal(403, (int)(await raw.SendAsync(Admin(HttpMethod.Patch, await LoginAsync(server, CashierPin), new { autoCleanup = true }))).StatusCode);

        await Players.ReadAsync(await raw.SendAsync(Admin(HttpMethod.Patch, owner, new { autoCleanup = true })), 200);
        config = await Players.ReadAsync(await agent.SendAsync(HttpMethod.Get, agent.Path("config")), 200);
        Assert.True(config.GetProperty("storage").GetProperty("cleanup").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Health_shows_what_the_last_cleanup_freed()
    {
        using var raw = server.CreateDefaultClient();
        var owner = await LoginAsync(server, OwnerPin);
        var agent = await TestAgent.CreateAsync(server);
        var at = new DateTimeOffset(2026, 11, 29, 4, 31, 0, TimeSpan.Zero);
        await Players.ReadAsync(await agent.HeartbeatAsync(cleanup: new { at, freedBytes = 734003200L, files = 12, processes = 1, lowDisk = false, freeBytes = 52_000_000_000L }), 200);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/admin/health");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        var health = await Players.ReadAsync(await raw.SendAsync(request), 200);
        var pc = health.GetProperty("pcs").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == agent.PcId);

        Assert.Equal((734003200L, 12, at), (pc.GetProperty("cleanup").GetProperty("freedBytes").GetInt64(), pc.GetProperty("cleanup").GetProperty("files").GetInt32(),
            pc.GetProperty("cleanup").GetProperty("at").GetDateTimeOffset()));
        Assert.Equal(JsonValueKind.Null, pc.GetProperty("gamesVolume").ValueKind);
    }

    private static HttpRequestMessage Admin(HttpMethod method, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/v1/admin/updates");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return request;
    }
}
