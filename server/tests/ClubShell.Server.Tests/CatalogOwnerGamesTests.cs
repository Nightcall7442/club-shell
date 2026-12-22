using System.Text.Json;
using ClubShell.Server.Games;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// The owner's own games (beyond the contract): <c>POST /admin/games</c> adds one, <c>PUT /admin/games/{id}</c> replaces how
/// it starts and looks, <c>DELETE /admin/games/{id}</c> removes it; each moves <c>catalog_version</c> and the agent's
/// <c>GET /games</c> follows. Whatever the owner touched is <c>origin = 'club'</c>: the seed of the next start neither
/// reverts, restores nor deletes it, while the untouched seed games still follow the file.
/// </summary>
public sealed class CatalogOwnerGamesTests(ExampleCatalogFixture server) : IClassFixture<ExampleCatalogFixture>
{
    private static readonly Guid Cs16 = Guid.Parse("c016600d-9340-4cb1-84c3-3515b75aface");
    private static readonly Guid Cs2 = Guid.Parse("5f504f55-cff1-4d58-bedc-5976a3cee48b");
    private static readonly Guid Dota = Guid.Parse("b3f9dd56-a3ec-4c5e-abf6-412ce22c1e2b");

    [Fact]
    public async Task The_owner_adds_edits_and_deletes_a_game_and_the_agent_follows()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var version = await Players.ScalarAsync<int>(server, "SELECT catalog_version FROM clubs");

        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new
        {
            title = "  Half-Life  ", launcher = "exe", exePath = @"G:\Games\Half-Life\hl.exe", args = " -console ", category = new[] { "shooter", " singleplayer ", "shooter" },
            description = "Классика.", videoUrl = " https://cdn.example.com/hl.webm ",
        });
        Assert.Equal(200, status);
        var game = body.GetProperty("game");
        var id = game.GetProperty("id").GetGuid();
        Assert.Equal(("Half-Life", "exe", @"G:\Games\Half-Life\hl.exe", "-console", true, JsonValueKind.Null, "Классика.", "https://cdn.example.com/hl.webm"), (
            game.GetProperty("title").GetString(), game.GetProperty("launcher").GetString(), game.GetProperty("exePath").GetString(),
            game.GetProperty("args").GetString(), game.GetProperty("custom").GetBoolean(), game.GetProperty("coverUrl").ValueKind,
            game.GetProperty("description").GetString(), game.GetProperty("videoUrl").GetString()));
        Assert.Equal(["shooter", "singleplayer"], game.GetProperty("category").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(version + 1, await Players.ScalarAsync<int>(server, "SELECT catalog_version FROM clubs"));

        // The trailer reaches the PCs with the rest of the card: the shell plays it behind the game's art.
        var agent = await TestAgent.CreateAsync(server);
        var seen = (await AgentGamesAsync(agent)).Single(g => g.GetProperty("id").GetGuid() == id);
        Assert.Equal(("exe", @"G:\Games\Half-Life\hl.exe", "-console", "https://cdn.example.com/hl.webm"),
            (seen.GetProperty("launcher").GetString(), seen.GetProperty("exePath").GetString(), seen.GetProperty("args").GetString(),
             seen.GetProperty("videoUrl").GetString()));

        // A Steam game without a cover gets its store art and runs no exe of its own.
        (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "Terraria", launcher = "steam", launcherAppId = "105600", exePath = @"C:\x.exe" });
        Assert.Equal(200, status);
        Assert.Equal(("https://cdn.cloudflare.steamstatic.com/steam/apps/105600/library_600x900.jpg", JsonValueKind.Null), (
            body.GetProperty("game").GetProperty("coverUrl").GetString(), body.GetProperty("game").GetProperty("exePath").ValueKind));

        (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new
        {
            title = "Half-Life 1", launcher = "exe", exePath = @" ""\\nas\games\Half-Life\hl.exe"" ", coverUrl = "https://cdn.example.com/hl.jpg",
        });
        Assert.Equal(200, status);
        game = body.GetProperty("game");
        // A save replaces the card: no videoUrl in it is no trailer, as no args are none.
        Assert.Equal(("Half-Life 1", @"\\nas\games\Half-Life\hl.exe", "https://cdn.example.com/hl.jpg", JsonValueKind.Null, 0, JsonValueKind.Null), (
            game.GetProperty("title").GetString(), game.GetProperty("exePath").GetString(), game.GetProperty("coverUrl").GetString(),
            game.GetProperty("args").ValueKind, game.GetProperty("category").GetArrayLength(), game.GetProperty("videoUrl").ValueKind));
        Assert.Equal(version + 3, await Players.ScalarAsync<int>(server, "SELECT catalog_version FROM clubs"));

        // The contract's list (through the validating client) carries the new fields too.
        var list = await ExpectAsync(server, 200, HttpMethod.Get, "/games", owner);
        Assert.Equal("Half-Life 1", list.GetProperty("items").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == id).GetProperty("title").GetString());

        Assert.Equal(200, (await SendRawAsync(HttpMethod.Delete, $"/games/{id}", owner)).Status);
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Delete, $"/games/{id}", owner)).Status);
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Delete, "/games/not-a-game", owner)).Status);
        Assert.Equal(version + 4, await Players.ScalarAsync<int>(server, "SELECT catalog_version FROM clubs"));
        list = await ExpectAsync(server, 200, HttpMethod.Get, "/games", owner);
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), g => g.GetProperty("id").GetGuid() == id);
        Assert.DoesNotContain(await AgentGamesAsync(agent), g => g.GetProperty("id").GetGuid() == id);
        Assert.Equal("game", (await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "X", launcher = "exe", exePath = @"C:\x.exe" }))
            .Body.GetProperty("error").GetProperty("details").GetProperty("what").GetString());

        Assert.Equal("gameAdd gameDelete gameSave", await Players.ScalarAsync<string>(server,
            "SELECT string_agg(action, ' ' ORDER BY action) FROM audit_entries WHERE meta ->> 'gameId' = @id", new { id = id.ToString() }));
    }

    [Fact]
    public async Task Bad_cards_are_refused_and_only_the_owner_edits()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var cashier = await LoginAsync(server, CashierPin);
        var good = new { title = "Game", launcher = "exe", exePath = @"G:\Game\game.exe" };
        foreach (var (token, method, path, request, expected, reason) in new (string, HttpMethod, string, object, int, string)[]
        {
            (cashier, HttpMethod.Post, "/games", good, 403, "ownerOnly"),
            (cashier, HttpMethod.Put, $"/games/{Cs16}", good, 403, "ownerOnly"),
            (cashier, HttpMethod.Delete, $"/games/{Cs16}", new { }, 403, "ownerOnly"),
            (owner, HttpMethod.Post, "/games", new { launcher = "exe", exePath = @"G:\Game\game.exe" }, 400, "required"),
            (owner, HttpMethod.Post, "/games", new { title = "   ", launcher = "exe", exePath = @"G:\Game\game.exe" }, 400, "required"),
            (owner, HttpMethod.Post, "/games", new { title = new string('x', 101), launcher = "exe", exePath = @"G:\Game\game.exe" }, 400, "max"),
            (owner, HttpMethod.Post, "/games", new { title = "Game" }, 400, "required"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "origin" }, 400, "enum"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe" }, 400, "required"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = "game.exe" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\Game\readme.txt" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "steam" }, 400, "required"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "steam", launcherAppId = "abc" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", coverUrl = "ftp://x/y.jpg" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", videoUrl = "http://cdn.example.com/g.mp4" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", videoUrl = "g.mp4" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", videoUrl = "https://x.com/" + new string('v', 2000) }, 400, "max"),
            (owner, HttpMethod.Put, $"/games/{Cs16}", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", videoUrl = "javascript:alert(1)" }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", category = new[] { "a", "b", "c", "d", "e", "f" } }, 400, "max"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", category = new[] { "bad key" } }, 400, "format"),
            (owner, HttpMethod.Post, "/games", new { title = "Game", launcher = "exe", exePath = @"G:\g.exe", category = "shooter" }, 400, "format"),
            (owner, HttpMethod.Put, $"/games/{Guid.NewGuid()}", good, 404, "game"),
            (owner, HttpMethod.Put, "/games/not-a-game", good, 404, "game"),
        })
        {
            var (status, body) = await SendRawAsync(method, path, token, method == HttpMethod.Delete ? null : request);
            var details = body.GetProperty("error").GetProperty("details");
            Assert.Equal((expected, reason), (status, details.TryGetProperty("reason", out var r) ? r.GetString() : details.GetProperty("what").GetString()));
        }

        Assert.Equal(0, await Players.ScalarAsync<int>(server, "SELECT count(*)::int FROM games WHERE title = 'Game'"));
    }

    /// <summary>
    /// SHELL_CHANGES 96: a game refused for want of administrator rights (error 740) is flagged on its card with the PC
    /// and time; «Запускать без прав администратора» reaches the PCs and the flag goes; a save without the field keeps it.
    /// </summary>
    [Fact]
    public async Task Run_without_administrator_rights_is_offered_after_an_elevation_failure_and_reaches_the_pcs()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "ICCup", launcher = "exe", exePath = @"G:\Warcraft 3\Launcher.exe" });
        Assert.Equal(200, status);
        var id = body.GetProperty("game").GetProperty("id").GetGuid();
        Assert.False(body.GetProperty("game").GetProperty("runAsInvoker").GetBoolean());

        // The PC reports the refusal, after the card was saved: the card says on which PC.
        server.Clock.Advance(TimeSpan.FromSeconds(5));
        var agent = await TestAgent.CreateAsync(server);
        var report = new
        {
            sessionId = Guid.NewGuid(), userId = Guid.NewGuid(),
            result = new
            {
                ok = false, startedAt = DateTimeOffset.UtcNow,
                error = new { code = "gameLaunchFailed", message = "Launcher.exe requires administrator rights", details = new { stage = "elevation" } },
            },
            durationMs = 120, launcher = "exe", antiCheat = new { kind = "none", ok = true }, phase = "launch",
        };
        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{id}/launch-report", report), 204);
        var pcName = await Players.ScalarAsync<string>(server, "SELECT name FROM pcs WHERE id = @PcId", new { agent.PcId });
        var card = await CardAsync(owner, id);
        Assert.Equal(pcName, card.GetProperty("elevationFailure").GetProperty("pc").GetString());

        // The flag: on the PCs, and the warning goes.
        (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "ICCup", launcher = "exe", exePath = @"G:\Warcraft 3\Launcher.exe", runAsInvoker = true });
        Assert.Equal(200, status);
        Assert.True(body.GetProperty("game").GetProperty("runAsInvoker").GetBoolean());
        Assert.True((await AgentGamesAsync(agent)).Single(g => g.GetProperty("id").GetGuid() == id).GetProperty("runAsInvoker").GetBoolean());
        card = await CardAsync(owner, id);
        Assert.Equal(JsonValueKind.Null, card.GetProperty("elevationFailure").ValueKind);

        // A save from an older cash desk (no field) keeps it.
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "ICCup", launcher = "exe", exePath = @"G:\Warcraft 3\Launcher.exe" })).Status);
        Assert.True((await CardAsync(owner, id)).GetProperty("runAsInvoker").GetBoolean());
    }

    /// <summary>
    /// A PC that would not give administrator rights to an exe the players can replace: the card carries the PC's reason
    /// until the game starts there.
    /// </summary>
    [Fact]
    public async Task A_refused_start_with_administrator_rights_shows_its_reason_until_the_game_starts()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "ICCup admin", launcher = "exe", exePath = @"G:\Warcraft 3\iCCup Launcher.exe", runAsAdmin = true });
        Assert.Equal(200, status);
        var id = body.GetProperty("game").GetProperty("id").GetGuid();
        server.Clock.Advance(TimeSpan.FromSeconds(5));
        var agent = await TestAgent.CreateAsync(server);
        object Launch(object result) => new
        {
            sessionId = Guid.NewGuid(), userId = Guid.NewGuid(), result, durationMs = 120, launcher = "exe",
            antiCheat = new { kind = "none", ok = true }, phase = "launch",
        };

        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{id}/launch-report", Launch(new
        {
            ok = false, startedAt = DateTimeOffset.UtcNow,
            error = new { code = "gameLaunchFailed", message = "players can replace it: icacls", details = new { stage = "elevation" } },
        })), 204);
        var card = await CardAsync(owner, id);
        Assert.Equal("players can replace it: icacls", card.GetProperty("adminRefusal").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, card.GetProperty("elevationFailure").ValueKind);

        server.Clock.Advance(TimeSpan.FromSeconds(5));
        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{id}/launch-report", Launch(new { ok = true, pid = 4242, startedAt = DateTimeOffset.UtcNow })), 204);
        Assert.Equal(JsonValueKind.Null, (await CardAsync(owner, id)).GetProperty("adminRefusal").ValueKind);
    }

    /// <summary>
    /// D-117: a game whose newest exit came right after its start ("it starts, then an error comes up and it quits") is
    /// flagged on its card with the PC, how long it ran and the exit code; a later normal game clears it, and so does a
    /// save of the card.
    /// </summary>
    [Fact]
    public async Task A_game_that_quits_right_after_its_start_is_flagged_on_its_card()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "GTA V", launcher = "exe", exePath = @"G:\GTA V\PlayGTAV.exe" });
        Assert.Equal(200, status);
        var id = body.GetProperty("game").GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.Null, (await CardAsync(owner, id)).GetProperty("earlyExit").ValueKind);

        server.Clock.Advance(TimeSpan.FromSeconds(5));
        var agent = await TestAgent.CreateAsync(server);
        object Exit(int playedSec, int exitCode, DateTimeOffset startedAt) => new
        {
            sessionId = Guid.NewGuid(), userId = Guid.NewGuid(),
            result = new { ok = true, pid = 4242, startedAt },
            durationMs = 300, launcher = "exe", antiCheat = new { kind = "none", ok = true }, phase = "exit", exitCode, playedSec,
        };

        // 14 s, STATUS_DLL_NOT_FOUND (0xC0000135).
        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{id}/launch-report", Exit(14, unchecked((int)0xC0000135), DateTimeOffset.UtcNow.AddMinutes(-1))), 204);
        var pcName = await Players.ScalarAsync<string>(server, "SELECT name FROM pcs WHERE id = @PcId", new { agent.PcId });
        var early = (await CardAsync(owner, id)).GetProperty("earlyExit");
        Assert.Equal(pcName, early.GetProperty("pc").GetString());
        Assert.Equal(14, early.GetProperty("playedSec").GetInt32());
        Assert.Equal(unchecked((int)0xC0000135), early.GetProperty("exitCode").GetInt32());

        // The next player played for an hour: the flag goes.
        server.Clock.Advance(TimeSpan.FromSeconds(5));
        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{id}/launch-report", Exit(3600, 0, DateTimeOffset.UtcNow.AddMinutes(-61))), 204);
        Assert.Equal(JsonValueKind.Null, (await CardAsync(owner, id)).GetProperty("earlyExit").ValueKind);

        // Early again, exit code unknown (-1): flagged without a code; a save of the card clears it.
        server.Clock.Advance(TimeSpan.FromSeconds(5));
        await Players.ReadAsync(await agent.PostAsync($"/api/v1/games/{id}/launch-report", Exit(3, -1, DateTimeOffset.UtcNow.AddMinutes(-2))), 204);
        early = (await CardAsync(owner, id)).GetProperty("earlyExit");
        Assert.Equal(3, early.GetProperty("playedSec").GetInt32());
        Assert.Equal(JsonValueKind.Null, early.GetProperty("exitCode").ValueKind);
        server.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "GTA V", launcher = "exe", exePath = @"G:\GTA V\PlayGTAV.exe" })).Status);
        Assert.Equal(JsonValueKind.Null, (await CardAsync(owner, id)).GetProperty("earlyExit").ValueKind);
    }

    /// <summary>
    /// D-126: a Warcraft III / iCCup card set up in a way known to end in «Не удалось установить соединение с Battle.net»
    /// carries advice codes for the console; the owner's card is never changed by it, and the recommended card has none.
    /// </summary>
    [Fact]
    public async Task An_iccup_card_known_to_fail_online_carries_advice()
    {
        var owner = await LoginAsync(server, OwnerPin);
        const string launcher = @"G:\Warcraft III\iCCup Launcher.exe";
        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "DotA advice", launcher = "exe", exePath = launcher, runAsInvoker = true });
        Assert.Equal(200, status);
        var card = body.GetProperty("game");
        var id = card.GetProperty("id").GetGuid();
        Assert.Equal([GameAdvice.IccupNotElevated, GameAdvice.IccupNoGameProcess], card.GetProperty("advice").EnumerateArray().Select(x => x.GetString()));
        Assert.True(card.GetProperty("runAsInvoker").GetBoolean());

        // war3.exe itself for DotA: past the launcher.
        (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "DotA advice", launcher = "exe", exePath = @"G:\Warcraft III\war3.exe" });
        Assert.Equal(200, status);
        Assert.Equal([GameAdvice.IccupBypassed], body.GetProperty("game").GetProperty("advice").EnumerateArray().Select(x => x.GetString()));

        // The recommended card: no advice.
        (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "DotA advice", launcher = "exe", exePath = launcher, runAsAdmin = true, gameProcessNames = new[] { "war3.exe" } });
        Assert.Equal(200, status);
        Assert.Empty(body.GetProperty("game").GetProperty("advice").EnumerateArray());
        Assert.Empty((await CardAsync(owner, id)).GetProperty("advice").EnumerateArray());
    }

    [Theory]
    [InlineData("DotA (iCCup)", "exe", @"G:\Warcraft III\iCCup Launcher.exe", true, "war3.exe", "")]
    [InlineData("DotA (iCCup)", "exe", @"G:\Warcraft III\iCCup Launcher.exe", false, "war3.exe", GameAdvice.IccupNotElevated)]
    [InlineData("DotA (iCCup)", "exe", @"G:\Warcraft III\iCCup Launcher.exe", true, "", GameAdvice.IccupNoGameProcess)]
    [InlineData("DotA", "exe", @"G:\Warcraft III\Frozen Throne.exe", false, "", GameAdvice.IccupBypassed)]
    [InlineData("Warcraft III LAN", "exe", @"G:\Warcraft III\war3.exe", false, "", "")]
    [InlineData("Dota 2", "steam", null, false, "", "")]
    [InlineData("Counter-Strike 1.6", "exe", @"G:\CS\cstrike.exe", false, "", "")]
    public void Advice_names_each_known_failing_iccup_setup(string title, string launcher, string? exe, bool admin, string names, string expected)
    {
        IReadOnlyList<string> advice = GameAdvice.For(title, launcher, exe, admin, names.Length == 0 ? [] : names.Split(','));
        Assert.Equal(expected.Length == 0 ? [] : expected.Split(','), advice);
    }

    /// <summary>
    /// «Запускать с правами администратора» and the game's own image names (ICCup → war3.exe) ride the card to the PCs;
    /// the two elevation flags exclude each other; a save without the fields keeps them; a launcher game never runs as
    /// administrator.
    /// </summary>
    [Fact]
    public async Task Run_as_administrator_and_game_process_names_reach_the_pcs()
    {
        var owner = await LoginAsync(server, OwnerPin);
        const string exe = @"G:\Warcraft III\iCCup Launcher.exe";
        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new
        {
            title = "DotA (iCCup) test", launcher = "exe", exePath = exe, runAsAdmin = true, gameProcessNames = new[] { " war3.exe ", "War3", "", "Frozen Throne.exe" },
        });
        Assert.Equal(200, status);
        var card = body.GetProperty("game");
        var id = card.GetProperty("id").GetGuid();
        Assert.True(card.GetProperty("runAsAdmin").GetBoolean());
        Assert.False(card.GetProperty("runAsInvoker").GetBoolean());
        Assert.Equal(["war3.exe", "Frozen Throne.exe"], card.GetProperty("gameProcessNames").EnumerateArray().Select(x => x.GetString()));

        var agent = await TestAgent.CreateAsync(server);
        var seen = (await AgentGamesAsync(agent)).Single(g => g.GetProperty("id").GetGuid() == id);
        Assert.True(seen.GetProperty("runAsAdmin").GetBoolean());
        Assert.Equal(2, seen.GetProperty("gameProcessNames").GetArrayLength());

        // An older cash desk (no fields) keeps both.
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "DotA (iCCup) test", launcher = "exe", exePath = exe })).Status);
        var kept = await CardAsync(owner, id);
        Assert.True(kept.GetProperty("runAsAdmin").GetBoolean());
        Assert.Equal(2, kept.GetProperty("gameProcessNames").GetArrayLength());

        // Turning «without administrator rights» on turns «as administrator» off; an empty list drops the names.
        (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "DotA (iCCup) test", launcher = "exe", exePath = exe, runAsInvoker = true, gameProcessNames = Array.Empty<string>() });
        Assert.Equal(200, status);
        Assert.Equal((true, false, 0), (body.GetProperty("game").GetProperty("runAsInvoker").GetBoolean(), body.GetProperty("game").GetProperty("runAsAdmin").GetBoolean(),
            body.GetProperty("game").GetProperty("gameProcessNames").GetArrayLength()));

        // A launcher game starts no process of its own: the flag does not stick.
        (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "Steam admin test", launcher = "steam", launcherAppId = "10", runAsAdmin = true });
        Assert.Equal(200, status);
        Assert.False(body.GetProperty("game").GetProperty("runAsAdmin").GetBoolean());

        foreach (var (bad, what, reason) in new (object, string, string)[]
        {
            (new { title = "Bad", launcher = "exe", exePath = exe, runAsAdmin = true, runAsInvoker = true }, "runAsAdmin", "conflict"),
            (new { title = "Bad", launcher = "exe", exePath = exe, gameProcessNames = new[] { @"C:\Games\war3.exe" } }, "gameProcessNames", "format"),
            (new { title = "Bad", launcher = "exe", exePath = exe, gameProcessNames = Enumerable.Range(0, 11).Select(i => $"g{i}.exe").ToArray() }, "gameProcessNames", "max"),
        })
        {
            (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, bad);
            var details = body.GetProperty("error").GetProperty("details");
            Assert.Equal((400, what, reason), (status, details.GetProperty("field").GetString(), details.GetProperty("reason").GetString()));
        }
    }

    private async Task<JsonElement> CardAsync(string owner, Guid id) =>
        (await SendRawAsync(HttpMethod.Get, "/games", owner)).Body.GetProperty("items").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == id);

    [Fact]
    public async Task Registry_values_ride_the_card_to_the_pcs()
    {
        var owner = await LoginAsync(server, OwnerPin);
        var (status, body) = await SendRawAsync(HttpMethod.Post, "/games", owner, new
        {
            title = "Reg Game", launcher = "exe", exePath = @"G:\Reg\reg.exe",
            registryValues = new object[]
            {
                new { key = @"HKCU\Software\Valve\Steam", name = "Language", type = "string", value = "russian" },
                new { key = @"Software/Studio/Game/", name = " Fullscreen ", type = "dword", value = 4294967295L },
            },
        });
        Assert.Equal(200, status);
        var id = body.GetProperty("game").GetProperty("id").GetGuid();
        var values = body.GetProperty("game").GetProperty("registryValues").EnumerateArray().ToList();
        Assert.Equal([(@"HKCU\Software\Valve\Steam", "Language", "string", "\"russian\""), (@"HKCU\Software\Studio\Game", "Fullscreen", "dword", "4294967295")],
            values.Select(v => (v.GetProperty("key").GetString(), v.GetProperty("name").GetString(), v.GetProperty("type").GetString(), v.GetProperty("value").GetRawText())));

        var agent = await TestAgent.CreateAsync(server);
        var seen = (await AgentGamesAsync(agent)).Single(g => g.GetProperty("id").GetGuid() == id);
        Assert.Equal(2, seen.GetProperty("registryValues").GetArrayLength());

        // A save without the field (an older cash desk) keeps them; an empty list drops them.
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "Reg Game", launcher = "exe", exePath = @"G:\Reg\reg.exe" })).Status);
        Assert.Equal(2, await Players.ScalarAsync<int>(server, "SELECT jsonb_array_length(data -> 'registryValues') FROM games WHERE id = @id", new { id }));
        (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "Reg Game", launcher = "exe", exePath = @"G:\Reg\reg.exe", registryValues = Array.Empty<object>() });
        Assert.Equal((200, 0), (status, body.GetProperty("game").GetProperty("registryValues").GetArrayLength()));

        foreach (var (bad, reason) in new (object, string)[]
        {
            (new { key = @"HKLM\Software\X", name = "A", type = "dword", value = 1 }, "key"),
            (new { key = @"HKCU\Control Panel\Desktop", name = "A", type = "dword", value = 1 }, "key"),
            (new { key = @"HKCU\Software", name = "A", type = "dword", value = 1 }, "key"),
            (new { key = @"HKCU\Software\Policies\Microsoft", name = "A", type = "dword", value = 1 }, "key"),
            (new { key = @"Software\Microsoft\Windows\CurrentVersion\Policies\System", name = "A", type = "dword", value = 1 }, "key"),
            (new { key = @"Software\..\X", name = "A", type = "dword", value = 1 }, "key"),
            (new { key = @"Software\X", name = " ", type = "dword", value = 1 }, "name"),
            (new { key = @"Software\X", name = "A", type = "dword", value = -1 }, "value"),
            (new { key = @"Software\X", name = "A", type = "dword", value = 4294967296L }, "value"),
            (new { key = @"Software\X", name = "A", type = "dword", value = "1" }, "value"),
            (new { key = @"Software\X", name = "A", type = "string", value = new string('s', 1025) }, "value"),
            (new { key = @"Software\X", name = "A", type = "qword", value = 1 }, "value"),
        })
        {
            (status, body) = await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "Reg Game", launcher = "exe", exePath = @"G:\Reg\reg.exe", registryValues = new[] { bad } });
            Assert.Equal((400, "registryValues", reason), (status, body.GetProperty("error").GetProperty("details").GetProperty("field").GetString(),
                body.GetProperty("error").GetProperty("details").GetProperty("reason").GetString()));
        }

        var many = Enumerable.Range(0, 21).Select(i => new { key = @"Software\X", name = $"V{i}", type = "dword", value = i }).ToArray();
        Assert.Equal(400, (await SendRawAsync(HttpMethod.Put, $"/games/{id}", owner, new { title = "Reg Game", launcher = "exe", exePath = @"G:\Reg\reg.exe", registryValues = many })).Status);
    }

    [Fact]
    public async Task The_seed_leaves_the_club_games_alone()
    {
        var owner = await LoginAsync(server, OwnerPin);
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Put, $"/games/{Cs16}", owner, new { title = "CS 1.6", launcher = "exe", exePath = @"G:\Counter Strike 1.6 PRO\hl.exe" })).Status);
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Delete, $"/games/{Dota}", owner)).Status);
        Assert.Equal(200, (await SendRawAsync(HttpMethod.Patch, $"/games/{Cs2}", owner, new { settingsPaths = new[] { @"%USERPROFILE%\cs2" } })).Status);
        var (_, added) = await SendRawAsync(HttpMethod.Post, "/games", owner, new { title = "Mine", launcher = "exe", exePath = @"C:\Mine\mine.exe" });
        var mine = added.GetProperty("game").GetProperty("id").GetGuid();
        var rust = await Players.ScalarAsync<Guid>(server, "SELECT id FROM games WHERE title = 'Rust'");
        await Players.ExecuteAsync(server, "UPDATE games SET data = data || '{\"description\":\"drift\"}' WHERE id = @rust", new { rust });

        Assert.Equal(1, await CatalogSeed.ApplyAsync(server.Services.GetRequiredService<NpgsqlDataSource>(), server.Settings["Catalog:GamesSeedPath"], server.Clock));

        Assert.Equal(@"CS 1.6|G:\Counter Strike 1.6 PRO\hl.exe", await Players.ScalarAsync<string>(server,
            "SELECT title || '|' || (data ->> 'exePath') FROM games WHERE id = @Cs16", new { Cs16 }));
        Assert.True(await Players.ScalarAsync<bool>(server, "SELECT deleted_at IS NOT NULL FROM games WHERE id = @Dota", new { Dota }));
        Assert.True(await Players.ScalarAsync<bool>(server, "SELECT deleted_at IS NULL FROM games WHERE id = @mine", new { mine }));
        Assert.Equal(@"%USERPROFILE%\cs2", await Players.ScalarAsync<string>(server, "SELECT settings_paths[1] FROM games WHERE id = @Cs2", new { Cs2 }));
        Assert.NotEqual("drift", await Players.ScalarAsync<string>(server, "SELECT data ->> 'description' FROM games WHERE id = @rust", new { rust }));
    }

    private async Task<(int Status, JsonElement Body)> SendRawAsync(HttpMethod method, string path, string token, object? body = null)
    {
        // Beyond the contract, so a client without the response validator.
        using var raw = server.CreateDefaultClient();
        using var response = await raw.SendAsync(Request(method, path, token, body));
        return ((int)response.StatusCode, await Players.ReadAsync(response, (int)response.StatusCode));
    }

    private async Task<List<JsonElement>> AgentGamesAsync(TestAgent agent) =>
        [.. (await Players.ReadAsync(await agent.SendAsync(HttpMethod.Get, "/api/v1/games"), 200)).GetProperty("items").EnumerateArray()];
}
