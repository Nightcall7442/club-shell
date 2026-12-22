using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using ClubShell.Contracts.Commands;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Wallet;
using ClubShell.Core.Abstractions;
using ClubShell.Core.Configuration;
using ClubShell.Core.Http;
using ClubShell.Core.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace ClubShell.Core.Tests;

/// <summary>
/// <see cref="ServerClient"/> against a capturing <see cref="HttpMessageHandler"/>: request signing (SERVER_API.md §2.2),
/// error envelopes (§3), single-flight token refresh, clock-skew correction, <c>204</c>/<c>304</c> handling,
/// idempotency keys, route formatting, the retry classifier and the re-registration proof (D-78).
/// </summary>
public sealed class ServerClientTests : IDisposable
{
    private const string BaseUrl = "https://club.test/api/v1";
    private const string PcText = "7d2f1c3a-1111-4222-8333-444455556666";
    private const string PcPath = "/api/v1/pcs/" + PcText;

    private static readonly Guid PcId = Guid.Parse(PcText);
    private static readonly Guid UserId = Guid.Parse("3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b");
    private static readonly Guid TariffId = Guid.Parse("b1a5b6b4-3f6e-4b7f-8c26-1d0e2e5c9a10");
    private static readonly Guid SessionId = Guid.Parse("9c1e0000-0000-4000-8000-000000000001");
    private static readonly Guid IdempotencyKey = Guid.Parse("0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d");
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly string[] HardwareComponents = { "board:X1", "cpu:Y2" };

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "clubshell-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 9, 21, 10, 15, 30, TimeSpan.Zero));
    private readonly FakeHttpHandler _handler = new();
    private readonly AgentSettings _settings = new() { Server = { BaseUrl = BaseUrl } };
    private readonly TokenStore _tokens;
    private readonly IOptionsMonitor<AgentSettings> _options = Substitute.For<IOptionsMonitor<AgentSettings>>();
    private readonly ServerClient _client;

    public ServerClientTests()
    {
        _tokens = new TokenStore(Path.Combine(_tempDir, "agent.tokens"), new NullTokenProtector(), _clock);
        _options.CurrentValue.Returns(_settings);

        // No resilience pipeline here (one attempt per call); the signing handler is the one the real client has.
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(RetryPolicy.HttpClientName).Returns(new HttpClient(new RequestSigningHandler { InnerHandler = _handler }));
        _client = NewClient(factory);
    }

    public static TheoryData<string, string> Routes => new()
    {
        { Endpoints.AgentsRegister, "agents/register" },
        { Endpoints.AgentsRefresh, "agents/refresh" },
        { Endpoints.Pcs, "pcs" },
        { Endpoints.AuthLogin, "auth/login" },
        { Endpoints.AuthQrStart, "auth/qr/start" },
        { Endpoints.AuthGuest, "auth/guest" },
        { Endpoints.AuthLogout, "auth/logout" },
        { Endpoints.Sessions, "sessions" },
        { Endpoints.SessionsCurrent, "sessions/current" },
        { Endpoints.SessionsQuote, "sessions/quote" },
        { Endpoints.UserPinVerify(UserId), "users/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/pin/verify" },
        { Endpoints.Games, "games" },
        { Endpoints.Apps, "apps" },
        { Endpoints.Tariffs, "tariffs" },
        { Endpoints.ShopProducts, "shop/products" },
        { Endpoints.ShopOrders, "shop/orders" },
        { Endpoints.BookingSeats, "booking/seats" },
        { Endpoints.BookingReserve, "booking/reserve" },
        { Endpoints.Tournaments, "tournaments" },
        { Endpoints.SupportCallAdmin, "support/call-admin" },
        { Endpoints.AnticheatReport, "anticheat/report" },
        { Endpoints.AgentHeartbeat(PcId), "agents/" + PcText + "/heartbeat" },
        { Endpoints.AgentTelemetry(PcId), "agents/" + PcText + "/telemetry" },
        { Endpoints.AgentConfig(PcId), "agents/" + PcText + "/config" },
        { Endpoints.AgentPolicies(PcId), "agents/" + PcText + "/policies" },
        { Endpoints.AgentCommands(PcId), "agents/" + PcText + "/commands" },
        { Endpoints.AgentCommandAck(PcId, IdempotencyKey), "agents/" + PcText + "/commands/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d/ack" },
        { Endpoints.AgentStaffVerify(PcId), "agents/" + PcText + "/staff/verify" },
        { Endpoints.Pc(PcId), "pcs/" + PcText },
        { Endpoints.AuthQr("tok/en"), "auth/qr/tok%2Fen" },
        { Endpoints.User(UserId), "users/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b" },
        { Endpoints.UserStats(UserId), "users/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/stats" },
        { Endpoints.UserAchievements(UserId), "users/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/achievements" },
        { Endpoints.UserLoyalty(UserId), "users/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/loyalty" },
        { Endpoints.SessionHandoff(SessionId), "sessions/9c1e0000-0000-4000-8000-000000000001/handoff" },
        { Endpoints.SessionPause(SessionId), "sessions/9c1e0000-0000-4000-8000-000000000001/pause" },
        { Endpoints.SessionResume(SessionId), "sessions/9c1e0000-0000-4000-8000-000000000001/resume" },
        { Endpoints.SessionEnd(SessionId), "sessions/9c1e0000-0000-4000-8000-000000000001/end" },
        { Endpoints.SessionExtend(SessionId), "sessions/9c1e0000-0000-4000-8000-000000000001/extend" },
        { Endpoints.SessionEvents(SessionId), "sessions/9c1e0000-0000-4000-8000-000000000001/events" },
        { Endpoints.Game(TariffId), "games/b1a5b6b4-3f6e-4b7f-8c26-1d0e2e5c9a10" },
        { Endpoints.GameAccountLease(TariffId), "games/b1a5b6b4-3f6e-4b7f-8c26-1d0e2e5c9a10/accounts/lease" },
        { Endpoints.GameAccountLeaseRelease(TariffId, IdempotencyKey), "games/b1a5b6b4-3f6e-4b7f-8c26-1d0e2e5c9a10/accounts/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d/release" },
        { Endpoints.GameAccountSaveUpload(TariffId, IdempotencyKey), "games/b1a5b6b4-3f6e-4b7f-8c26-1d0e2e5c9a10/accounts/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d/save-upload" },
        { Endpoints.GameLaunchReport(TariffId), "games/b1a5b6b4-3f6e-4b7f-8c26-1d0e2e5c9a10/launch-report" },
        { Endpoints.WalletBalance(UserId), "wallet/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/balance" },
        { Endpoints.WalletTransactions(UserId), "wallet/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/transactions" },
        { Endpoints.WalletTopupIntent(UserId), "wallet/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/topup-intent" },
        { Endpoints.WalletTopupIntentStatus(UserId, IdempotencyKey), "wallet/3f9a1d2e-6c4b-4f5a-9a1b-2c3d4e5f6a7b/topup-intent/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d" },
        { Endpoints.ShopOrder(IdempotencyKey), "shop/orders/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d" },
        { Endpoints.ShopOrderCancel(IdempotencyKey), "shop/orders/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d/cancel" },
        { Endpoints.ChatMessages("club"), "chat/club/messages" },
        { Endpoints.ChatMessages("zone:VIP room"), "chat/zone%3AVIP%20room/messages" },
        { Endpoints.ChatRead("pc:" + PcText), "chat/pc%3A" + PcText + "/read" },
        { Endpoints.Booking(IdempotencyKey), "booking/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d" },
        { Endpoints.TournamentJoin(IdempotencyKey), "tournaments/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d/join" },
        { Endpoints.TournamentLeaderboard(IdempotencyKey), "tournaments/0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d/leaderboard" },
        { Endpoints.UpdateManifest(UpdateChannel.Stable), "updates/stable/manifest" },
        { Endpoints.UpdateManifest(UpdateChannel.Beta), "updates/beta/manifest" },
    };

    private long UnixNow => _clock.UtcNow.ToUnixTimeSeconds();

    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
        _tokens.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    #region Signing

    [Fact]
    public async Task Get_request_carries_bearer_token_timestamp_and_hmac_signature()
    {
        await RegisterAsync();
        _client.AcceptLanguage = "ru";
        _client.ShellVersion = "1.4.2";
        _handler.Responder = _ => Ok(SamplePc());

        var pc = await _client.GetPcAsync(PcId, CancellationToken.None);

        pc.Id.Should().Be(PcId);
        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.Uri.Should().Be(new Uri("https://club.test" + PcPath));
        request.Body.Should().BeNull();
        request.Header("Authorization").Should().Be("Bearer access-1");
        request.Header(Signing.TimestampHeader).Should().Be(Unix(UnixNow));
        request.Header(Signing.SignatureHeader).Should().Be(Signing.Sign(Secret, UnixNow, "GET", PcPath, Signing.EmptyBodySha256));
        request.Header("X-Trace-Id").Should().NotBeNullOrEmpty();
        request.Header("X-Agent-Version").Should().Be(_client.AgentVersion);
        request.Header("X-Shell-Version").Should().Be("1.4.2");
        request.Header("Accept-Language").Should().Be("ru");
        request.Header("User-Agent").Should().StartWith("ClubShellAgent/");
        request.Header("X-User-Token").Should().BeNull("agent-scoped calls never carry the user token");
        request.Header(RetryPolicy.IdempotencyKeyHeader).Should().BeNull();
    }

    [Fact]
    public async Task Post_body_hash_is_signed_and_the_server_time_offset_is_learned()
    {
        await RegisterAsync();
        var serverTime = _clock.UtcNow.AddSeconds(30);
        _handler.Responder = _ => Ok(new HeartbeatResponse(serverTime, PcStatus.Free, 12, 3, "cat-1", 0));
        var heartbeat = new HeartbeatRequest(PcStatus.Busy, SessionId, "1.4.2", "1.4.2", 8123, "10.0.1.12", 12, Array.Empty<HeartbeatRunningGame>(), 0, true);
        var sentAt = UnixNow;

        var response = await _client.HeartbeatAsync(PcId, heartbeat, CancellationToken.None);

        response.ServerTime.Should().Be(serverTime);
        _client.ServerTimeOffset.Should().Be(TimeSpan.FromSeconds(30));
        _client.ServerNow.Should().Be(serverTime);

        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.PathAndQuery.Should().Be("/api/v1/agents/" + PcText + "/heartbeat");
        request.Header("Content-Type").Should().Be("application/json; charset=utf-8");
        request.Body.Should().NotBeNull();
        var body = JsonDefaults.Deserialize<HeartbeatRequest>(request.Body!)!;
        body.Status.Should().Be(PcStatus.Busy);
        body.UptimeSec.Should().Be(8123);
        request.Header(Signing.TimestampHeader).Should().Be(Unix(sentAt));
        request.Header(Signing.SignatureHeader).Should().Be(Signing.Sign(Secret, sentAt, "POST", "/api/v1/agents/" + PcText + "/heartbeat", Signing.Sha256Hex(request.Body!)));

        _handler.Responder = _ => Ok(SamplePc());
        await _client.GetPcAsync(PcId, CancellationToken.None);
        _handler.Requests[1].Header(Signing.TimestampHeader).Should().Be(Unix(sentAt + 30), "later requests are stamped with the corrected server clock");
    }

    [Fact]
    public async Task Unregistered_client_refuses_authenticated_calls()
    {
        _handler.Responder = _ => Ok(SamplePc());

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Code.Should().Be(ErrorCode.Unauthorized);
        _handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public void Signing_string_is_timestamp_method_path_and_body_hash_without_separators()
    {
        Signing.BuildSigningString(1789992930, "post", "/api/v1/agents/" + PcText + "/heartbeat", "abc")
            .Should().Be("1789992930POST/api/v1/agents/" + PcText + "/heartbeatabc");
        Signing.Sha256Hex(Array.Empty<byte>()).Should().Be(Signing.EmptyBodySha256);
        Signing.ToHex(new byte[] { 0x00, 0xAB, 0xFF }).Should().Be("00abff");
        Signing.DecodeSecret(Convert.ToBase64String(Secret)).Should().Equal(Secret);

        var signature = Signing.Sign(Secret, 1789992930, "GET", "/api/v1/pcs", Signing.EmptyBodySha256);
        signature.Should().HaveLength(64).And.MatchRegex("^[0-9a-f]+$");
        signature.Should().Be(Signing.ToHex(HMACSHA256.HashData(Secret, Encoding.UTF8.GetBytes("1789992930GET/api/v1/pcs" + Signing.EmptyBodySha256))));
    }

    [Fact]
    public void Signature_verification_enforces_the_skew_window()
    {
        var now = UnixNow;
        var signature = Signing.Sign(Secret, now, "GET", "/api/v1/pcs", Signing.EmptyBodySha256);

        Signing.Verify(Secret, signature, now, "GET", "/api/v1/pcs", Signing.EmptyBodySha256, _clock).Should().BeTrue();
        Signing.Verify(Secret, signature.ToUpperInvariant(), now, "GET", "/api/v1/pcs", Signing.EmptyBodySha256, _clock).Should().BeTrue("hex case is irrelevant");
        Signing.Verify(Secret, signature, now, "POST", "/api/v1/pcs", Signing.EmptyBodySha256, _clock).Should().BeFalse();
        Signing.Verify(Secret, signature, now, "GET", "/api/v1/pcs?zone=VIP", Signing.EmptyBodySha256, _clock).Should().BeFalse();
        Signing.Verify(Secret, signature, now, "GET", "/api/v1/pcs", Signing.Sha256Hex("{}"u8), _clock).Should().BeFalse();
        Signing.Verify(Secret, "", now, "GET", "/api/v1/pcs", Signing.EmptyBodySha256, _clock).Should().BeFalse();

        var stale = now - 301;
        var staleSignature = Signing.Sign(Secret, stale, "GET", "/api/v1/pcs", Signing.EmptyBodySha256);
        Signing.Verify(Secret, staleSignature, stale, "GET", "/api/v1/pcs", Signing.EmptyBodySha256, _clock).Should().BeFalse("outside the default ±5 min window");
        Signing.Verify(Secret, staleSignature, stale, "GET", "/api/v1/pcs", Signing.EmptyBodySha256, _clock, TimeSpan.FromMinutes(10)).Should().BeTrue();
        Signing.DefaultSkew.Should().Be(TimeSpan.FromMinutes(5));
    }

    #endregion

    #region Errors

    [Fact]
    public async Task Error_envelope_becomes_ServerApiException_with_code_and_trace_id()
    {
        await RegisterAsync();
        const string body = """{ "error": { "code": "insufficientFunds", "message": "Balance too low", "details": { "required": { "amount": 500000, "currency": "UZS" }, "available": { "amount": 120000, "currency": "UZS" } }, "traceId": "6f1d2c4e" } }""";
        _handler.Responder = _ => Json(HttpStatusCode.PaymentRequired, body);

        Func<Task> act = () => _client.GetBalanceAsync(UserId, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<ServerApiException>()).Which;
        error.Code.Should().Be(ErrorCode.InsufficientFunds);
        error.Status.Should().Be(HttpStatusCode.PaymentRequired);
        error.TraceId.Should().Be("6f1d2c4e");
        error.Message.Should().Be("Balance too low");
        error.Reason.Should().BeNull();
        error.IsRetryable.Should().BeFalse();
        error.IsAuthFailure.Should().BeFalse();
        error.Error.Should().NotBeNull();
        error.Error!.Details.HasValue.Should().BeTrue();

        var ipc = error.ToIpcError();
        ipc.Code.Should().Be(ErrorCode.InsufficientFunds);
        ipc.DetailsAs<InsufficientFundsDetails>().Should().Be(new InsufficientFundsDetails(Money.Uzs(500000), Money.Uzs(120000)));
        ipc.DetailsAs<TraceDetails>()!.TraceId.Should().Be("6f1d2c4e", "the trace id moves into details");
    }

    [Fact]
    public async Task Non_json_error_body_falls_back_to_the_status_mapping()
    {
        await RegisterAsync();
        _handler.Responder = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("<html>down</html>", Encoding.UTF8, "text/html"),
            };
            response.Headers.Add("X-Trace-Id", "hdr-trace");
            return response;
        };

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<ServerApiException>()).Which;
        error.Code.Should().Be(ErrorCode.ServerUnavailable);
        error.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        error.TraceId.Should().Be("hdr-trace", "the response header is the fallback trace source");
        error.Error.Should().BeNull();
        error.IsRetryable.Should().BeTrue();
        error.ToIpcError().DetailsAs<TraceDetails>()!.TraceId.Should().Be("hdr-trace");
    }

    [Fact]
    public async Task Unknown_error_code_keeps_message_details_and_trace_id()
    {
        await RegisterAsync();
        const string body = """{ "error": { "code": "someFutureCode", "message": "Chat is not available yet", "details": { "reason": "notImplemented" }, "traceId": "t-501" } }""";
        _handler.Responder = _ => Json(HttpStatusCode.NotImplemented, body);

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<ServerApiException>()).Which;
        error.Code.Should().Be(ErrorCode.NotImplemented, "an unknown error.code falls back to the HTTP status mapping");
        error.Message.Should().Be("Chat is not available yet");
        error.TraceId.Should().Be("t-501");
        error.Reason.Should().Be("notImplemented");
        error.IsRetryable.Should().BeFalse();
        error.ToIpcError().DetailsAs<TraceDetails>()!.TraceId.Should().Be("t-501");
    }

    [Fact]
    public async Task Transport_failures_map_to_serverUnavailable()
    {
        await RegisterAsync();
        _handler.Responder = _ => throw new HttpRequestException("connection refused");

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<ServerApiException>()).Which;
        error.Code.Should().Be(ErrorCode.ServerUnavailable);
        error.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        error.InnerException.Should().BeOfType<HttpRequestException>();
        error.TraceId.Should().NotBeNullOrEmpty();
    }

    #endregion

    #region 401 handling

    [Fact]
    public async Task Expired_token_triggers_one_refresh_for_concurrent_callers_and_retries()
    {
        await RegisterAsync();
        var refreshes = 0;
        var pcJson = JsonDefaults.Serialize(SamplePc());
        var refreshJson = JsonDefaults.Serialize(new AgentRefreshResponse("access-2", "refresh-2", _clock.UtcNow.AddHours(1)));
        var expired = ErrorBody(ErrorCode.Unauthorized, "Token expired", "expired", "t-401");
        _handler.Responder = request =>
        {
            if (IsRefresh(request))
            {
                Interlocked.Increment(ref refreshes);
                return Json(HttpStatusCode.OK, refreshJson);
            }

            return request.Header("Authorization") == "Bearer access-2"
                ? Json(HttpStatusCode.OK, pcJson)
                : Json(HttpStatusCode.Unauthorized, expired);
        };

        var results = await Task.WhenAll(_client.GetPcAsync(PcId, CancellationToken.None), _client.GetPcAsync(PcId, CancellationToken.None));

        results.Should().HaveCount(2).And.OnlyContain(pc => pc.Id == PcId);
        refreshes.Should().Be(1, "refresh is single-flight");

        var agent = _tokens.Agent!;
        agent.AccessToken.Should().Be("access-2");
        agent.RefreshToken.Should().Be("refresh-2");
        agent.SigningSecret.Should().Be(Convert.ToBase64String(Secret), "a refresh without signingSecret keeps the old key");
        agent.PcId.Should().Be(PcId);

        var refresh = _handler.Requests.Single(IsRefresh);
        refresh.Method.Should().Be(HttpMethod.Post);
        refresh.Header("Authorization").Should().BeNull("the refresh call is unauthenticated");
        refresh.Header(Signing.SignatureHeader).Should().BeNull();
        var refreshRequest = JsonDefaults.Deserialize<AgentRefreshRequest>(refresh.Body!)!;
        refreshRequest.RefreshToken.Should().Be("refresh-1");
        refreshRequest.Hwid.Should().Be(Hwid.Compute(HardwareComponents));

        _handler.Requests.Count(r => !IsRefresh(r) && r.Header("Authorization") == "Bearer access-2").Should().Be(2, "each caller succeeds exactly once with the new token");
        _handler.Requests.Count(r => !IsRefresh(r) && r.Header("Authorization") == "Bearer access-1").Should().BeInRange(1, 2);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_lose_the_rotated_tokens()
    {
        await RegisterAsync();
        using var caller = new CancellationTokenSource();
        var body = new GatedStream(JsonDefaults.Serialize(new AgentRefreshResponse("access-2", "refresh-2", _clock.UtcNow.AddHours(1))));
        _handler.Responder = request => IsRefresh(request)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) }
            : Ok(SamplePc());

        var refresh = _client.RefreshAsync(caller.Token);
        await body.Reading;
        await caller.CancelAsync();
        await FluentActions.Awaiting(() => refresh).Should().ThrowAsync<OperationCanceledException>();
        body.Open();

        await _client.GetPcAsync(PcId, CancellationToken.None);
        for (var i = 0; i < 200 && _tokens.Agent!.RefreshToken != "refresh-2"; i++)
        {
            await Task.Delay(10);
        }

        _tokens.Agent!.RefreshToken.Should().Be("refresh-2", "the server has already spent refresh-1");
        _tokens.Agent.AccessToken.Should().Be("access-2");
    }

    [Fact]
    public async Task Refreshed_tokens_that_cannot_be_saved_are_still_used()
    {
        await RegisterAsync();
        _handler.Responder = request => IsRefresh(request)
            ? Ok(new AgentRefreshResponse("access-2", "refresh-2", _clock.UtcNow.AddHours(1)))
            : Ok(SamplePc());
        var file = Path.Combine(_tempDir, "agent.tokens");
        File.Delete(file);
        Directory.CreateDirectory(Path.Combine(file, "in-the-way")); // the write cannot replace a directory

        await _client.RefreshAsync(CancellationToken.None);

        _tokens.Agent!.RefreshToken.Should().Be("refresh-2");
        await _client.GetPcAsync(PcId, CancellationToken.None);
        _handler.Requests[^1].Header("Authorization").Should().Be("Bearer access-2");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, ErrorCode.Timeout)]
    [InlineData(HttpStatusCode.Conflict, ErrorCode.Conflict)]
    public async Task A_body_that_never_arrives_ends_the_call(HttpStatusCode status, ErrorCode expected)
    {
        await RegisterAsync();
        _settings.Server.TimeoutSec = 1;
        _handler.Responder = _ => new HttpResponseMessage(status) { Content = new StreamContent(new GatedStream("{}")) };

        var call = _client.GetPcAsync(PcId, CancellationToken.None);
        Func<Task> act = () => call.WaitAsync(TimeSpan.FromSeconds(20));

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Code.Should().Be(expected);
    }

    [Fact]
    public async Task A_connection_dropped_inside_the_body_is_a_server_error()
    {
        await RegisterAsync();
        _handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new GatedStream(null)) };

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Code.Should().Be(ErrorCode.ServerUnavailable);
    }

    [Fact]
    public async Task Second_unauthorized_after_refresh_is_surfaced_to_the_caller()
    {
        await RegisterAsync();
        var refreshJson = JsonDefaults.Serialize(new AgentRefreshResponse("access-2", "refresh-2", _clock.UtcNow.AddHours(1)));
        _handler.Responder = request => IsRefresh(request)
            ? Json(HttpStatusCode.OK, refreshJson)
            : Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "Still rejected", "expired", "t-402"));

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<ServerApiException>()).Which;
        error.Code.Should().Be(ErrorCode.Unauthorized);
        error.TraceId.Should().Be("t-402");
        _handler.Requests.Should().HaveCount(3, "one attempt, one refresh, one retry and no further loop");
        _handler.Requests.Count(IsRefresh).Should().Be(1);
    }

    [Fact]
    public async Task User_token_rejection_is_not_refreshed()
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "User token invalid", "userToken", "t-user"));

        Func<Task> act = () => _client.GetBalanceAsync(UserId, CancellationToken.None);

        var error = (await act.Should().ThrowAsync<ServerApiException>()).Which;
        error.Reason.Should().Be("userToken");
        error.IsAuthFailure.Should().BeTrue();
        _handler.Requests.Should().ContainSingle().Which.Header("X-User-Token").Should().Be("user-access");
        _tokens.Agent!.AccessToken.Should().Be("access-1");
    }

    [Fact]
    public async Task User_token_rejection_raises_UserTokenRejected_with_the_player_and_the_problem()
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        using var document = System.Text.Json.JsonDocument.Parse("""{ "reason": "userToken", "problem": "expired" }""");
        var details = document.RootElement.Clone();
        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, JsonDefaults.Serialize(new ServerErrorEnvelope(new ServerError(ErrorCode.Unauthorized, "expired", details, "t-u"))));
        UserTokenRejectedEventArgs? raised = null;
        _client.UserTokenRejected += (_, e) => raised = e;

        Func<Task> act = () => _client.ExtendSessionAsync(SessionId, new SessionExtendRequest(30), IdempotencyKey, CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("userToken");
        raised.Should().NotBeNull();
        raised!.UserId.Should().Be(UserId);
        raised.Problem.Should().Be("expired");
    }

    [Fact]
    public async Task A_player_call_without_a_player_token_is_refused_but_signs_nobody_out()
    {
        // A sign-in from the offline cache holds no server token: the server's 401 userToken says nothing about it.
        await RegisterAsync();
        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "No user token", "userToken", "t-none"));
        var raised = false;
        _client.UserTokenRejected += (_, _) => raised = true;

        Func<Task> act = () => _client.GetBalanceAsync(UserId, CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("userToken");
        _handler.Requests.Should().ContainSingle().Which.Header("X-User-Token").Should().BeNull();
        raised.Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_of_a_token_replaced_while_the_call_was_in_flight_is_not_reported()
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-old", "r", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ =>
        {
            // A new sign-in lands while the old call is on the wire.
            _tokens.SetUserAsync(new UserTokens(UserId, "user-new", "r", _clock.UtcNow.AddHours(12)), CancellationToken.None).GetAwaiter().GetResult();
            return Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "User token invalid", "userToken", "t-old"));
        };
        var raised = false;
        _client.UserTokenRejected += (_, _) => raised = true;

        Func<Task> act = () => _client.GetBalanceAsync(UserId, CancellationToken.None);

        await act.Should().ThrowAsync<ServerApiException>();
        _handler.Requests.Should().ContainSingle().Which.Header("X-User-Token").Should().Be("user-old");
        raised.Should().BeFalse("the refused token is not the current sign-in's");
    }

    [Fact]
    public async Task Bad_credentials_at_sign_in_are_neither_refreshed_nor_retried()
    {
        await RegisterAsync();
        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "Wrong credentials", "badCredentials", "t-bad"));
        var raised = false;
        _client.UserTokenRejected += (_, _) => raised = true;

        Func<Task> act = () => _client.LoginAsync(new Contracts.Users.AuthRequest(Contracts.Users.AuthKind.Password, "ab", "pw", null, null, null, PcId, "hw"), CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("badCredentials");
        _handler.Requests.Should().ContainSingle("a refresh and a retry would count the wrong password twice toward the lockout");
        raised.Should().BeFalse("only a refused player token is reported");
    }

    [Fact]
    public async Task Pin_verify_posts_the_pin_with_the_player_token_and_a_wrong_pin_is_not_retried()
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        await _client.VerifyPinAsync(UserId, new Contracts.Users.PinVerifyRequest("1234"), CancellationToken.None);

        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.PathAndQuery.Should().Be("/api/v1/users/" + UserId.ToString("D") + "/pin/verify");
        request.Header("X-User-Token").Should().Be("user-access");
        JsonDefaults.Deserialize<Contracts.Users.PinVerifyRequest>(request.Body!)!.Pin.Should().Be("1234");

        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "Wrong PIN", "badSecret", "t-pin"));
        Func<Task> wrong = () => _client.VerifyPinAsync(UserId, new Contracts.Users.PinVerifyRequest("9999"), CancellationToken.None);

        (await wrong.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("badSecret");
        _handler.Requests.Should().HaveCount(2, "a wrong PIN is not answered with a token refresh and a second try");
    }

    [Fact]
    public async Task Staff_verify_posts_the_pin_with_the_agent_token_and_a_wrong_pin_is_not_retried()
    {
        await RegisterAsync();
        var staffId = Guid.NewGuid();
        _handler.Responder = _ => Ok(new Contracts.Users.StaffVerifyResponse(staffId, "Техник", "cashier"));

        var who = await _client.VerifyStaffPinAsync(PcId, new Contracts.Users.StaffVerifyRequest("2468"), CancellationToken.None);

        who.Should().Be(new Contracts.Users.StaffVerifyResponse(staffId, "Техник", "cashier"));
        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.PathAndQuery.Should().Be("/api/v1/agents/" + PcText + "/staff/verify");
        request.Header("Authorization").Should().Be("Bearer access-1");
        request.Header("X-User-Token").Should().BeNull("a staff PIN is not a player's call");
        JsonDefaults.Deserialize<Contracts.Users.StaffVerifyRequest>(request.Body!)!.Pin.Should().Be("2468");

        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "Wrong PIN", "invalidPin", "t-staff"));
        Func<Task> wrong = () => _client.VerifyStaffPinAsync(PcId, new Contracts.Users.StaffVerifyRequest("9999"), CancellationToken.None);

        (await wrong.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("invalidPin");
        _handler.Requests.Should().HaveCount(2, "a wrong PIN is not answered with a token refresh and a second try");
    }

    [Theory]
    [InlineData(SessionEndReason.User, true)]
    [InlineData(SessionEndReason.Idle, true)]
    [InlineData(SessionEndReason.TimeUp, false)]
    [InlineData(SessionEndReason.Admin, false)]
    [InlineData(SessionEndReason.AgentRestart, false)]
    public async Task Session_end_carries_the_player_token_only_for_the_players_own_reasons(SessionEndReason reason, bool withPlayerToken)
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ => Ok(new SessionEndResult(SampleSession() with { State = SessionState.Ended }, Money.Zero, Money.Zero));

        await _client.EndSessionAsync(SessionId, new SessionEndReport(reason, 60, _clock.UtcNow), CancellationToken.None);

        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Header("Authorization").Should().Be("Bearer access-1");
        request.Header("X-User-Token").Should().Be(withPlayerToken ? "user-access" : null, "with the player's token the server accepts only user/idle");
    }

    [Fact]
    public async Task Logout_keeps_the_player_token_after_a_transport_failure_and_drops_it_once_answered()
    {
        await RegisterAsync();
        var logout = new Contracts.Users.LogoutRequest(SessionEndReason.User);
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ => Json(HttpStatusCode.ServiceUnavailable, ErrorBody(ErrorCode.ServerUnavailable, "down", null, "t-down"));

        Func<Task> down = () => _client.LogoutAsync(logout, CancellationToken.None);

        (await down.Should().ThrowAsync<ServerApiException>()).Which.IsRetryable.Should().BeTrue();
        _tokens.User!.AccessToken.Should().Be("user-access", "the Agent replays the sign-out with it");

        _handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.NoContent);
        await _client.LogoutAsync(logout, CancellationToken.None);
        _tokens.User.Should().BeNull();

        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ => Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "gone", "userToken", "t-gone"));
        Func<Task> refused = () => _client.LogoutAsync(logout, CancellationToken.None);

        await refused.Should().ThrowAsync<ServerApiException>();
        _tokens.User.Should().BeNull("a refused token has nothing left to revoke");
    }

    [Fact]
    public async Task Quote_posts_the_pc_player_and_tariff_and_reads_the_price()
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        var quote = new SessionQuote(60, Money.Uzs(10_000), Money.Uzs(9_000), 100, 10, "group", false);
        _handler.Responder = _ => Ok(quote);
        var request = new SessionQuoteRequest(PcId, UserId, TariffId, 60);

        var answer = await _client.QuoteSessionAsync(request, CancellationToken.None);

        answer.Should().Be(quote);
        var sent = _handler.Requests.Should().ContainSingle().Subject;
        sent.Uri.PathAndQuery.Should().Be("/api/v1/sessions/quote");
        sent.Header("X-User-Token").Should().Be("user-access");
        JsonDefaults.Deserialize<SessionQuoteRequest>(sent.Body!).Should().Be(request);
    }

    [Fact]
    public async Task Clock_skew_rejection_is_retried_once_with_the_server_time()
    {
        await RegisterAsync();
        var serverTime = _clock.UtcNow.AddMinutes(10);
        var attempts = 0;
        _handler.Responder = _ =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                return Ok(SamplePc());
            }

            var rejected = Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "Clock skew", "clockSkew", "t-skew"));
            rejected.Headers.Add(Signing.ServerTimeHeader, JsonDefaults.Serialize(serverTime).Trim('"'));
            return rejected;
        };
        var sentAt = UnixNow;

        var pc = await _client.GetPcAsync(PcId, CancellationToken.None);

        pc.Id.Should().Be(PcId);
        _handler.Requests.Should().HaveCount(2);
        _handler.Requests[1].Uri.Should().Be(_handler.Requests[0].Uri);
        _handler.Requests[0].Header(Signing.TimestampHeader).Should().Be(Unix(sentAt));
        _handler.Requests[1].Header(Signing.TimestampHeader).Should().Be(Unix(sentAt + 600));
        _handler.Requests[1].Header(Signing.SignatureHeader).Should().Be(Signing.Sign(Secret, sentAt + 600, "GET", PcPath, Signing.EmptyBodySha256));
        _client.ServerTimeOffset.Should().Be(TimeSpan.FromMinutes(10));
        _tokens.Agent!.AccessToken.Should().Be("access-1", "clock skew never refreshes tokens");
    }

    #endregion

    #region Re-registration proof (D-78)

    [Fact]
    public async Task Registration_with_stored_tokens_is_signed_with_the_stored_secret()
    {
        await RegisterAsync();
        _settings.Server.ClubApiKey = "club-key";
        _handler.Responder = _ => Pending();

        await RegisterRefusedAsync();

        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Header("X-Club-Key").Should().Be("club-key");
        request.Header("Authorization").Should().BeNull("registration is club mode, never Bearer");
        request.Header(Signing.TimestampHeader).Should().Be(Unix(UnixNow));
        request.Header(Signing.SignatureHeader).Should().Be(Signing.Sign(Secret, UnixNow, "POST", "/api/v1/agents/register", Signing.Sha256Hex(request.Body!)));
    }

    [Fact]
    public async Task Registration_without_stored_tokens_or_with_an_unreadable_secret_is_unsigned()
    {
        _settings.Server.ClubApiKey = "club-key";
        _handler.Responder = _ => Pending();
        await RegisterRefusedAsync();
        await _tokens.SetAgentAsync(new AgentTokens(PcId, "access-1", "refresh-1", "not base64!", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        await RegisterRefusedAsync();

        _handler.Requests.Should().HaveCount(2).And.OnlyContain(r =>
            r.Header("X-Club-Key") == "club-key" && r.Header(Signing.TimestampHeader) == null && r.Header(Signing.SignatureHeader) == null);
    }

    [Fact]
    public async Task Registration_takes_the_club_key_from_secure_when_agent_json_has_none()
    {
        // SHELL_CHANGES 41: the Agent moved the key out of agent.json; a key written there again wins until it is moved.
        _handler.Responder = _ => Pending();
        ClubKey.Store("stored-key").Should().BeTrue();
        await RegisterRefusedAsync();
        _settings.Server.ClubApiKey = "new-key";
        await RegisterRefusedAsync();

        _handler.Requests.Select(r => r.Header("X-Club-Key")).Should().Equal("stored-key", "new-key");
    }

    [Fact]
    public async Task Registration_without_any_club_key_is_refused_before_it_is_sent()
    {
        var hardware = new HardwareInfo(
            new CpuInfo("Ryzen 5 5600", 6, 12), [], 16384, [], [], new NetworkInfo("aa:bb:cc:dd:ee:ff", "10.0.1.12", "Ethernet"), new OsInfo("10.0.22631", "22631"), []);
        Func<Task> act = () => _client.RegisterAsync(
            new AgentRegisterRequest(Hwid.Compute(HardwareComponents), "CLUB-PC", "1.0.18", hardware, "10.0.1.12", "aa:bb:cc:dd:ee:ff", null), CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Code.Should().Be(ErrorCode.Unauthorized);
        _handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Refresh_answers_set_the_server_clock_so_the_registration_proof_is_in_the_window()
    {
        // The PC clock runs ahead of the server's. Every refresh answer, the rejected one too, carries X-Server-Time.
        await RegisterAsync();
        _settings.Server.ClubApiKey = "club-key";
        var serverTime = _clock.UtcNow.AddHours(-1);
        var refreshJson = JsonDefaults.Serialize(new AgentRefreshResponse("access-2", "refresh-2", _clock.UtcNow.AddHours(1)));
        _handler.Responder = request =>
        {
            var response = !IsRefresh(request) ? Pending()
                : request.Body is { } body && JsonDefaults.Deserialize<AgentRefreshRequest>(body)!.RefreshToken == "refresh-1" ? Json(HttpStatusCode.OK, refreshJson)
                : Json(HttpStatusCode.Unauthorized, ErrorBody(ErrorCode.Unauthorized, "Refresh token already used", "reused", "t-reused"));
            response.Headers.Add(Signing.ServerTimeHeader, JsonDefaults.Serialize(serverTime).Trim('"'));
            return response;
        };

        await _client.RefreshAsync(CancellationToken.None);
        _client.ServerTimeOffset.Should().Be(TimeSpan.FromHours(-1));

        serverTime = _clock.UtcNow.AddHours(-2);
        Func<Task> refresh = () => _client.RefreshAsync(CancellationToken.None);
        (await refresh.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("reused");
        _client.ServerTimeOffset.Should().Be(TimeSpan.FromHours(-2));

        await RegisterRefusedAsync();
        var register = _handler.Requests[2];
        var signedAt = serverTime.ToUnixTimeSeconds();
        register.Header(Signing.TimestampHeader).Should().Be(Unix(signedAt));
        register.Header(Signing.SignatureHeader).Should().Be(Signing.Sign(Secret, signedAt, "POST", "/api/v1/agents/register", Signing.Sha256Hex(register.Body!)));
    }

    [Fact]
    public void A_hardware_id_is_logged_by_its_first_8_characters_only()
    {
        var hwid = Hwid.Compute(HardwareComponents);
        Hwid.LogPrefix(hwid).Should().Be(hwid[..8]);
        Hwid.LogPrefix("abc").Should().Be("abc");
    }

    #endregion

    #region Response shapes

    [Fact]
    public async Task No_content_yields_a_null_session()
    {
        await RegisterAsync();
        _handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        var session = await _client.GetCurrentSessionAsync(PcId, CancellationToken.None);

        session.Should().BeNull();
        _handler.Requests.Should().ContainSingle().Which.Uri.PathAndQuery.Should().Be("/api/v1/sessions/current?pcId=" + PcText);

        var manifest = await _client.GetUpdateManifestAsync(UpdateChannel.Stable, UpdateComponent.Agent, "1.4.2", CancellationToken.None);
        manifest.Should().BeNull();
        _handler.Requests[1].Uri.PathAndQuery.Should().Be("/api/v1/updates/stable/manifest?component=agent&current=1.4.2&arch=x64");
    }

    [Fact]
    public async Task Current_session_is_parsed_when_present()
    {
        await RegisterAsync();
        _handler.Responder = _ => Ok(SampleSession());

        var session = await _client.GetCurrentSessionAsync(PcId, CancellationToken.None);

        session.Should().NotBeNull();
        session!.Id.Should().Be(SessionId);
        session.State.Should().Be(SessionState.Active);
    }

    [Fact]
    public async Task Conditional_get_sends_if_none_match_and_maps_304_to_not_modified()
    {
        await RegisterAsync();
        _handler.Responder = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            response.Headers.ETag = new EntityTagHeaderValue("\"v12\"");
            return response;
        };

        var unchanged = await _client.GetConfigAsync(PcId, "\"v12\"", CancellationToken.None);

        unchanged.NotModified.Should().BeTrue();
        unchanged.Value.Should().BeNull();
        unchanged.ETag.Should().Be("\"v12\"");
        _handler.Requests.Should().ContainSingle().Which.Header("If-None-Match").Should().Be("\"v12\"");
        Action require = () => unchanged.Require();
        require.Should().Throw<InvalidOperationException>();
        EtagResponse<AgentServerConfig>.Unchanged("\"x\"").Should().Be(new EtagResponse<AgentServerConfig>(null, "\"x\"", true));
    }

    [Fact]
    public async Task Conditional_get_returns_the_value_and_the_new_etag_on_200()
    {
        await RegisterAsync();
        _handler.Responder = _ =>
        {
            var response = Ok(new AgentServerConfig(3, "PC-12", "Standard", 12));
            response.Headers.ETag = new EntityTagHeaderValue("\"v13\"");
            return response;
        };

        var fresh = await _client.GetConfigAsync(PcId, null, CancellationToken.None);

        fresh.NotModified.Should().BeFalse();
        fresh.ETag.Should().Be("\"v13\"");
        fresh.Require().PcName.Should().Be("PC-12");
        _handler.Requests.Should().ContainSingle().Which.Header("If-None-Match").Should().BeNull();
    }

    [Fact]
    public async Task Create_session_sends_the_idempotency_key_and_the_user_token()
    {
        await RegisterAsync();
        await _tokens.SetUserAsync(new UserTokens(UserId, "user-access", "user-refresh", _clock.UtcNow.AddHours(1)), CancellationToken.None);
        _handler.Responder = _ => Ok(SampleSession());
        var create = new SessionCreateRequest(PcId, UserId, TariffId, 60, true);

        var session = await _client.CreateSessionAsync(create, IdempotencyKey, CancellationToken.None);

        session.Id.Should().Be(SessionId);
        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Post);
        request.Uri.PathAndQuery.Should().Be("/api/v1/sessions");
        request.Header(RetryPolicy.IdempotencyKeyHeader).Should().Be("0a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d");
        request.Header("X-User-Token").Should().Be("user-access");
        request.Header("Authorization").Should().Be("Bearer access-1");
        JsonDefaults.Deserialize<SessionCreateRequest>(request.Body!).Should().Be(create);
    }

    [Fact]
    public async Task Malformed_success_body_is_a_protocol_error()
    {
        await RegisterAsync();
        _handler.Responder = _ => Json(HttpStatusCode.OK, "{ not json");

        Func<Task> act = () => _client.GetPcAsync(PcId, CancellationToken.None);

        (await act.Should().ThrowAsync<ServerApiException>()).Which.Code.Should().Be(ErrorCode.ProtocolError);
    }

    #endregion

    #region Endpoints / query

    [Theory]
    [MemberData(nameof(Routes))]
    public void Endpoints_format_every_route(string actual, string expected)
    {
        actual.Should().Be(expected);
        actual.Should().NotStartWith("/", "routes are relative to server.baseUrl");
    }

    [Fact]
    public void Endpoint_constants_match_the_server_api()
    {
        Endpoints.ApiVersion.Should().Be("v1");
        Endpoints.ApiPrefix.Should().Be("/api/v1");
        Endpoints.WsPath.Should().Be("/ws/agent");
        Endpoints.NormalizeBaseUrl(BaseUrl).ToString().Should().Be(BaseUrl + "/");
        Endpoints.NormalizeBaseUrl(BaseUrl + "/").ToString().Should().Be(BaseUrl + "/");
    }

    [Fact]
    public void BuildUri_appends_relative_paths_and_queries()
    {
        Endpoints.BuildUri(BaseUrl, "pcs").Should().Be(new Uri("https://club.test/api/v1/pcs"));
        Endpoints.BuildUri(BaseUrl + "/", "pcs", "?zone=VIP").Should().Be(new Uri("https://club.test/api/v1/pcs?zone=VIP"));
        Endpoints.BuildUri(BaseUrl, "pcs", "zone=VIP").Should().Be(new Uri("https://club.test/api/v1/pcs?zone=VIP"));
        Endpoints.BuildUri(BaseUrl, "pcs", "").Should().Be(new Uri("https://club.test/api/v1/pcs"));
        Endpoints.BuildUri(BaseUrl, "sessions/current?pcId=" + PcText).PathAndQuery.Should().Be("/api/v1/sessions/current?pcId=" + PcText);

        var query = new[] { KeyValuePair.Create("pcId", (string?)PcText), KeyValuePair.Create("zone", (string?)null), KeyValuePair.Create("q", (string?)"a b") };
        Endpoints.BuildUri(BaseUrl, "sessions/current", query).PathAndQuery.Should().Be("/api/v1/sessions/current?pcId=" + PcText + "&q=a%20b");
    }

    [Fact]
    public void QueryBuilder_uses_wire_formats_and_skips_nulls()
    {
        var query = new QueryBuilder()
            .Add("page", (int?)2)
            .Add("zone", (string?)null)
            .Add("from", (DateTimeOffset?)new DateTimeOffset(2026, 9, 21, 15, 15, 30, 123, TimeSpan.FromHours(5)))
            .Add("date", (DateOnly?)new DateOnly(2026, 9, 21))
            .Add("activeOnly", (bool?)true)
            .Add("pcId", (Guid?)PcId)
            .AddEnum("type", (TransactionType?)TransactionType.TopUp)
            .AddEnum("state", (SessionState?)null)
            .ToString();

        query.Should().Be("?page=2&from=2026-09-21T10%3A15%3A30.123Z&date=2026-09-21&activeOnly=true&pcId=" + PcText + "&type=topUp");
        new QueryBuilder().ToString().Should().BeEmpty();
        new QueryBuilder().Add("q", "a b&c=d").ToString().Should().Be("?q=a%20b%26c%3Dd");
        new QueryBuilder().Add("muted", (bool?)false).ToString().Should().Be("?muted=false");
        QueryBuilder.EnumName(UpdateChannel.Beta).Should().Be("beta");
        QueryBuilder.EnumName(ServerCommandType.RemoteControlStart).Should().Be("remoteControlStart");
    }

    #endregion

    #region Retry classification

    [Theory]
    [InlineData(408, true)]
    [InlineData(425, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(501, false)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(504, true)]
    [InlineData(200, false)]
    [InlineData(204, false)]
    [InlineData(304, false)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    [InlineData(426, false)]
    public void Transient_statuses_are_retryable(int status, bool expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        if (status == 429)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
        }

        RetryPolicy.IsTransient(response, null).Should().Be(expected);
    }

    [Fact]
    public void Transport_exceptions_are_retryable_but_other_exceptions_are_not()
    {
        RetryPolicy.IsTransient(null, new HttpRequestException("reset")).Should().BeTrue();
        RetryPolicy.IsTransient(null, new TimeoutRejectedException()).Should().BeTrue();
        RetryPolicy.IsTransient(null, new InvalidOperationException()).Should().BeFalse();
        RetryPolicy.IsTransient(null, null).Should().BeFalse();
        using var ok = new HttpResponseMessage(HttpStatusCode.OK);
        RetryPolicy.IsTransient(ok, new HttpRequestException("reset")).Should().BeTrue("the exception wins over the response");
    }

    [Theory]
    [InlineData("GET", false, true)]
    [InlineData("HEAD", false, true)]
    [InlineData("PUT", false, true)]
    [InlineData("DELETE", false, true)]
    [InlineData("POST", false, false)]
    [InlineData("POST", true, true)]
    [InlineData("PATCH", false, false)]
    [InlineData("PATCH", true, true)]
    public void Only_safe_or_idempotency_keyed_requests_are_replayed(string method, bool withKey, bool expected)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri("https://club.test/api/v1/x"));
        if (withKey)
        {
            request.Headers.Add(RetryPolicy.IdempotencyKeyHeader, IdempotencyKey.ToString("D"));
        }

        RetryPolicy.IsIdempotent(request).Should().Be(expected);
        RetryPolicy.IsIdempotent(null).Should().BeTrue();
    }

    [Fact]
    public void Resilience_pipeline_builds_from_settings()
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();
        RetryPolicy.ConfigurePipeline(builder, new ServerSettings());
        builder.Build().Should().NotBeNull();

        var single = new ResiliencePipelineBuilder<HttpResponseMessage>();
        RetryPolicy.ConfigurePipeline(single, new ServerSettings { Retry = new RetrySettings { MaxAttempts = 1 } });
        single.Build().Should().NotBeNull("a single attempt disables the retry strategy without failing validation");

        RetryPolicy.HttpClientName.Should().Be("ClubShell.Server");
        RetryPolicy.IdempotencyKeyHeader.Should().Be("Idempotency-Key");
    }

    [Fact]
    public async Task Not_implemented_is_neither_retried_nor_counted_by_the_circuit_breaker()
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();
        RetryPolicy.ConfigurePipeline(builder, new ServerSettings
        {
            Retry = new RetrySettings { MaxAttempts = 5, BaseDelayMs = 1, MaxDelayMs = 1 },
            CircuitBreaker = new CircuitBreakerSettings { Failures = 2 },
        });
        var pipeline = builder.Build();
        var calls = 0;

        for (var i = 0; i < 10; i++)
        {
            using var response = await pipeline.ExecuteAsync(_ =>
            {
                calls++;
                return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.NotImplemented));
            });
            response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
        }

        calls.Should().Be(10, "each 501 is final (no retry) and the breaker stays closed");
    }

    [Fact]
    public async Task A_rate_limit_is_retried_but_never_opens_the_circuit_breaker()
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();
        RetryPolicy.ConfigurePipeline(builder, new ServerSettings
        {
            Retry = new RetrySettings { MaxAttempts = 1 },
            CircuitBreaker = new CircuitBreakerSettings { Failures = 2 },
        });
        var pipeline = builder.Build();
        var calls = 0;

        for (var i = 0; i < 10; i++)
        {
            using var response = await pipeline.ExecuteAsync(_ =>
            {
                calls++;
                return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            });
            response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        calls.Should().Be(10, "a 429 from the proxy is not the server being down (D-118)");
        RetryPolicy.OpensCircuit(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), null).Should().BeTrue();
        RetryPolicy.OpensCircuit(null, new HttpRequestException("reset")).Should().BeTrue();
    }

    [Fact]
    public async Task The_breaker_an_outage_opened_is_closed_when_the_server_is_back()
    {
        var circuit = new ServerCircuit();
        await circuit.CloseAsync(); // Nothing attached yet: a no-op, never a throw.
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>();
        RetryPolicy.ConfigurePipeline(builder, new ServerSettings
        {
            Retry = new RetrySettings { MaxAttempts = 1 },
            CircuitBreaker = new CircuitBreakerSettings { Failures = 2, OpenSec = 600 },
        }, circuit);
        var pipeline = builder.Build();
        var status = HttpStatusCode.ServiceUnavailable;
        var calls = 0;
        async Task<HttpStatusCode?> SendAsync()
        {
            try
            {
                using var response = await pipeline.ExecuteAsync(_ =>
                {
                    calls++;
                    return ValueTask.FromResult(new HttpResponseMessage(status));
                });
                return response.StatusCode;
            }
            catch (BrokenCircuitException)
            {
                return null;
            }
        }

        for (var i = 0; i < 5; i++)
        {
            await SendAsync();
        }

        (await SendAsync()).Should().BeNull("the outage opened the breaker");
        status = HttpStatusCode.OK;
        (await SendAsync()).Should().BeNull("for OpenSec, unless someone closes it");

        await circuit.CloseAsync();
        (await SendAsync()).Should().Be(HttpStatusCode.OK, "the agent closes it the moment its WebSocket is back (D-118)");
    }

    [Fact]
    public async Task Every_retry_attempt_is_signed_afresh()
    {
        await RegisterAsync();
        _settings.Server.Retry = new RetrySettings { MaxAttempts = 2, BaseDelayMs = 1, MaxDelayMs = 1 };
        var services = new ServiceCollection();
        services.AddSingleton(_options);
        services.ConfigureServerHttpClient(new ConfigurationBuilder().Build()).ConfigurePrimaryHttpMessageHandler(() => _handler);
        using var provider = services.BuildServiceProvider();
        using var client = NewClient(provider.GetRequiredService<IHttpClientFactory>());
        var attempt = 0;
        _handler.Responder = _ => ++attempt == 1 ? Json(HttpStatusCode.ServiceUnavailable, "{}") : Ok(SamplePc());

        await client.GetPcAsync(PcId, CancellationToken.None);

        var requests = _handler.Requests;
        requests.Should().HaveCount(2, "the 503 is retried by the resilience pipeline");
        requests[0].Header(Signing.TimestampHeader).Should().Be(Unix(UnixNow));
        requests[1].Header(Signing.TimestampHeader).Should().Be(Unix(UnixNow + 1), "a retry in the same second still gets a new timestamp");
        requests[1].Header(Signing.SignatureHeader).Should().NotBe(requests[0].Header(Signing.SignatureHeader));
        foreach (var request in requests)
        {
            var timestamp = long.Parse(request.Header(Signing.TimestampHeader)!, CultureInfo.InvariantCulture);
            request.Header(Signing.SignatureHeader).Should().Be(Signing.Sign(Secret, timestamp, "GET", PcPath, Signing.EmptyBodySha256));
        }
    }

    #endregion

    private static string Unix(long seconds) => seconds.ToString(CultureInfo.InvariantCulture);

    private static bool IsRefresh(CapturedRequest request) => request.Uri.AbsolutePath.EndsWith("/agents/refresh", StringComparison.Ordinal);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => FakeHttpHandler.Json(status, body);

    private static HttpResponseMessage Ok<T>(T value) => FakeHttpHandler.Json(HttpStatusCode.OK, JsonDefaults.Serialize(value));

    private static HttpResponseMessage Pending() =>
        Json(HttpStatusCode.Forbidden, ErrorBody(ErrorCode.Forbidden, "PC is waiting for approval", "pendingApproval", "t-pending"));

    /// <summary>A registration the server answers with <c>403 pendingApproval</c> (the request is what the tests look at).</summary>
    private async Task RegisterRefusedAsync()
    {
        var hardware = new HardwareInfo(
            new CpuInfo("Ryzen 5 5600", 6, 12), [], 16384, [], [], new NetworkInfo("aa:bb:cc:dd:ee:ff", "10.0.1.12", "Ethernet"), new OsInfo("10.0.22631", "22631"), []);
        Func<Task> act = () => _client.RegisterAsync(
            new AgentRegisterRequest(Hwid.Compute(HardwareComponents), "CLUB-PC", "1.0.18", hardware, "10.0.1.12", "aa:bb:cc:dd:ee:ff", null), CancellationToken.None);
        (await act.Should().ThrowAsync<ServerApiException>()).Which.Reason.Should().Be("pendingApproval");
    }

    private static string ErrorBody(ErrorCode code, string message, string? reason, string traceId) =>
        JsonDefaults.Serialize(new ServerErrorEnvelope(new ServerError(code, message, reason is null ? null : JsonDefaults.ToElement(new ReasonDetails(reason)), traceId)));

    private ClubKeyStore ClubKey => new(Path.Combine(_tempDir, "club.key"), new NullTokenProtector(), NullLogger<ClubKeyStore>.Instance);

    private ServerClient NewClient(IHttpClientFactory factory)
    {
        var hardware = Substitute.For<IHardwareIdSource>();
        hardware.GetComponentsAsync(Arg.Any<CancellationToken>()).Returns(HardwareComponents);
        return new ServerClient(factory, _tokens, ClubKey, new Hwid(hardware, Path.Combine(_tempDir, "hwid.fallback")), _clock, _options, NullLogger<ServerClient>.Instance);
    }

    private Task RegisterAsync() =>
        _tokens.SetAgentAsync(new AgentTokens(PcId, "access-1", "refresh-1", Convert.ToBase64String(Secret), _clock.UtcNow.AddHours(1)), CancellationToken.None);

    private Pc SamplePc() => new(PcId, "PC-12", "Standard", 12, null, "10.0.1.12", PcStatus.Free, null, "1.4.2", "1.4.2", _clock.UtcNow);

    private Session SampleSession() => new(SessionId, UserId, PcId, SessionState.Active, _clock.UtcNow, _clock.UtcNow.AddHours(1), null, TariffId, 3600, 0, Money.Zero, true, Array.Empty<int>());
}

/// <summary>Snapshot of one HTTP request as the handler saw it (the original message is disposed by the client).</summary>
internal sealed record CapturedRequest(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, byte[]? Body)
{
    /// <summary>Header value (comma-joined when repeated) or <see langword="null"/> when absent.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>A response body that arrives once <see cref="Open"/> is called; without content the connection drops instead.</summary>
internal sealed class GatedStream(string? content) : MemoryStream(Encoding.UTF8.GetBytes(content ?? string.Empty))
{
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the body is first read.</summary>
    public Task Reading => _reading.Task;

    public void Open() => _open.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _reading.TrySetResult();
        if (content is null)
        {
            throw new IOException("connection reset");
        }

        await _open.Task.WaitAsync(cancellationToken);
        return await base.ReadAsync(buffer, cancellationToken);
    }
}

/// <summary>Primary handler that records every request and answers through <see cref="Responder"/>.</summary>
internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly List<CapturedRequest> _requests = new();
    private readonly object _gate = new();

    /// <summary>Produces the response for a captured request; must return a fresh message per call.</summary>
    public Func<CapturedRequest, HttpResponseMessage> Responder { get; set; } = _ => Json(HttpStatusCode.OK, "{}");

    /// <summary>Requests in send order.</summary>
    public CapturedRequest[] Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        var captured = new CapturedRequest(request.Method, request.RequestUri!, headers, body);
        lock (_gate)
        {
            _requests.Add(captured);
        }

        return Responder(captured);
    }
}

/// <summary>A package download carries the Agent's token to the club server only.</summary>
public sealed class UpdateDownloaderOriginTests
{
    [Theory]
    [InlineData("https://club.example.uz/api/v1/updates/stable/1.0.22/ClubShell-1.0.22.msi", true)]
    [InlineData("https://CLUB.example.uz:443/api/v1/updates/stable/x.msi", true)]
    [InlineData("https://github.com/acme/club-shell/releases/download/v1.0.22/ClubShell-1.0.22.msi", false)]
    [InlineData("http://club.example.uz/api/v1/updates/stable/x.msi", false)]
    [InlineData("https://club.example.uz.evil.example/x.msi", false)]
    [InlineData("https://club.example.uz:8443/x.msi", false)]
    [InlineData("not a url", false)]
    public void Only_the_servers_origin_gets_the_token(string url, bool expected) =>
        ClubShell.Core.Updates.UpdateDownloader.IsServerOrigin(url, "https://club.example.uz/api/v1").Should().Be(expected);

    /// <summary>A release the club server keeps a copy of names its packages by path: they are on the club server.</summary>
    [Theory]
    [InlineData("/stable/1.0.23/ClubShell-1.0.23.msi", "https://club.example.uz/stable/1.0.23/ClubShell-1.0.23.msi")]
    [InlineData("https://github.com/acme/club-shell/releases/download/v1.0.23/a.msi", "https://github.com/acme/club-shell/releases/download/v1.0.23/a.msi")]
    [InlineData("//evil.example/a.msi", "//evil.example/a.msi")]
    public void A_package_path_is_on_the_club_server(string url, string expected)
    {
        var resolved = ClubShell.Core.Updates.UpdateDownloader.ResolveUrl(url, "https://club.example.uz/api/v1");
        resolved.Should().Be(expected);
        ClubShell.Core.Updates.UpdateDownloader.IsServerOrigin(resolved, "https://club.example.uz/api/v1").Should().Be(url.StartsWith("/s", StringComparison.Ordinal));
    }
}
