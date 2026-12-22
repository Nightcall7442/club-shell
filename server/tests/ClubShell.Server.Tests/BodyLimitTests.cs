using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

public sealed class BodyLimitServerFixture : KestrelServerFixture
{
    public BodyLimitServerFixture()
    {
        Settings["Updates:PublishToken"] = UpdateServerFixture.PublishToken;
        Settings["Updates:StoragePath"] = Path.Combine(DataDir, "updates");
        Settings["Trailers:StoragePath"] = Path.Combine(DataDir, "trailers");
    }
}

/// <summary>
/// D-139, on Kestrel (the in-memory server has no body limit): JSON routes stop at 4 MB, the file routes take their own sizes
/// (also chunked, where no Content-Length tells), and a player-settings upload is refused by its link before the body.
/// </summary>
public sealed class BodyLimitTests(BodyLimitServerFixture server) : IClassFixture<BodyLimitServerFixture>
{
    private const int Mb = 1024 * 1024;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task A_json_route_stops_at_four_megabytes()
    {
        Assert.StartsWith("HTTP/1.1 413", await StatusWithoutBodyAsync("POST /api/v1/admin/login", "application/json", 5 * Mb));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_routes_take_their_own_sizes(bool chunked)
    {
        var owner = await LoginAsync(server, OwnerPin);
        await Players.ReadAsync(await SendAsync(HttpMethod.Post, "/api/v1/admin/media?kind=logo", owner, File(Png, (5 * Mb) - 10), "image/png", chunked), 201);
        Assert.Equal(400, (int)(await SendAsync(HttpMethod.Post, "/api/v1/admin/media?kind=logo", owner, File(Png, (5 * Mb) + 10), "image/png", chunked)).StatusCode);

        var game = await Players.ScalarAsync<Guid>(server,
            "INSERT INTO games (id, club_id, title, data, updated_at) SELECT gen_random_uuid(), id, 'Limit', '{}', now() FROM clubs RETURNING id");
        byte[] mp4 = [0, 0, 0, 0x18, .. "ftypisom"u8, 0, 0, 2, 0];
        await Players.ReadAsync(await SendAsync(HttpMethod.Post, $"/api/v1/admin/games/{game}/trailer", owner, File(mp4, 6 * Mb), "video/mp4", chunked), 201);

        using var put = await SendAsync(HttpMethod.Put, $"/stable/9.0.{(chunked ? 1 : 0)}/a.msi", UpdateServerFixture.PublishToken, File([], 40 * Mb), "application/octet-stream", chunked);
        Assert.Equal(201, (int)put.StatusCode);

        var token = Guid.NewGuid().ToString("N");
        await Players.ExecuteAsync(server,
            """
            INSERT INTO player_game_setting_links (token_hash, kind, user_id, game_id, pc_id, created_at, expires_at)
            VALUES (@hash, 'upload', gen_random_uuid(), @game, gen_random_uuid(), @now, @now + interval '10 minutes')
            """,
            new { hash = ClubShell.Server.Auth.UserTokens.HashOf(token), game, now = server.Clock.GetUtcNow() });
        var upload = $"/api/v1/player-settings/upload/{token}";
        Assert.Equal(204, (int)(await SendAsync(HttpMethod.Put, upload, null, File([], 8 * Mb), "application/zip", chunked)).StatusCode);
        Assert.Equal(400, (int)(await SendAsync(HttpMethod.Put, upload, null, File([], (8 * Mb) + 1), "application/zip", chunked)).StatusCode);
    }

    [Fact]
    public async Task An_unknown_upload_link_is_refused_before_the_body()
    {
        Assert.StartsWith("HTTP/1.1 404", await StatusWithoutBodyAsync("PUT /api/v1/player-settings/upload/unknown", "application/zip", 1_000_000));
    }

    /// <summary>The status line answered to the headers alone: the body they announce never comes.</summary>
    private async Task<string?> StatusWithoutBodyAsync(string request, string type, int length)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(server.BaseAddress.Host, server.BaseAddress.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{request} HTTP/1.1\r\nHost: localhost\r\nContent-Type: {type}\r\nContent-Length: {length}\r\n\r\n"));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4));
    }

    private static byte[] File(byte[] head, int size)
    {
        var bytes = new byte[size];
        head.CopyTo(bytes, 0);
        return bytes;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? bearer, byte[] body, string type, bool chunked)
    {
        var request = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        request.Headers.TransferEncodingChunked = chunked;
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var http = server.CreateDefaultClient();
        return await http.SendAsync(request);
    }
}
