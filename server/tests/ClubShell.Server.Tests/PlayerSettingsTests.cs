using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClubShell.Server.Tests;

/// <summary>
/// A player's own game settings on the club server (D-114): the agent's upload link, commit, read and download, the
/// player's list and reset, the newest capture winning, a PC without the player's session refused, a guest refused,
/// the size limits — and the catalog sending <c>settingsPaths</c> (the owner's or the preset) to the agents.
/// </summary>
public sealed class PlayerSettingsTests(ServerFixture server) : LedgerCheckedTest(server), IClassFixture<ServerFixture>
{
    private static readonly byte[] Zip = Encoding.UTF8.GetBytes("PK fake zip: sensitivity 1.8");

    private async Task<(TestAgent Agent, TestPlayer Player, Guid Game)> PlayingAsync()
    {
        var (agent, player) = await Players.SignedInAsync(Server);
        var (status, _) = await Players.StartAsync(agent, player);
        Assert.Equal(201, status);
        var game = Guid.NewGuid();
        await Players.ExecuteAsync(
            Server,
            """
            INSERT INTO games (id, club_id, title, data, updated_at)
            SELECT @game, club_id, 'Settings Game', '{"launcher":"steam","launcherAppId":"730"}'::jsonb, now() FROM pcs WHERE id = @PcId
            """,
            new { game, agent.PcId });
        return (agent, player, game);
    }

    private async Task<JsonElement> TargetAsync(TestAgent agent, Guid user, Guid game, int status = 200) =>
        await Players.ReadAsync(await RawAsync(agent, HttpMethod.Post, $"/api/v1/users/{user}/game-settings/{game}/upload-target", "{}"), status);

    private async Task<int> PutAsync(string url, byte[] bytes)
    {
        using var http = Server.CreateClient();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var response = await http.PutAsync(new Uri(url).PathAndQuery, content);
        return (int)response.StatusCode;
    }

    /// <summary>Signed, around the contract-validating client: these routes and fields are beyond the vendored contract.</summary>
    private Task<HttpResponseMessage> RawAsync(TestAgent agent, HttpMethod method, string path, string? body = null)
    {
        var http = Server.CreateClient();
        return http.SendAsync(agent.Request(method, path, body));
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private Task<HttpResponseMessage> CommitAsync(TestAgent agent, Guid user, Guid game, string url, byte[] bytes, string? sha = null) =>
        RawAsync(agent, HttpMethod.Put, $"/api/v1/users/{user}/game-settings/{game}", JsonSerializer.Serialize(new { uploadUrl = url, sha256 = sha ?? Sha(bytes), sizeBytes = bytes.Length }));

    [Fact]
    public async Task Settings_saved_on_one_pc_are_read_back_downloaded_listed_and_reset()
    {
        var (agent, player, game) = await PlayingAsync();
        var path = $"/api/v1/users/{player.Id}/game-settings/{game}";
        Assert.Equal(204, (int)(await RawAsync(agent, HttpMethod.Get, path)).StatusCode);

        var target = await TargetAsync(agent, player.Id, game);
        var url = target.GetProperty("uploadUrl").GetString()!;
        Assert.Equal(8L * 1024 * 1024, target.GetProperty("maxBytes").GetInt64());
        Assert.Contains("/api/v1/player-settings/upload/", url, StringComparison.Ordinal);
        Assert.Equal(204, await PutAsync(url, Zip));
        var saved = await Players.ReadAsync(await CommitAsync(agent, player.Id, game, url, Zip), 200);
        Assert.Equal((Sha(Zip), (long)Zip.Length), (saved.GetProperty("sha256").GetString(), saved.GetProperty("sizeBytes").GetInt64()));

        // The link is used up: the same upload cannot be committed twice.
        await Contract.ReadErrorAsync(await CommitAsync(agent, player.Id, game, url, Zip), 400, "validation");

        var bundle = await Players.ReadAsync(await RawAsync(agent, HttpMethod.Get, path), 200);
        using (var http = Server.CreateClient())
        {
            var bytes = await http.GetByteArrayAsync(new Uri(bundle.GetProperty("url").GetString()!).PathAndQuery);
            Assert.Equal(Zip, bytes);
        }

        var list = await Players.ReadAsync(await RawAsync(agent, HttpMethod.Get, $"/api/v1/users/{player.Id}/game-settings"), 200);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(("Settings Game", game), (item.GetProperty("title").GetString(), item.GetProperty("gameId").GetGuid()));

        Assert.Equal(204, (int)(await RawAsync(agent, HttpMethod.Delete, path)).StatusCode);
        await Contract.ReadErrorAsync(await RawAsync(agent, HttpMethod.Delete, path), 404, "notFound");
        Assert.Equal(204, (int)(await RawAsync(agent, HttpMethod.Get, path)).StatusCode);
    }

    [Fact]
    public async Task The_newest_capture_wins_over_a_late_retry()
    {
        var (agent, player, game) = await PlayingAsync();
        var older = (await TargetAsync(agent, player.Id, game)).GetProperty("uploadUrl").GetString()!;
        await Players.ExecuteAsync(Server, "UPDATE player_game_setting_links SET created_at = created_at - interval '5 minutes' WHERE kind = 'upload'");
        var newer = (await TargetAsync(agent, player.Id, game)).GetProperty("uploadUrl").GetString()!;
        byte[] oldZip = Encoding.UTF8.GetBytes("old settings"), newZip = Encoding.UTF8.GetBytes("new settings");
        Assert.Equal(204, await PutAsync(older, oldZip));
        Assert.Equal(204, await PutAsync(newer, newZip));

        await Players.ReadAsync(await CommitAsync(agent, player.Id, game, newer, newZip), 200);
        var answer = await Players.ReadAsync(await CommitAsync(agent, player.Id, game, older, oldZip), 200);
        Assert.Equal(Sha(newZip), answer.GetProperty("sha256").GetString());
        Assert.Equal(Sha(newZip), await Players.ScalarAsync<string>(Server, "SELECT sha256 FROM player_game_settings WHERE user_id = @Id", new { player.Id }));
    }

    [Fact]
    public async Task A_pc_without_the_players_session_and_a_guest_are_refused_and_bad_uploads_are_not_kept()
    {
        var (agent, player, game) = await PlayingAsync();
        var stranger = await TestAgent.CreateAsync(Server);
        await Contract.ReadErrorAsync(await RawAsync(stranger, HttpMethod.Get, $"/api/v1/users/{player.Id}/game-settings/{game}"), 403, "forbidden", "noSession");
        await Contract.ReadErrorAsync(await RawAsync(stranger, HttpMethod.Post, $"/api/v1/users/{player.Id}/game-settings/{game}/upload-target", "{}"), 403, "forbidden", "noSession");

        var guest = Guid.NewGuid();
        await Players.ExecuteAsync(Server, "UPDATE users SET role = 'guest' WHERE id = @Id", new { player.Id });
        try
        {
            await Contract.ReadErrorAsync(await RawAsync(agent, HttpMethod.Post, $"/api/v1/users/{player.Id}/game-settings/{game}/upload-target", "{}"), 403, "forbidden", "guest");
        }
        finally
        {
            await Players.ExecuteAsync(Server, "UPDATE users SET role = 'member' WHERE id = @Id", new { player.Id });
        }

        await Contract.ReadErrorAsync(await RawAsync(agent, HttpMethod.Post, $"/api/v1/users/{player.Id}/game-settings/{guest}/upload-target", "{}"), 404, "notFound");

        // A sha that does not match, an upload over the limit, a link of an unknown token.
        var url = (await TargetAsync(agent, player.Id, game)).GetProperty("uploadUrl").GetString()!;
        Assert.Equal(204, await PutAsync(url, Zip));
        await Contract.ReadErrorAsync(await CommitAsync(agent, player.Id, game, url, Zip, sha: new string('0', 64)), 400, "validation");
        Assert.Equal(400, await PutAsync((await TargetAsync(agent, player.Id, game)).GetProperty("uploadUrl").GetString()!, new byte[(8 * 1024 * 1024) + 1]));
        Assert.Equal(404, await PutAsync(url[..(url.LastIndexOf('/') + 1)] + "unknown-token", Zip));
        Assert.Equal(0L, await Players.ScalarAsync<long>(Server, "SELECT count(*) FROM player_game_settings WHERE user_id = @Id", new { player.Id }));
    }

    [Fact]
    public async Task The_catalog_sends_settings_paths_the_owners_or_the_preset()
    {
        var (agent, _, game) = await PlayingAsync();
        async Task<string[]?> PathsAsync()
        {
            var body = await Players.ReadAsync(await RawAsync(agent, HttpMethod.Get, $"/api/v1/games/{game}"), 200);
            return body.TryGetProperty("settingsPaths", out var paths) && paths.ValueKind == JsonValueKind.Array
                ? [.. paths.EnumerateArray().Select(p => p.GetString()!)]
                : null;
        }

        // Never set by the owner, Steam app 730: the CS2 preset.
        Assert.Equal<string[]>([@"{steamPath}\userdata\*\730\local\cfg", @"{installPath}\game\csgo\cfg\autoexec.cfg"], await PathsAsync());
        await Players.ExecuteAsync(Server, "UPDATE games SET settings_paths = '{}' WHERE id = @game", new { game });
        Assert.Null(await PathsAsync());
        await Players.ExecuteAsync(Server, @"UPDATE games SET settings_paths = ARRAY['%APPDATA%\Game\cfg', '%APPDATA%\Battle.net\Battle.net.config'] WHERE id = @game", new { game });
        // A launcher's sign-in never goes out, whatever the row says.
        Assert.Equal<string[]>([@"%APPDATA%\Game\cfg"], await PathsAsync());
    }
}
