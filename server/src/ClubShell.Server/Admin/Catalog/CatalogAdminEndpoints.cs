using System.Text.Json;
using System.Text.RegularExpressions;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Games;
using ClubShell.Contracts.Serialization;
using ClubShell.Server.Auth;
using ClubShell.Server.Games;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Realtime;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ClubShell.Server.Admin;

/// <summary>
/// <c>AdminGame</c>, plus what the console's catalog page reads and edits beyond the contract: <c>settingsPaths</c> (S5),
/// how the game starts (<c>launcherAppId</c>, <c>exePath</c>, <c>args</c>), <c>description</c>, <c>custom</c> — the
/// club's own game (added or changed by the owner), which the seed no longer touches — and <c>videoUrl</c>, the trailer
/// the shell plays behind the game's art, and <c>zones</c>, the zones the game is offered in (empty = every zone);
/// <c>trailer</c> — the club server's copy of it and how far it got (D-97, <see cref="AdminTrailer"/>), null for none;
/// <c>runAsAdmin</c> — «Запускать с правами администратора» of an exe game, and <c>gameProcessNames</c> — the image names
/// of the game's real process a launcher hands over to (ICCup → <c>war3.exe</c>); <c>advice</c> — D-126: codes of a setup
/// known to fail (<see cref="Games.GameAdvice"/>), which the console words and offers to fix.
/// </summary>
public sealed record AdminGame(
    Guid Id, string Title, string? CoverUrl, bool Installed, string Launcher, IReadOnlyList<string> Category, bool Hidden, bool Featured,
    IReadOnlyList<string> SettingsPaths, string? LauncherAppId = null, string? ExePath = null, string? Args = null, string Description = "",
    bool Custom = false, string? VideoUrl = null, IReadOnlyList<string>? Zones = null, IReadOnlyList<GameRegistryValue>? RegistryValues = null,
    bool RunAsInvoker = false, AdminElevationFailure? ElevationFailure = null, AdminTrailer? Trailer = null,
    bool RunAsAdmin = false, IReadOnlyList<string>? GameProcessNames = null, AdminEarlyExit? EarlyExit = null, bool SettingsPathsPreset = false,
    IReadOnlyList<string>? Advice = null, AdminElevationFailure? AdminRefusal = null);

/// <summary>
/// D-117: the game's newest exit on a PC since the card was last saved (14 days at most) came within
/// <see cref="CatalogAdminEndpoints.EarlyExitSec"/> of its start — it "starts, then shows an error and quits", or its
/// launcher handed over to a process the agent does not follow: on which PC, when, after how long and with which exit
/// code (null — unknown), so the owner asks for the error's text and the PC's log. A later normal game clears it.
/// </summary>
public sealed record AdminEarlyExit(string Pc, DateTimeOffset At, int PlayedSec, int? ExitCode);

/// <summary>
/// The newest launch of the game refused for want of administrator rights since the card was last saved (SHELL_CHANGES 96,
/// <c>gameLaunchFailed {stage: elevation}</c> in the PCs' launch reports, 14 days at most): on which PC and when, so the
/// owner turns on «Запускать без прав администратора». For a game with «Запускать с правами администратора» it is
/// <c>adminRefusal</c>: the PC would not give the rights to an exe the players can replace, and <paramref name="Reason"/>
/// is its own text with the commands that close the folder. Gone after the next successful start on that PC.
/// </summary>
public sealed record AdminElevationFailure(string Pc, DateTimeOffset At, string? Reason = null);

public sealed record AdminGameList(IReadOnlyList<AdminGame> Items, IReadOnlyList<Guid> Order);

public sealed record AdminGameResponse(AdminGame Game);

/// <summary>
/// The catalog editor (slice S5): <c>adminGames</c> — every live game of the club, hidden ones too, with the owner's
/// <c>catalog</c> marks and order (which <c>PATCH /admin/club</c> edits); beyond the contract <c>PATCH /admin/games/{id}</c>
/// <c>{settingsPaths}</c> for the owner — where a game keeps a player's own settings (at most 10 non-empty paths of up to
/// 260 characters, trimmed, as the mock; empty = none). Also beyond the contract, the owner's own games: <c>POST</c> adds
/// one, <c>PUT /{id}</c> replaces how it starts and looks, <c>DELETE /{id}</c> removes it (soft; unknown or gone = 200, as
/// tariffs). Every change marks the game <c>origin = 'club'</c>, so the seed of the next start leaves it as the owner left
/// it (<see cref="Games.CatalogSeed"/>), bumps <c>catalog_version</c> and sends <c>refreshConfig {games:true}</c> to the
/// connected PCs (§5.9). <c>PUT /{id}/zones {zones}</c> (owner, SHELL_CHANGES 43) sets the zones the game is offered in —
/// up to 20 zone names of 1 to 32 characters, as a PC's zone; empty = every zone. The seed never writes them, so they do
/// not make a seed game the club's.
/// </summary>
public static partial class CatalogAdminEndpoints
{
    public static readonly string[] Operations = ["adminGames"];

    private const string SteamCdn = "https://cdn.cloudflare.steamstatic.com/steam/apps/";

    /// <summary>Launchers the owner may pick, by their contract names (<see cref="LauncherType"/>).</summary>
    private static readonly Dictionary<string, LauncherType> Launchers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exe"] = LauncherType.Exe, ["steam"] = LauncherType.Steam, ["epic"] = LauncherType.Epic, ["battleNet"] = LauncherType.BattleNet,
        ["riot"] = LauncherType.Riot, ["ea"] = LauncherType.Ea, ["ubisoft"] = LauncherType.Ubisoft,
    };

    public static void MapCatalogAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapApiGroup("/api/v1/admin/games");
        api.MapGet("", ListAsync).WithMetadata(new AuthRequirement(AuthMode.Staff));
        api.MapGet("/settings-presets", () => AdminJson.Ok(new { items = Games.SettingsPresets.All }))
            .WithMetadata(new AuthRequirement(AuthMode.Staff));
        api.MapPost("", AddAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapPut("/{id}", SaveAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapPatch("/{id}", SettingsPathsAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapDelete("/{id}", DeleteAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
        api.MapPut("/{id}/zones", ZonesAsync).WithMetadata(new AuthRequirement(AuthMode.Staff, OwnerOnly: true));
    }

    private static async Task<IResult> ListAsync(HttpContext context, NpgsqlDataSource db, TimeProvider clock)
    {
        // A trailer the worker is fetching shows in the console as it goes (D-97).
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        await using var c = await db.OpenConnectionAsync();
        var catalog = await c.ExecuteScalarAsync<string?>("SELECT (settings -> 'catalog')::text FROM clubs WHERE id = @ClubId", new { staff.ClubId });
        var (order, hidden, featured) = Marks(catalog);
        var elevation = (await c.QueryAsync<(Guid GameId, string Pc, DateTimeOffset At, string? Reason)>(
                """
                SELECT DISTINCT ON (r.game_id) r.game_id, p.name, r.created_at, r.data #>> '{result,error,message}'
                FROM launch_reports r JOIN games g ON g.id = r.game_id JOIN pcs p ON p.id = r.pc_id
                WHERE r.club_id = @ClubId AND r.phase = 'launch' AND r.data #>> '{result,error,details,stage}' = 'elevation'
                  AND r.created_at > g.updated_at AND r.created_at > @since
                  AND NOT EXISTS (
                      SELECT 1 FROM launch_reports later
                      WHERE later.club_id = r.club_id AND later.game_id = r.game_id AND later.pc_id = r.pc_id AND later.phase = 'launch'
                        AND later.created_at > r.created_at AND later.data #>> '{result,ok}' = 'true')
                ORDER BY r.game_id, r.created_at DESC
                """,
                new { staff.ClubId, since = clock.GetUtcNow().AddDays(-14) }))
            .ToDictionary(e => e.GameId, e => new AdminElevationFailure(e.Pc, e.At, e.Reason));
        var early = await EarlyExitsAsync(c, staff.ClubId, clock.GetUtcNow().AddDays(-14));
        var trailers = await TrailerStore.RowsAsync(c, staff.ClubId);
        var items = (await c.QueryAsync<GameRow>(
                $"SELECT {GameRow.Columns} FROM games WHERE club_id = @ClubId AND deleted_at IS NULL", new { staff.ClubId }))
            .Select(g => g.ToWire(hidden.Contains(g.Id), featured.Contains(g.Id), elevation.GetValueOrDefault(g.Id), trailers.GetValueOrDefault(g.Id))
                with { EarlyExit = early.GetValueOrDefault(g.Id) })
            .OrderBy(g => order.IndexOf(g.Id) is var i and >= 0 ? i : int.MaxValue)
            .ThenBy(g => g.Title, StringComparer.Ordinal)
            .ThenBy(g => g.Id)
            .ToList();
        return AdminJson.Ok(new AdminGameList(items, order));
    }

    /// <summary>A game's exit this soon after its start is an early exit (D-117, <see cref="AdminEarlyExit"/>).</summary>
    public const int EarlyExitSec = 120;

    /// <summary>
    /// D-117: per game, its newest exit report since the card was saved and <paramref name="since"/>, when that exit came
    /// within <see cref="EarlyExitSec"/> of the start.
    /// </summary>
    private static async Task<Dictionary<Guid, AdminEarlyExit>> EarlyExitsAsync(NpgsqlConnection c, Guid clubId, DateTimeOffset since)
    {
        var rows = await c.QueryAsync<(Guid GameId, string Pc, DateTimeOffset At, int? PlayedSec, int? ExitCode)>(
            """
            SELECT DISTINCT ON (r.game_id) r.game_id, p.name, r.created_at,
                   CASE WHEN r.data ->> 'playedSec' ~ '^[0-9]{1,9}$' THEN (r.data ->> 'playedSec')::int END,
                   CASE WHEN r.data ->> 'exitCode' ~ '^-?[0-9]{1,10}$' AND (r.data ->> 'exitCode')::bigint BETWEEN -2147483648 AND 2147483647
                        THEN (r.data ->> 'exitCode')::int END
            FROM launch_reports r JOIN games g ON g.id = r.game_id JOIN pcs p ON p.id = r.pc_id
            WHERE r.club_id = @clubId AND r.phase = 'exit' AND r.created_at > g.updated_at AND r.created_at > @since
            ORDER BY r.game_id, r.created_at DESC
            """,
            new { clubId, since });
        return rows
            .Where(r => r.PlayedSec is { } played && played < EarlyExitSec)
            .ToDictionary(r => r.GameId, r => new AdminEarlyExit(r.Pc, r.At, r.PlayedSec!.Value, r.ExitCode is -1 ? null : r.ExitCode));
    }

    /// <summary>A new game of the club; the id is the server's.</summary>
    private static async Task<IResult> AddAsync(
        HttpContext context, [FromBody] JsonElement body, NpgsqlDataSource db, TrailerStore trailers, CommandDispatcher commands, AgentSocketHub hub,
        TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var input = Parse(body);
        IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)> queued;
        GameRow row;
        TrailerRow? trailer;
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();
            var game = input.Apply(new Game(
                Guid.CreateVersion7(now), input.Title, input.Launcher, null, null, null, null, false, [], [], "", null, null, "", 0, 0, null, false,
                AntiCheatKind.None, null, 0));
            row = await c.QuerySingleAsync<GameRow>(
                $"""
                INSERT INTO games (id, club_id, title, data, updated_at, origin)
                VALUES (@Id, @ClubId, @Title, @data::jsonb, @now, 'club')
                RETURNING {GameRow.Columns}
                """,
                new { game.Id, staff.ClubId, game.Title, data = Data(game), now }, tx);
            await Audit.WriteAsync(c, tx, staff, now, "gameAdd", detail: game.Title, meta: new { gameId = game.Id, launcher = Name(game.Launcher) });
            await trailers.SyncAsync(c, tx, staff.ClubId, game.Id, now);
            trailer = await TrailerStore.RowAsync(c, game.Id, tx);
            queued = await ChangedAsync(c, tx, commands, hub, staff, now);
            await tx.CommitAsync();
        }

        await ConfigRefresh.SendAsync(commands, queued);
        return AdminJson.Ok(new AdminGameResponse(row.ToWire(false, false, trailer: trailer)));
    }

    /// <summary>
    /// Replaces how a live game starts and looks (<see cref="GameInput"/>); the rest of the seed's card (tags, popularity,
    /// age rating, anti-cheat…) stays. A seed game becomes the club's.
    /// </summary>
    private static async Task<IResult> SaveAsync(
        HttpContext context, string id, [FromBody] JsonElement body, NpgsqlDataSource db, TrailerStore trailers, CommandDispatcher commands, AgentSocketHub hub,
        TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var input = Parse(body);
        var gameId = Guid.TryParse(id, out var parsed) ? parsed : throw ApiException.NotFound("game");
        IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)> queued;
        GameRow row;
        string? catalog;
        TrailerRow? trailer;
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();
            var data = await c.QuerySingleOrDefaultAsync<string>(
                "SELECT data::text FROM games WHERE id = @gameId AND club_id = @ClubId AND deleted_at IS NULL FOR UPDATE", new { gameId, staff.ClubId }, tx)
                ?? throw ApiException.NotFound("game");
            var game = input.Apply(JsonDefaults.Deserialize<Game>(data)! with { Id = gameId });
            row = await c.QuerySingleAsync<GameRow>(
                $"""
                UPDATE games SET title = @Title, data = @data::jsonb, origin = 'club', updated_at = @now
                WHERE id = @gameId AND club_id = @ClubId
                RETURNING {GameRow.Columns}
                """,
                new { game.Title, data = Data(game), now, gameId, staff.ClubId }, tx);
            await Audit.WriteAsync(c, tx, staff, now, "gameSave", detail: game.Title, meta: new { gameId, launcher = Name(game.Launcher) });
            await trailers.SyncAsync(c, tx, staff.ClubId, gameId, now);
            trailer = await TrailerStore.RowAsync(c, gameId, tx);
            queued = await ChangedAsync(c, tx, commands, hub, staff, now);
            catalog = await c.ExecuteScalarAsync<string?>("SELECT (settings -> 'catalog')::text FROM clubs WHERE id = @ClubId", new { staff.ClubId }, tx);
            await tx.CommitAsync();
        }

        await ConfigRefresh.SendAsync(commands, queued);
        var (_, hidden, featured) = Marks(catalog);
        return AdminJson.Ok(new AdminGameResponse(row.ToWire(hidden.Contains(gameId), featured.Contains(gameId), trailer: trailer)));
    }

    /// <summary>Soft delete (launch reports keep their game); a seed game stays deleted after the next start.</summary>
    private static async Task<IResult> DeleteAsync(
        HttpContext context, string id, NpgsqlDataSource db, CommandDispatcher commands, AgentSocketHub hub, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        if (!Guid.TryParse(id, out var gameId))
        {
            return AdminJson.Ok(AdminJson.OkBody);
        }

        IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)> queued = [];
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();
            var title = await c.QuerySingleOrDefaultAsync<string>(
                """
                UPDATE games SET deleted_at = @now, origin = 'club', updated_at = @now
                WHERE id = @gameId AND club_id = @ClubId AND deleted_at IS NULL
                RETURNING title
                """,
                new { gameId, staff.ClubId, now }, tx);
            if (title is not null)
            {
                await Audit.WriteAsync(c, tx, staff, now, "gameDelete", detail: title, meta: new { gameId });
                queued = await ChangedAsync(c, tx, commands, hub, staff, now);
            }

            await tx.CommitAsync();
        }

        await ConfigRefresh.SendAsync(commands, queued);
        return AdminJson.Ok(AdminJson.OkBody);
    }

    private static async Task<IResult> SettingsPathsAsync(
        HttpContext context, string id, [FromBody] JsonElement body, NpgsqlDataSource db, CommandDispatcher commands, AgentSocketHub hub, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw ApiException.Validation("body", "schema", "JSON object expected");
        }

        // D-114: {resetToPreset: true} forgets the owner's list, so the game takes its preset again (SettingsPresets).
        var reset = body.TryGetProperty("resetToPreset", out var resetRaw) && resetRaw.ValueKind == JsonValueKind.True;
        string[]? paths = null;
        if (!reset)
        {
            if (!body.TryGetProperty("settingsPaths", out var raw) || raw.ValueKind == JsonValueKind.Null)
            {
                throw ApiException.Validation("settingsPaths", "required");
            }

            if (raw.ValueKind != JsonValueKind.Array)
            {
                throw ApiException.Validation("settingsPaths", "format");
            }

            paths = [.. raw.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!.Trim())
                .Where(p => p.Length is > 0 and <= 260).Take(10)];

            // Players share the PCs: a launcher's sign-in must never travel with the settings (D-114).
            if (paths.FirstOrDefault(GameSettingsPaths.HoldsCredentials) is { } credentials)
            {
                throw new ApiException(StatusCodes.Status400BadRequest, Contracts.Errors.ErrorCode.Validation, "This path holds a launcher's sign-in",
                    new { field = "settingsPaths", reason = "credentials", path = credentials });
            }

            if (paths.FirstOrDefault(GameSettingsPaths.IsBareAnchor) is { } broad)
            {
                throw new ApiException(StatusCodes.Status400BadRequest, Contracts.Errors.ErrorCode.Validation, "A whole profile or game folder is not one game's settings",
                    new { field = "settingsPaths", reason = "tooBroad", path = broad });
            }
        }

        var gameId = Guid.TryParse(id, out var parsed) ? parsed : throw ApiException.NotFound("game");
        IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)> queued;
        (string Title, string? Launcher, string? AppId) game;
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();

            // An empty list is the owner's «не переносить» (kept as '{}'); NULL is "never set": the preset applies.
            game = await c.QuerySingleOrDefaultAsync<(string, string?, string?)?>(
                """
                UPDATE games SET settings_paths = @paths, origin = 'club', updated_at = @now
                WHERE id = @gameId AND club_id = @ClubId AND deleted_at IS NULL
                RETURNING title, data ->> 'launcher', data ->> 'launcherAppId'
                """,
                new { gameId, staff.ClubId, paths, now }, tx)
                ?? throw ApiException.NotFound("game");
            await Audit.WriteAsync(c, tx, staff, now, "gameSettingsPaths", detail: game.Title, meta: new { gameId, paths = paths?.Length, preset = reset });
            queued = await ChangedAsync(c, tx, commands, hub, staff, now);
            await tx.CommitAsync();
        }

        await ConfigRefresh.SendAsync(commands, queued);
        if (reset)
        {
            var effective = Games.SettingsPresets.Effective(null, game.Launcher ?? "exe", game.AppId);
            return AdminJson.Ok(new { settingsPaths = effective.Paths, settingsPathsPreset = effective.FromPreset });
        }

        return AdminJson.Ok(new { settingsPaths = paths });
    }

    private static async Task<IResult> ZonesAsync(
        HttpContext context, string id, [FromBody] JsonElement body, NpgsqlDataSource db, CommandDispatcher commands, AgentSocketHub hub, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw ApiException.Validation("body", "schema", "JSON object expected");
        }

        if (!body.TryGetProperty("zones", out var raw) || raw.ValueKind == JsonValueKind.Null)
        {
            throw ApiException.Validation("zones", "required");
        }

        if (raw.ValueKind != JsonValueKind.Array || raw.EnumerateArray().Any(z => z.ValueKind != JsonValueKind.String))
        {
            throw ApiException.Validation("zones", "format");
        }

        string[] zones = [.. raw.EnumerateArray().Select(z => z.GetString()!.Trim()).Distinct(StringComparer.Ordinal)];
        if (zones.Any(z => z.Length is 0 or > 32))
        {
            throw ApiException.Validation("zones", "format");
        }

        if (zones.Length > 20)
        {
            throw ApiException.Validation("zones", "max");
        }

        var gameId = Guid.TryParse(id, out var parsed) ? parsed : throw ApiException.NotFound("game");
        IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)> queued;
        await using (var c = await db.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            var now = clock.GetUtcNow();
            var title = await c.QuerySingleOrDefaultAsync<string>(
                """
                UPDATE games SET zones = @stored, updated_at = @now
                WHERE id = @gameId AND club_id = @ClubId AND deleted_at IS NULL
                RETURNING title
                """,
                new { gameId, staff.ClubId, stored = zones.Length > 0 ? zones : null, now }, tx)
                ?? throw ApiException.NotFound("game");
            await Audit.WriteAsync(c, tx, staff, now, "gameZones", detail: title, meta: new { gameId, zones });
            queued = await ChangedAsync(c, tx, commands, hub, staff, now);
            await tx.CommitAsync();
        }

        await ConfigRefresh.SendAsync(commands, queued);
        return AdminJson.Ok(new { zones });
    }

    /// <summary>A catalog change: <c>catalog_version</c> moves (heartbeat, ETag) and the connected PCs reload the games.</summary>
    private static async Task<IReadOnlyList<(Guid PcId, ServerCommandEnvelope Command)>> ChangedAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, CommandDispatcher commands, AgentSocketHub hub, StaffContext staff, DateTimeOffset now)
    {
        await c.ExecuteAsync("UPDATE clubs SET catalog_version = catalog_version + 1, updated_at = @now WHERE id = @ClubId", new { staff.ClubId, now }, tx);
        return await ConfigRefresh.QueueAsync(c, tx, commands, hub, staff.ClubId, new RefreshConfigCommand(Games: true), staff.StaffId);
    }

    /// <summary>The stored card: the agent's local fields and <c>settingsPaths</c> (a column) never go into <c>data</c>.</summary>
    private static string Data(Game game) =>
        ServerJson.Jsonb(JsonDefaults.Serialize(game with { Installed = false, InstallPath = null, LastPlayedAt = null, SettingsPaths = null, VideoSourceUrl = null }));

    private static string Name(LauncherType launcher) => Launchers.First(l => l.Value == launcher).Key;

    /// <summary>
    /// The owner's game card: <c>title</c> (up to 100) and <c>launcher</c> are required. An <c>exe</c> game needs the full
    /// path of its <c>.exe</c> on the PCs (<c>C:\…</c> or <c>\\server\…</c>, quotes around it dropped); any other launcher needs its
    /// <c>launcherAppId</c> (Steam: the number from the store link) and runs no exe of its own. <c>coverUrl</c> is an
    /// http(s) link; without one a Steam game gets its store cover. <c>videoUrl</c>, the trailer, is an https link to the
    /// file itself (<c>.mp4</c>/<c>.webm</c>), which the club server downloads once and the PCs play from it (D-97);
    /// without one the server looks for one in the Steam store, unless the game has an uploaded one. <c>category</c>: up to 5 keys as the shell knows them (<c>shooter</c>, <c>moba</c>,
    /// …). Empty texts count as absent.
    /// </summary>
    private static GameInput Parse(JsonElement body)
    {
        var r = Api.Read<GameInputBody>(body, "title", "launcher");
        var title = AdminInput.Text(r.Title?.Trim(), "title", 100);
        var launcher = Launchers.TryGetValue(r.Launcher!.Trim(), out var known) ? known : throw ApiException.Validation("launcher", "enum");
        string? exePath = null, appId = null;
        if (launcher == LauncherType.Exe)
        {
            // Explorer's "Copy as path" wraps the path in quotes.
            exePath = AdminInput.Text(Blank(r.ExePath?.Trim().Trim('"')), "exePath", 260);
            if (!ExePath().IsMatch(exePath))
            {
                throw ApiException.Validation("exePath", "format");
            }
        }
        else
        {
            appId = AdminInput.Text(Blank(r.LauncherAppId), "launcherAppId", 100);
            if (launcher == LauncherType.Steam && !SteamAppId().IsMatch(appId))
            {
                throw ApiException.Validation("launcherAppId", "format");
            }
        }

        var cover = AdminInput.OptionalText(Blank(r.CoverUrl), "coverUrl", 2000);
        if (cover is not null && !(Uri.TryCreate(cover, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
        {
            throw ApiException.Validation("coverUrl", "format");
        }

        var video = AdminInput.OptionalText(Blank(r.VideoUrl), "videoUrl", 2000);
        if (video is not null && !(Uri.TryCreate(video, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps))
        {
            throw ApiException.Validation("videoUrl", "format");
        }

        var category = (r.Category ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (category.Count > 5)
        {
            throw ApiException.Validation("category", "max");
        }

        if (category.Any(x => !CategoryKey().IsMatch(x)))
        {
            throw ApiException.Validation("category", "format");
        }

        // Administrator rights or none: both at once is a contradiction, not a choice. Only an exe game starts its own process.
        if (r.RunAsAdmin == true && r.RunAsInvoker == true)
        {
            throw ApiException.Validation("runAsAdmin", "conflict");
        }

        bool exe = launcher == LauncherType.Exe;
        return new GameInput(
            title, launcher, appId, exePath, AdminInput.OptionalText(Blank(r.Args), "args", 500), cover, category,
            AdminInput.OptionalText(Blank(r.Description), "description", 1000) ?? "", video, RegistryValues(r.RegistryValues), r.RunAsInvoker,
            exe ? r.RunAsAdmin : false, ProcessNames(r.GameProcessNames));
    }

    /// <summary>
    /// <c>gameProcessNames</c> of a card: at most 10 image names (<c>war3.exe</c>, <c>.exe</c> added when left out), no
    /// path, each up to 64 characters. Absent = keep the game's; empty = none.
    /// </summary>
    private static List<string>? ProcessNames(string?[]? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var names = new List<string>();
        foreach (var item in raw)
        {
            var name = (item ?? "").Trim().Trim('"').Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name += ".exe";
            }

            if (name.Length > 64 || !ImageName().IsMatch(name))
            {
                throw ApiException.Validation("gameProcessNames", "format");
            }

            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        return names.Count > 10 ? throw ApiException.Validation("gameProcessNames", "max") : names;
    }

    /// <summary>Policy keys the kiosk lockdown writes: never a game's to change.</summary>
    private static readonly string[] PolicyKeys = [@"Software\Policies", @"Software\Microsoft\Windows\CurrentVersion\Policies"];

    /// <summary>
    /// <c>registryValues</c> of a card (SHELL_CHANGES 82): at most 20, each a key under <c>HKCU\Software</c> (not the
    /// policy keys) of up to 255 characters, a name of 1–255, <c>dword</c> with a number 0..4294967295 or <c>string</c> with
    /// up to 1024 characters. Absent = keep the game's; empty = none.
    /// </summary>
    private static List<GameRegistryValue>? RegistryValues(RegistryValueBody?[]? raw)
    {
        if (raw is null)
        {
            return null;
        }

        if (raw.Length > 20)
        {
            throw ApiException.Validation("registryValues", "max");
        }

        var values = new List<GameRegistryValue>(raw.Length);
        foreach (var v in raw)
        {
            string key = (v?.Key ?? "").Trim().Replace('/', '\\').Trim('\\');
            foreach (var prefix in new[] { @"HKCU\", @"HKEY_CURRENT_USER\" })
            {
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    key = key[prefix.Length..].TrimStart('\\');
                }
            }

            string[] parts = key.Split('\\');
            if (key.Length > 255 || parts.Length < 2 || !parts[0].Equals("Software", StringComparison.OrdinalIgnoreCase)
                || parts.Any(p => p.Length == 0 || p is "." or "..")
                || PolicyKeys.Any(p => key.Equals(p, StringComparison.OrdinalIgnoreCase) || key.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                throw ApiException.Validation("registryValues", "key");
            }

            string name = (v!.Name ?? "").Trim();
            if (name.Length is 0 or > 255)
            {
                throw ApiException.Validation("registryValues", "name");
            }

            var value = v.Value;
            switch (v.Type)
            {
                case "dword" when value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out _):
                    break;
                case "string" when value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 1024:
                    break;
                default:
                    throw ApiException.Validation("registryValues", "value");
            }

            values.Add(new GameRegistryValue(@"HKCU\" + key, name, v.Type!, value.Clone()));
        }

        return values;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static (List<Guid> Order, HashSet<Guid> Hidden, HashSet<Guid> Featured) Marks(string? catalog)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(catalog) ? "{}" : catalog);
        List<Guid> Ids(string name) =>
            doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? [.. list.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String && Guid.TryParse(x.GetString(), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty)]
                : [];
        return (Ids("order"), [.. Ids("hidden")], [.. Ids("featured")]);
    }

    /// <summary>A full Windows path to an <c>.exe</c>: a drive (<c>G:\</c>) or a share (<c>\\nas\games\</c>).</summary>
    [GeneratedRegex(@"^(?:[A-Za-z]:\\|\\\\[^\\/:*?""<>|]+\\[^\\/:*?""<>|]+\\)[^/:*?""<>|]*\.exe$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ExePath();

    [GeneratedRegex("^[0-9]{1,10}$", RegexOptions.CultureInvariant)]
    private static partial Regex SteamAppId();

    /// <summary>An image file name, no path: <c>war3.exe</c>, <c>Warcraft III.exe</c>.</summary>
    [GeneratedRegex(@"^[^\\/:*?""<>|]+\.exe$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ImageName();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex CategoryKey();

    /// <summary>The request body as sent; <see cref="Parse"/> checks it.</summary>
    private sealed record GameInputBody(
        string? Title, string? Launcher, string? LauncherAppId, string? ExePath, string? Args, string? CoverUrl, string?[]? Category, string? Description,
        string? VideoUrl, RegistryValueBody?[]? RegistryValues = null, bool? RunAsInvoker = null, bool? RunAsAdmin = null, string?[]? GameProcessNames = null);

    private sealed record RegistryValueBody(string? Key, string? Name, string? Type, JsonElement Value);

    private sealed record GameInput(
        string Title, LauncherType Launcher, string? LauncherAppId, string? ExePath, string? Args, string? CoverUrl, List<string> Category, string Description,
        string? VideoUrl, List<GameRegistryValue>? RegistryValues, bool? RunAsInvoker = null, bool? RunAsAdmin = null, List<string>? GameProcessNames = null)
    {
        /// <summary>
        /// <paramref name="game"/> started and shown as this input says. A Steam game without a cover gets its store art; a
        /// Steam game's wide art follows its app id, another launcher keeps it only while its launcher and id stay the same.
        /// </summary>
        public Game Apply(Game game)
        {
            var steam = Launcher == LauncherType.Steam;
            var same = game.Launcher == Launcher && string.Equals(game.LauncherAppId, LauncherAppId, StringComparison.Ordinal);
            return game with
            {
                Title = Title,
                Launcher = Launcher,
                LauncherAppId = LauncherAppId,
                ExePath = ExePath,
                Args = Args,
                CoverUrl = CoverUrl ?? (steam ? $"{SteamCdn}{LauncherAppId}/library_600x900.jpg" : ""),
                HeroUrl = steam ? $"{SteamCdn}{LauncherAppId}/library_hero.jpg" : same ? game.HeroUrl : null,
                VideoUrl = VideoUrl,
                Category = Category,
                Description = Description,
                RegistryValues = RegistryValues ?? game.RegistryValues,
                // One flag turned on by a cash desk that knows only it turns the other off.
                RunAsInvoker = RunAsInvoker ?? (RunAsAdmin == true ? false : game.RunAsInvoker),
                RunAsAdmin = Launcher != LauncherType.Exe ? null : RunAsAdmin ?? (RunAsInvoker == true ? false : game.RunAsAdmin),
                GameProcessNames = GameProcessNames ?? game.GameProcessNames,
            };
        }
    }

    /// <summary>A <c>games</c> row (properties: Dapper hands <c>text[]</c> to a constructor as <see cref="Array"/>).</summary>
    private sealed class GameRow
    {
        public const string Columns = "id, title, data::text AS data, settings_paths, origin, zones";

        public Guid Id { get; init; }

        public string Title { get; init; } = "";

        public string Data { get; init; } = "{}";

        public string[]? SettingsPaths { get; init; }

        public string Origin { get; init; } = "seed";

        public string[]? Zones { get; init; }

        public AdminGame ToWire(bool hidden, bool featured, AdminElevationFailure? elevation = null, TrailerRow? trailer = null)
        {
            using var doc = JsonDocument.Parse(Data);
            var data = doc.RootElement;
            string? Text(string name) =>
                data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

            // D-114: what the PCs carry — the owner's list, or the preset of a game the owner never set one for.
            var effective = Games.SettingsPresets.Effective(SettingsPaths, Text("launcher") ?? "exe", Text("launcherAppId"));
            List<string> processNames = data.TryGetProperty("gameProcessNames", out var names) && names.ValueKind == JsonValueKind.Array
                ? [.. names.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
                : [];
            return new AdminGame(
                Id, Title, Text("coverUrl"),
                data.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.True,
                Text("launcher") ?? "exe",
                data.TryGetProperty("category", out var category) && category.ValueKind == JsonValueKind.Array
                    ? [.. category.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
                    : [],
                hidden, featured, effective.Paths, Text("launcherAppId"), Text("exePath"), Text("args"), Text("description") ?? "", Origin == "club",
                Text("videoUrl"), Zones ?? [],
                data.TryGetProperty("registryValues", out var values) && values.ValueKind == JsonValueKind.Array
                    ? [.. values.EnumerateArray().Select(v => JsonDefaults.Deserialize<GameRegistryValue>(v.GetRawText())!)]
                    : [],
                Flag(data, "runAsInvoker"),
                Flag(data, "runAsInvoker") || Flag(data, "runAsAdmin") ? null : elevation,
                TrailerStore.Wire(trailer),
                Flag(data, "runAsAdmin"),
                processNames,
                SettingsPathsPreset: effective.FromPreset,
                Advice: Games.GameAdvice.For(Title, Text("launcher") ?? "exe", Text("exePath"), Flag(data, "runAsAdmin"), processNames),
                AdminRefusal: Flag(data, "runAsAdmin") ? elevation : null);
        }

        private static bool Flag(JsonElement data, string name) => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }
}
