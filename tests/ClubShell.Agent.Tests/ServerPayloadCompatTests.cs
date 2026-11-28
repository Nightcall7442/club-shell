using System.Text.Json;
using System.Text.Json.Nodes;
using ClubShell.Contracts.Ipc;
using ClubShell.Contracts.Pcs;
using ClubShell.Contracts.Serialization;
using ClubShell.Contracts.Sessions;
using ClubShell.Contracts.Users;
using ClubShell.Core.Configuration;
using PlaySession = ClubShell.Contracts.Sessions.Session;

namespace ClubShell.Agent.Tests;

/// <summary>
/// D-111: what a 1.0.32 club server sends the Agent — the sign-in with <c>birthDate</c> (D-107) and <c>bonus</c> (D-106),
/// the agent config with <c>session.warningMinutes</c> (D-109) and <c>offline.minorCurfew</c> (D-108) — is read, and so
/// is what a newer server may add (unknown members are skipped, never a failed sign-in or an Agent without its config).
/// The date reaches the Shell unchanged, so the Shell knows whether to ask for it.
/// </summary>
public sealed class ServerPayloadCompatTests
{
    /// <summary>A 1.0.32 <c>POST /auth/login</c> answer, plus members a later server might add.</summary>
    private const string Login = """
        {
          "user": {
            "id": "0195f5d8-3c1a-7a4e-9d1b-2f7c0e6a1b20", "username": "timur", "displayName": "Тимур", "avatarUrl": null,
            "role": "member", "balance": { "amount": 50000000, "currency": "UZS" }, "level": 0, "points": 0,
            "createdAt": "2026-11-01T10:00:00.000Z", "lastSeenAt": "2026-11-28T13:59:00.000Z", "locale": "ru",
            "flags": ["pinSet"], "bonus": { "amount": 49958300, "currency": "UZS" }, "birthDate": "2001-05-17",
            "age": 25, "minor": false, "gender": "male", "somethingNew": { "nested": [1, 2, 3] }
          },
          "session": null,
          "accessToken": "user-token", "refreshToken": "refresh", "expiresAt": "2026-11-29T14:00:00.000Z",
          "offlineHash": null, "handoffSessionId": null, "futureField": "x"
        }
        """;

    [Fact]
    public void A_1_0_32_sign_in_is_read_with_the_date_of_birth_and_the_bonus_and_unknown_members_skipped()
    {
        var auth = JsonDefaults.DeserializeRequired<AuthResponse>(System.Text.Encoding.UTF8.GetBytes(Login));
        auth.User.BirthDate.Should().Be("2001-05-17");
        auth.User.Bonus!.Value.Amount.Should().Be(49_958_300);
        auth.User.Role.Should().Be(UserRole.Member);

        // What the Shell gets (auth.login): the date as the server gave it, so it asks only when there is none.
        var ipc = JsonNode.Parse(JsonDefaults.Serialize(new AuthLoginResponse(auth.User, auth.Session, auth.ExpiresAt, ConnectivityState.Online)))!;
        ipc["user"]!["birthDate"]!.GetValue<string>().Should().Be("2001-05-17");

        var without = JsonNode.Parse(Login)!;
        without["user"]!.AsObject().Remove("birthDate");
        var old = JsonDefaults.DeserializeRequired<AuthResponse>(System.Text.Encoding.UTF8.GetBytes(without.ToJsonString()));
        old.User.BirthDate.Should().BeNull();
        JsonNode.Parse(JsonDefaults.Serialize(old.User))!.AsObject().ContainsKey("birthDate").Should().BeFalse();
    }

    [Fact]
    public void A_1_0_32_session_and_quote_are_read_with_unknown_members_skipped()
    {
        var session = JsonDefaults.DeserializeRequired<PlaySession>("""
            {
              "id": "0195f5d8-3c1a-7a4e-9d1b-2f7c0e6a1b21", "pcId": "0195f5d8-3c1a-7a4e-9d1b-2f7c0e6a1b22",
              "userId": "0195f5d8-3c1a-7a4e-9d1b-2f7c0e6a1b20", "tariffId": "0195f5d8-3c1a-7a4e-9d1b-2f7c0e6a1b23",
              "state": "active", "isPrepaid": true, "startedAt": "2026-11-28T14:00:00.000Z", "endsAt": "2026-11-28T15:00:00.000Z",
              "secondsLeft": 3600, "secondsUsed": 0, "pausedAt": null, "warningsSent": [], "curfewAt": "2026-11-28T17:00:00.000Z"
            }
            """u8);
        session.SecondsLeft.Should().Be(3600);

        var quote = JsonDefaults.DeserializeRequired<SessionQuote>("""
            { "minutes": 60, "base": { "amount": 1500000, "currency": "UZS" }, "total": { "amount": 1500000, "currency": "UZS" },
              "dayPct": 100, "discountPct": 0, "discountReason": null, "package": false, "bonusPart": { "amount": 1500000, "currency": "UZS" } }
            """u8);
        quote.Total.Amount.Should().Be(1_500_000);
    }

    [Fact]
    public async Task A_1_0_32_agent_config_applies_with_the_warning_marks_and_the_curfew_and_unknown_keys_skipped()
    {
        var dir = Directory.CreateTempSubdirectory("clubshell-cfg-");
        try
        {
            var options = new SettingsLoaderOptions
            {
                ConfigPath = Path.Combine(dir.FullName, "agent.json"),
                DefaultsPath = Path.Combine(dir.FullName, "missing.default.json"),
                CreateConfigIfMissing = false,
                Watch = false,
                EnvironmentOverride = new Dictionary<string, string?>(),
            };

            // The PC's agent.json as an earlier installer wrote it: the old marks, which the server's list replaces.
            await File.WriteAllTextAsync(options.ConfigPath, new JsonObject
            {
                ["paths"] = new JsonObject { ["programData"] = dir.FullName },
                ["session"] = new JsonObject { ["warningMinutes"] = new JsonArray(15, 12, 9, 6, 3, 1) },
            }.ToJsonString());
            using var session = JsonDocument.Parse("""{ "heartbeatSec": 30, "graceSec": 60, "warningMinutes": [10, 7, 5], "somethingNew": true }""");
            using var offline = JsonDocument.Parse("""
                { "maxOfflineMinutes": 240,
                  "minorCurfew": { "enabled": true, "minorAge": 18, "from": "22:00", "to": "06:00", "zone": "Asia/Tashkent" },
                  "somethingNew": { "a": 1 } }
                """);
            var config = new AgentServerConfig(12, "PC-07", "vip", 7, Session: session.RootElement.Clone(), Offline: offline.RootElement.Clone());

            using var loader = new SettingsLoader(options);
            await loader.LoadAsync(CancellationToken.None);
            var applied = loader.ApplyServerOverrides(config);

            applied.Session.EffectiveWarningMinutes().Should().Equal(10, 7, 5, 1);
            applied.Offline.MaxOfflineMinutes.Should().Be(240);
            applied.Offline.MinorCurfew.Enabled.Should().BeTrue();
            (applied.Offline.MinorCurfew.From, applied.Offline.MinorCurfew.To, applied.Offline.MinorCurfew.MinorAge).Should().Be(("22:00", "06:00", 18));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
