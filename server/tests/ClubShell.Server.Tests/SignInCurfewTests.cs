using System.Net.Http.Json;
using System.Text.Json;

namespace ClubShell.Server.Tests;

/// <summary>
/// D-111 (the 1.0.32 «Логин не работает» report): the minors' curfew (D-108) never keeps an account without a date of birth
/// off the PC — it signs in at any hour; only buying time in the forbidden hours is refused. A known minor in the forbidden
/// hours is refused the sign-in with the club's hours. The hours are the club's local ones (<c>clubs.time_zone</c>), not UTC.
/// </summary>
public sealed class SignInCurfewTests(LongClockServerFixture server) : LedgerCheckedTest(server), IClassFixture<LongClockServerFixture>
{
    [Fact]
    public async Task An_account_without_a_date_of_birth_signs_in_in_the_forbidden_hours()
    {
        var agent = await TestAgent.CreateAsync(Server);
        var old = await Players.CreateAsync(Server, birthDate: null);
        await Players.CurfewAsync(Server);
        try
        {
            var login = await agent.LoginAsync(old);
            Assert.Equal(old.Id, login.GetProperty("user").GetProperty("id").GetGuid());
            Assert.False(login.GetProperty("user").TryGetProperty("birthDate", out var none) && none.ValueKind != JsonValueKind.Null);

            // Only buying time is refused in the forbidden hours (never taken for an adult), not the sign-in.
            Assert.Equal(403, (await Players.StartAsync(agent, old, minutes: 60)).Status);
        }
        finally
        {
            await Players.ExecuteAsync(Server, "UPDATE clubs SET settings = settings - 'limits'");
        }
    }

    [Fact]
    public async Task A_minor_is_refused_the_sign_in_in_the_forbidden_hours_with_the_hours_an_adult_is_not()
    {
        var agent = await TestAgent.CreateAsync(Server);
        var minor = await Players.CreateAsync(Server, birthDate: Players.BornYearsAgo(Server, 15));
        var adult = await Players.CreateAsync(Server);
        await Players.CurfewAsync(Server, fromMinutes: -30, toMinutes: 90);
        try
        {
            var body = await LoginAsync(agent, minor, 403);
            var error = body.GetProperty("error");
            var details = error.GetProperty("details");
            Assert.Equal(("forbidden", "ageRestricted"), (error.GetProperty("code").GetString(), details.GetProperty("reason").GetString()));
            var hours = (details.GetProperty("from").GetString()!, details.GetProperty("to").GetString()!);
            Assert.Equal($"Несовершеннолетним нельзя играть с {hours.Item1} до {hours.Item2}", error.GetProperty("message").GetString());
            await LoginAsync(agent, adult, 200);
        }
        finally
        {
            await Players.ExecuteAsync(Server, "UPDATE clubs SET settings = settings - 'limits'");
        }
    }

    [Fact]
    public async Task The_forbidden_hours_are_club_local()
    {
        var agent = await TestAgent.CreateAsync(Server);
        var minor = await Players.CreateAsync(Server, birthDate: Players.BornYearsAgo(Server, 15));

        // An hour either side of now on the Tashkent clock (UTC+5): five hours away on a club kept in UTC.
        await Players.CurfewAsync(Server, fromMinutes: -60, toMinutes: 60);
        try
        {
            await Players.ExecuteAsync(Server, "UPDATE clubs SET time_zone = 'UTC'");
            await LoginAsync(agent, minor, 200);
            await Players.ExecuteAsync(Server, "UPDATE clubs SET time_zone = 'Asia/Tashkent'");
            await LoginAsync(agent, minor, 403);
        }
        finally
        {
            await Players.ExecuteAsync(Server, "UPDATE clubs SET settings = settings - 'limits', time_zone = 'Asia/Tashkent'");
        }
    }

    private static async Task<JsonElement> LoginAsync(TestAgent agent, TestPlayer player, int status)
    {
        using var response = await agent.PostAsync("/api/v1/auth/login", new { kind = "password", username = player.Username, password = Players.Password, pcId = agent.PcId, hwid = agent.Hwid });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(status == (int)response.StatusCode, $"login -> {(int)response.StatusCode} {body}");
        return body;
    }
}
