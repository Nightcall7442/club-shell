using System.Collections.Concurrent;
using ClubShell.Server.Admin;
using ClubShell.Server.Agents;
using ClubShell.Server.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// One club's bad data or slow receiver is its own trouble (D-137, D-138): absurd rule minutes are refused on save and tolerated
/// when stored, a club that fails does not stop the club minute, the health pass or the idle rules of the others, and a
/// receiver that never answers does not hold up another club's webhooks.
/// </summary>
public sealed class PerClubTests(WebhookServerFixture server) : IClassFixture<WebhookServerFixture>
{
    private const long Absurd = 1_000_000_000_000_000_000;

    [Theory]
    [InlineData("minutesLeft")]
    [InlineData("pcIdleMinutes")]
    public async Task Rule_minutes_beyond_a_day_are_refused(string kind)
    {
        var owner = await FirstOwnerAsync();
        object Body(long value) => new
        {
            automation = new[] { new { id = "r", name = "r", enabled = true, trigger = new { kind, value }, action = new { kind = "notifyOwner", text = "x" } } },
        };
        Assert.Equal(("automation[0].trigger.value", "max"),
            StaffAdminTests.Details(await RawExpectAsync(server, 400, HttpMethod.Patch, "/club", owner, Body(Absurd))));
        await RawExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, Body(1440));
        await RawExpectAsync(server, 200, HttpMethod.Patch, "/club", owner, new { automation = Array.Empty<object>() });
    }

    [Fact]
    public async Task Stored_absurd_minutes_do_not_fail_the_workers()
    {
        var clubId = await FirstClubIdAsync();
        await Players.ExecuteAsync(server,
            """
            INSERT INTO automation_rules (club_id, id, position, name, enabled, trigger, action)
            VALUES (@clubId, 'abs1', 900, 'a', true, jsonb_build_object('kind', 'minutesLeft', 'value', @v), '{"kind":"notifyOwner","text":"x"}'),
                   (@clubId, 'abs2', 901, 'b', true, jsonb_build_object('kind', 'pcIdleMinutes', 'value', @v), '{"kind":"notifyOwner","text":"x"}')
            """,
            new { clubId, v = Absurd });
        var automation = server.Services.GetRequiredService<AutomationService>();

        Assert.Equal(0, await automation.MinutesLeftAsync(clubId));
        Assert.Equal(0, await automation.IdleAsync([(clubId, Guid.NewGuid(), server.Clock.GetUtcNow().AddHours(-1))]));

        await Players.ExecuteAsync(server, "DELETE FROM automation_rules WHERE id IN ('abs1', 'abs2')", new { });
    }

    [Fact]
    public async Task A_club_that_fails_does_not_stop_the_others()
    {
        var bad = await FirstClubIdAsync();
        var good = await MultiClubSeedTests.AddClubAsync(server, "Good");
        var agent = await TestAgent.CreateAsync(server);
        var hot = await TestAgent.CreateAsync(server);
        await Players.ExecuteAsync(server, "UPDATE pcs SET club_id = @good WHERE id = @PcId", new { good, hot.PcId });
        for (var i = 1; i <= 3; i++)
        {
            await Players.ExecuteAsync(server,
                "INSERT INTO telemetry_events (club_id, pc_id, kind, at, received_at) SELECT club_id, id, 'pcOffline', @at, @at FROM pcs WHERE id = @PcId",
                new { hot.PcId, at = server.Clock.GetUtcNow().AddHours(-i) });
        }

        await Players.ExecuteAsync(server, "UPDATE clubs SET time_zone = 'No/Where', health_settings = '\"broken\"' WHERE id = @bad", new { bad });
        try
        {
            await server.Services.GetRequiredService<ClubTickWorker>().RunOnceAsync();
            await server.Services.GetRequiredService<HealthWorker>().RunOnceAsync();
        }
        finally
        {
            await Players.ExecuteAsync(server, "UPDATE clubs SET time_zone = 'Asia/Tashkent', health_settings = '{}' WHERE id = @bad", new { bad });
        }

        Assert.True(await Players.ScalarAsync<bool>(server, "SELECT banners_hash IS NOT NULL FROM clubs WHERE id = @good", new { good }));
        Assert.Equal(1, await Players.ScalarAsync<int>(server, "SELECT count(*)::int FROM health_tickets WHERE pc_id = @PcId", new { hot.PcId }));
    }

    [Fact]
    public async Task A_receiver_that_does_not_answer_holds_up_only_its_own_club()
    {
        var slow = await FirstClubIdAsync();
        var fast = await MultiClubSeedTests.AddClubAsync(server, "Fast");
        await using (var c = await server.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        {
            foreach (var (club, url) in new[] { (slow, "http://93.184.216.34/slow"), (fast, "http://93.184.216.34/fast") })
            {
                await Players.ExecuteAsync(server,
                    "INSERT INTO webhooks (club_id, id, position, url, events, enabled) VALUES (@club, 'h', 900, @url, ARRAY['lowStock'], true)", new { club, url });
            }

            // The slow club's backlog alone would fill a pass, and it is older.
            for (var i = 0; i < 60; i++)
            {
                await Webhooks.EnqueueAsync(c, null, slow, "lowStock", server.Clock.GetUtcNow().AddMinutes(-5), "x", new { i });
            }

            await Webhooks.EnqueueAsync(c, null, fast, "lowStock", server.Clock.GetUtcNow(), "x", new { });
        }

        var delivered = new TaskCompletionSource();
        var client = new StuckClient(delivered);
        using var stop = new CancellationTokenSource();
        using var worker = ActivatorUtilities.CreateInstance<WebhookWorker>(server.Services, client);
        var pass = worker.RunOnceAsync(stop.Token);

        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass);
        await Players.ExecuteAsync(server, "DELETE FROM webhook_outbox; DELETE FROM webhooks WHERE id = 'h'", new { });
    }

    [Fact]
    public async Task A_club_leaves_the_rest_of_its_rows_to_the_next_pass_when_its_time_is_up_and_a_failed_row_is_only_that_row()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var done = new ConcurrentQueue<(Guid, int)>();
        var handled = await PerClub.DrainAsync(
            new[] { (Club: a, N: 1), (Club: b, N: 1), (Club: a, N: 2), (Club: b, N: 2), (Club: b, N: 3) }, r => r.Club, 4, TimeSpan.FromSeconds(1),
            async (r, ct) =>
            {
                if (r.Club == a)
                {
                    await Task.Delay(1200, ct);
                }
                else if (r.N == 1)
                {
                    throw new UriFormatException("bad row");
                }

                done.Enqueue(r);
            },
            NullLogger.Instance, "Test", CancellationToken.None);

        Assert.Equal(3, handled);
        Assert.Equal([(a, 1)], done.Where(d => d.Item1 == a));
        Assert.Equal([(b, 2), (b, 3)], done.Where(d => d.Item1 == b));
    }

    /// <summary>With the club's code: other tests of this class add clubs.</summary>
    private async Task<string> FirstOwnerAsync()
    {
        var code = await Players.ScalarAsync<string>(server, "SELECT code FROM clubs ORDER BY created_at, id LIMIT 1");
        using var response = await server.Http.PostAsync("/api/v1/admin/login", JsonBody(new { pin = OwnerPin, clubCode = code }));
        return (await Players.ReadAsync(response, 200)).GetProperty("token").GetString()!;
    }

    private Task<Guid> FirstClubIdAsync() => Players.ScalarAsync<Guid>(server, "SELECT id FROM clubs ORDER BY created_at, id LIMIT 1");

    private sealed class StuckClient(TaskCompletionSource delivered) : WebhookClient
    {
        public override async Task<int> PostAsync(Uri url, string @event, string payload, CancellationToken cancellationToken)
        {
            if (url.AbsolutePath == "/slow")
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            delivered.TrySetResult();
            return 200;
        }
    }
}
