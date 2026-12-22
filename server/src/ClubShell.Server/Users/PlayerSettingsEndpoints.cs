using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using ClubShell.Contracts.Games;
using ClubShell.Server.Auth;
using ClubShell.Server.Infrastructure;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ClubShell.Server.Users;

/// <summary>
/// A player's own game settings on the club server (D-114; SERVER_API.md §4.4 "Player game settings", beyond the vendored
/// contract). Until 1.0.32 these answered <c>501</c>, so the agent never kept a player's binds, sensitivity or graphics
/// anywhere. The agent packs the game's <c>settingsPaths</c> into a zip and:
/// <list type="bullet">
/// <item><c>POST /users/{userId}/game-settings/{gameId}/upload-target</c> (agent) — a one-time link
/// <c>PUT /api/v1/player-settings/upload/{token}</c> for the zip (10 minutes, at most <c>PlayerSettings:MaxBundleBytes</c>,
/// 8 MB by default);</item>
/// <item><c>PUT /users/{userId}/game-settings/{gameId}</c> (agent) <c>{uploadUrl, sha256, sizeBytes}</c> — keeps the uploaded
/// zip when it matches. The newest capture wins: a zip whose link was issued before the stored one's (a late retry from
/// another PC) is not kept, and the stored bundle is answered. A player keeps at most <c>PlayerSettings:MaxTotalBytes</c>
/// (64 MB) over all games (<c>400 validation sizeBytes quota</c>);</item>
/// <item><c>GET /users/{userId}/game-settings/{gameId}</c> (agent) — <c>204</c> with nothing kept, else the bundle with a
/// 10-minute download link <c>/api/v1/player-settings/download/{token}</c>;</item>
/// <item><c>GET /users/{userId}/game-settings</c> and <c>DELETE …/{gameId}</c> (the player: user token, own id only) — the
/// Profile list and «сбросить».</item>
/// </list>
/// A PC reaches only the settings of a player who has a session on it now or had one in the last
/// <see cref="RecentSession"/> (the upload at a session's end comes after it), never a guest's (<c>403 guest</c>):
/// <c>403 forbidden noSession</c> otherwise. Settings never hold a launcher's sign-in: the agent leaves such files out
/// (<see cref="GameSettingsPaths"/>), whatever the paths say.
/// </summary>
public static class PlayerSettingsEndpoints
{
    /// <summary>How long after a session's end its PC may still save (or read) the player's settings.</summary>
    public static readonly TimeSpan RecentSession = TimeSpan.FromHours(6);

    /// <summary>Lifetime of an upload or download link.</summary>
    public static readonly TimeSpan LinkTtl = TimeSpan.FromMinutes(10);

    private const long DefaultMaxBundleBytes = 8L * 1024 * 1024;
    private const long DefaultMaxTotalBytes = 64L * 1024 * 1024;

    public static void MapPlayerSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var own = app.MapApiGroup("/api/v1/users/{userId:guid}/game-settings").OwnedByPlayer();
        own.MapGet("", ListAsync);
        own.MapDelete("/{gameId:guid}", DeleteAsync);

        var agent = app.MapApiGroup("/api/v1/users/{userId:guid}/game-settings/{gameId:guid}").WithMetadata(new AuthRequirement(AuthMode.Agent));
        agent.MapGet("", GetAsync);
        agent.MapPut("", CommitAsync);
        agent.MapPost("/upload-target", UploadTargetAsync);

        var links = app.MapApiGroup("/api/v1/player-settings").WithMetadata(new AuthRequirement(AuthMode.None));
        links.MapPut("/upload/{token}", UploadAsync);
        links.MapGet("/download/{token}", DownloadAsync);
    }

    public static long MaxBundleBytes(IConfiguration config) => config.GetValue("PlayerSettings:MaxBundleBytes", DefaultMaxBundleBytes);

    public static long MaxTotalBytes(IConfiguration config) => config.GetValue("PlayerSettings:MaxTotalBytes", DefaultMaxTotalBytes);

    private static async Task<IResult> ListAsync(Guid userId, NpgsqlDataSource db)
    {
        await using var c = await db.OpenConnectionAsync();
        var rows = await c.QueryAsync<(Guid GameId, string? Title, long SizeBytes, DateTimeOffset UpdatedAt)>(
            """
            SELECT s.game_id, g.title, s.size_bytes, s.updated_at
            FROM player_game_settings s LEFT JOIN games g ON g.id = s.game_id
            WHERE s.user_id = @userId
            ORDER BY s.updated_at DESC
            """,
            new { userId });
        return TypedResults.Ok(new PlayerSettingsListResponse(
            [.. rows.Select(r => new PlayerSettingsItem(r.GameId, r.Title ?? r.GameId.ToString(), r.SizeBytes, r.UpdatedAt))]));
    }

    private static async Task<IResult> DeleteAsync(Guid userId, Guid gameId, NpgsqlDataSource db)
    {
        await using var c = await db.OpenConnectionAsync();
        var deleted = await c.ExecuteAsync("DELETE FROM player_game_settings WHERE user_id = @userId AND game_id = @gameId", new { userId, gameId });
        return deleted > 0 ? Results.NoContent() : throw ApiException.NotFound("settings");
    }

    private static async Task<IResult> GetAsync(HttpContext context, Guid userId, Guid gameId, NpgsqlDataSource db, TimeProvider clock)
    {
        var pc = context.Features.GetRequiredFeature<AgentContext>().Pc;
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync();
        await RequireAccessAsync(c, pc.Id, userId, now);
        var stored = await c.QuerySingleOrDefaultAsync<(string Sha256, long SizeBytes, DateTimeOffset UpdatedAt)?>(
            "SELECT sha256, size_bytes, updated_at FROM player_game_settings WHERE user_id = @userId AND game_id = @gameId",
            new { userId, gameId });
        if (stored is not { } s)
        {
            return Results.NoContent();
        }

        var url = await IssueLinkAsync(c, context, "download", userId, gameId, pc.Id, now);
        return TypedResults.Ok(new PlayerSettingsBundle(gameId, url, s.Sha256, s.SizeBytes, s.UpdatedAt));
    }

    private static async Task<IResult> UploadTargetAsync(
        HttpContext context, Guid userId, Guid gameId, NpgsqlDataSource db, TimeProvider clock, IConfiguration config)
    {
        var pc = context.Features.GetRequiredFeature<AgentContext>().Pc;
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync();
        await RequireAccessAsync(c, pc.Id, userId, now);
        if (!await c.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM games WHERE id = @gameId AND club_id = @ClubId)", new { gameId, pc.ClubId }))
        {
            throw ApiException.NotFound("game");
        }

        var url = await IssueLinkAsync(c, context, "upload", userId, gameId, pc.Id, now);
        return TypedResults.Ok(new SaveUploadTarget(url, now + LinkTtl, MaxBundleBytes(config)));
    }

    /// <summary>The one-time target of an upload link: keeps the zip until the agent commits it.</summary>
    private static async Task<IResult> UploadAsync(HttpContext context, string token, NpgsqlDataSource db, TimeProvider clock, IConfiguration config)
    {
        // The link is the only credential: an unknown one is refused before a byte of the body is read (D-139).
        var hash = UserTokens.HashOf(token);
        await using (var check = await db.OpenConnectionAsync())
        {
            if (!await check.ExecuteScalarAsync<bool>(
                    "SELECT EXISTS (SELECT 1 FROM player_game_setting_links WHERE token_hash = @hash AND kind = 'upload' AND expires_at > @now)",
                    new { hash, now = clock.GetUtcNow() }))
            {
                throw ApiException.NotFound("uploadTarget");
            }
        }

        var max = MaxBundleBytes(config);
        BodyLimit.Allow(context, max);
        if (context.Request.ContentLength > max)
        {
            throw ApiException.Validation("body", "tooLarge", $"At most {max} bytes");
        }

        using var buffer = new MemoryStream();
        var read = new byte[81920];
        int n;
        while ((n = await context.Request.Body.ReadAsync(read, context.RequestAborted)) > 0)
        {
            if (buffer.Length + n > max)
            {
                throw ApiException.Validation("body", "tooLarge", $"At most {max} bytes");
            }

            buffer.Write(read, 0, n);
        }

        if (buffer.Length == 0)
        {
            throw ApiException.Validation("body", "required");
        }

        await using var c = await db.OpenConnectionAsync();
        var updated = await c.ExecuteAsync(
            "UPDATE player_game_setting_links SET bytes = @bytes WHERE token_hash = @hash AND kind = 'upload' AND expires_at > @now",
            new { hash, bytes = buffer.ToArray(), now = clock.GetUtcNow() });
        return updated > 0 ? Results.NoContent() : throw ApiException.NotFound("uploadTarget");
    }

    private static async Task<IResult> CommitAsync(
        HttpContext context, Guid userId, Guid gameId, [FromBody] JsonElement body, NpgsqlDataSource db, TimeProvider clock, IConfiguration config,
        ILoggerFactory loggers)
    {
        var request = Api.Read<PlayerSettingsCommitRequest>(body, "uploadUrl", "sha256", "sizeBytes");
        var pc = context.Features.GetRequiredFeature<AgentContext>().Pc;
        var now = clock.GetUtcNow();
        var token = request.UploadUrl.TrimEnd('/').Split('/')[^1];
        await using var c = await db.OpenConnectionAsync();
        await RequireAccessAsync(c, pc.Id, userId, now);
        await using var tx = await c.BeginTransactionAsync();
        var link = await c.QuerySingleOrDefaultAsync<(Guid UserId, Guid GameId, Guid PcId, DateTimeOffset CreatedAt, byte[]? Bytes)?>(
            """
            DELETE FROM player_game_setting_links WHERE token_hash = @hash AND kind = 'upload' AND expires_at > @now
            RETURNING user_id, game_id, pc_id, created_at, bytes
            """,
            new { hash = UserTokens.HashOf(token), now },
            tx);

        // The link was issued to this PC for this player and game only: an upload is never committed under someone else.
        if (link is not { } l || l.UserId != userId || l.GameId != gameId || l.PcId != pc.Id || l.Bytes is not { Length: > 0 } bytes)
        {
            throw ApiException.Validation("uploadUrl", "unknown");
        }

        if (bytes.Length != request.SizeBytes || !Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(request.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.Validation("sha256", "mismatch");
        }

        var others = await c.ExecuteScalarAsync<long>(
            "SELECT coalesce(sum(size_bytes), 0) FROM player_game_settings WHERE user_id = @userId AND game_id <> @gameId", new { userId, gameId }, tx);
        if (others + bytes.Length > MaxTotalBytes(config))
        {
            throw ApiException.Validation("sizeBytes", "quota", $"A player keeps at most {MaxTotalBytes(config)} bytes of game settings");
        }

        // Newest capture wins: a retry of an older upload never replaces what a later one stored.
        var kept = await c.ExecuteAsync(
            """
            INSERT INTO player_game_settings (user_id, game_id, bytes, sha256, size_bytes, captured_at, updated_at, pc_id)
            VALUES (@userId, @gameId, @bytes, @sha, @size, @captured, @now, @pcId)
            ON CONFLICT (user_id, game_id) DO UPDATE
                SET bytes = excluded.bytes, sha256 = excluded.sha256, size_bytes = excluded.size_bytes,
                    captured_at = excluded.captured_at, updated_at = excluded.updated_at, pc_id = excluded.pc_id
                WHERE player_game_settings.captured_at <= excluded.captured_at
            """,
            new { userId, gameId, bytes, sha = request.Sha256.ToLowerInvariant(), size = (long)bytes.Length, captured = l.CreatedAt, now, pcId = pc.Id },
            tx);
        if (kept == 0)
        {
            loggers.CreateLogger(typeof(PlayerSettingsEndpoints)).LogInformation(
                "Settings of player {UserId} for game {GameId} from PC {PcId} not kept: a newer capture is stored", userId, gameId, pc.Id);
        }

        var stored = await c.QuerySingleAsync<(string Sha256, long SizeBytes, DateTimeOffset UpdatedAt)>(
            "SELECT sha256, size_bytes, updated_at FROM player_game_settings WHERE user_id = @userId AND game_id = @gameId", new { userId, gameId }, tx);
        var url = await IssueLinkAsync(c, context, "download", userId, gameId, pc.Id, now, tx);
        await tx.CommitAsync();
        return TypedResults.Ok(new PlayerSettingsBundle(gameId, url, stored.Sha256, stored.SizeBytes, stored.UpdatedAt));
    }

    private static async Task<IResult> DownloadAsync(HttpContext context, string token, NpgsqlDataSource db, TimeProvider clock)
    {
        await using var c = await db.OpenConnectionAsync();
        var bytes = await c.QuerySingleOrDefaultAsync<byte[]>(
            """
            SELECT s.bytes FROM player_game_setting_links l
            JOIN player_game_settings s ON s.user_id = l.user_id AND s.game_id = l.game_id
            WHERE l.token_hash = @hash AND l.kind = 'download' AND l.expires_at > @now
            """,
            new { hash = UserTokens.HashOf(token), now = clock.GetUtcNow() })
            ?? throw ApiException.NotFound("settings");
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(bytes, "application/zip");
    }

    /// <summary>
    /// A member's settings, reached from a PC where they have a session now or had one in the last
    /// <see cref="RecentSession"/>: <c>404 user</c>, <c>403 guest</c>, <c>403 noSession</c> otherwise.
    /// </summary>
    private static async Task RequireAccessAsync(NpgsqlConnection c, Guid pcId, Guid userId, DateTimeOffset now)
    {
        var role = await c.QuerySingleOrDefaultAsync<string>("SELECT role FROM users WHERE id = @userId AND deleted_at IS NULL", new { userId })
            ?? throw ApiException.NotFound("user");
        if (role == "guest")
        {
            throw ApiException.Forbidden("guest", "A guest has no account to keep game settings on");
        }

        var recent = await c.ExecuteScalarAsync<bool>(
            """
            SELECT EXISTS (SELECT 1 FROM sessions WHERE pc_id = @pcId AND user_id = @userId
                           AND (state <> 'ended' OR ended_at > @since))
            """,
            new { pcId, userId, since = now - RecentSession });
        if (!recent)
        {
            throw ApiException.Forbidden("noSession", "The player has no recent session on this PC");
        }
    }

    private static async Task<string> IssueLinkAsync(
        NpgsqlConnection c, HttpContext context, string kind, Guid userId, Guid gameId, Guid pcId, DateTimeOffset now, NpgsqlTransaction? tx = null)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        await c.ExecuteAsync(
            """
            DELETE FROM player_game_setting_links WHERE expires_at <= @now;
            INSERT INTO player_game_setting_links (token_hash, kind, user_id, game_id, pc_id, created_at, expires_at)
            VALUES (@hash, @kind, @userId, @gameId, @pcId, @now, @expires);
            """,
            new { hash = UserTokens.HashOf(token), kind, userId, gameId, pcId, now, expires = now + LinkTtl },
            tx);
        return $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/api/v1/player-settings/{kind}/{token}";
    }
}
