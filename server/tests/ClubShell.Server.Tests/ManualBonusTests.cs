using System.Text.Json;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// A bonus credited by hand at the desk (D-129, <c>POST /admin/wallet/bonus</c>): on the bonus account, with a reason, no
/// money — the drawer, the cash and «Принято за смену» stay the same; X/Z, the shift report and the period reports show it
/// in «Бонусов начислено» and apart as «вручную». The owner always (the owner's own operation, D-101: in no shift); a
/// cashier only once the owner allows it, up to the owner's cap of one operation. Taken back with <c>withdraw</c>, never
/// below zero. Once per <c>Idempotency-Key</c>.
/// </summary>
public sealed class ManualBonusTests(ServerFixture server) : LedgerCheckedTest(server), IClassFixture<ServerFixture>
{
    private void Tick() => Server.Clock.Advance(TimeSpan.FromSeconds(1));

    private static object Body(Guid userId, long amount, string reason = "компенсация", bool? withdraw = null) =>
        new { userId, amount, reason, withdraw };

    private static string Reason(JsonElement error) => error.GetProperty("error").GetProperty("details").GetProperty("reason").GetString()!;

    private Task<JsonElement> AllowCashierAsync(string owner, bool allowed, long? limit) =>
        ExpectAsync(Server, 200, HttpMethod.Patch, "/club", owner,
            new { limits = new { minorAge = 18, minorCurfew = "22:00", cashierManualBonus = allowed, cashierManualBonusLimit = limit } });

    [Fact]
    public async Task The_owner_credits_a_bonus_by_hand_out_of_the_cashiers_shift_and_takes_it_back()
    {
        var owner = await LoginAsync(Server, OwnerPin);
        var cashier = await LoginAsync(Server, CashierPin);
        Tick();
        await FreshShiftAsync(Server, cashier, openingCash: 100_000);
        var player = await Players.CreateAsync(Server, balance: 2_000_000);
        var before = await Bar.XAsync(Server, cashier);
        var takenBefore = (await RawExpectAsync(Server, 200, HttpMethod.Get, "/shift/operations", cashier)).GetProperty("today").GetProperty("taken").GetInt64();

        // A reason is required; the amount is positive.
        Assert.Equal(400, (await RawAsync(Server, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 500_000, " "), Guid.NewGuid())).Status);
        Assert.Equal(400, (await RawAsync(Server, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 0), Guid.NewGuid())).Status);
        // The key is required, as on every money route beyond the contract.
        Assert.Equal(400, (await RawAsync(Server, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 500_000))).Status);

        Tick();
        var key = Guid.NewGuid();
        var done = await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 500_000, "подарок"), key);
        Assert.Equal((2_000_000L, 500_000L), (Amount(done.GetProperty("balance")), Amount(done.GetProperty("bonusBalance"))));
        var tx = done.GetProperty("transaction");
        Assert.Equal(("bonus", true, "Бонус вручную: подарок"), (tx.GetProperty("type").GetString(), tx.GetProperty("bonus").GetBoolean(), tx.GetProperty("description").GetString()));
        Assert.Equal((2_000_000L, 500_000L), (await Players.BalanceAsync(Server, player.Id), await Players.BonusAsync(Server, player.Id)));

        // The same key replays the answer, it is not credited twice.
        var (_, again, replayed) = await RawAsync(Server, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 500_000, "подарок"), key);
        Assert.True(replayed);
        Assert.Equal(tx.GetProperty("id").GetGuid(), again.GetProperty("transaction").GetProperty("id").GetGuid());
        Assert.Equal(500_000L, await Players.BonusAsync(Server, player.Id));

        // The ledger row: the bonus account, no method, the owner's own operation (no shift), its meta.
        var id = tx.GetProperty("id").GetGuid();
        Assert.Equal("bonus||true|true|manualBonus|подарок|Владелец", await Players.ScalarAsync<string>(Server,
            """
            SELECT account || '|' || coalesce(method, '') || '|' || owner_op::text || '|' || (shift_id IS NULL)::text || '|' || (meta ->> 'kind') || '|'
                   || (meta ->> 'reason') || '|' || (meta ->> 'staff')
            FROM ledger_entries WHERE id = @id
            """, new { id }));

        // Journaled with the client, the amount and the reason, as the owner's own.
        Assert.Equal($"{player.Id}|500000|подарок|True", await Players.ScalarAsync<string>(Server,
            "SELECT user_id || '|' || amount || '|' || (meta ->> 'reason') || '|' || CASE WHEN owner_op THEN 'True' ELSE 'False' END FROM audit_entries WHERE action = 'manualBonus' AND user_id = @Id",
            new { player.Id }));

        // Not the cashier's: X, the drawer and «Принято за смену» do not move.
        var x = await Bar.XAsync(Server, cashier);
        Assert.Equal((before.GetProperty("bonuses").GetInt64(), 0L, before.GetProperty("topUpCash").GetInt64()),
            (x.GetProperty("bonuses").GetInt64(), x.GetProperty("manualBonuses").GetInt64(), x.GetProperty("topUpCash").GetInt64()));
        Assert.Equal(100_000, await ExpectedCashAsync(Server, cashier));
        Assert.Equal(takenBefore, (await RawExpectAsync(Server, 200, HttpMethod.Get, "/shift/operations", cashier)).GetProperty("today").GetProperty("taken").GetInt64());

        // The client card's history has the row on the bonus account.
        var history = (await RawExpectAsync(Server, 200, HttpMethod.Get, $"/clients/{player.Id}/transactions", owner)).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(history, h => h.GetProperty("description").GetString() == "Бонус вручную: подарок" && h.GetProperty("bonus").GetBoolean());

        // Taken back, never below zero.
        Tick();
        var tooMuch = await RawExpectAsync(Server, 402, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 600_000, "ошибка", withdraw: true), Guid.NewGuid());
        Assert.Equal("bonus", tooMuch.GetProperty("error").GetProperty("details").GetProperty("account").GetString());
        Assert.Equal(500_000L, await Players.BonusAsync(Server, player.Id));
        Tick();
        var back = await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 200_000, "ошибка", withdraw: true), Guid.NewGuid());
        Assert.Equal((2_000_000L, 300_000L), (Amount(back.GetProperty("balance")), Amount(back.GetProperty("bonusBalance"))));
        Assert.Equal(("adjustment", -200_000L, "Списание бонусов вручную: ошибка"),
            (back.GetProperty("transaction").GetProperty("type").GetString(), Amount(back.GetProperty("transaction").GetProperty("amount")),
                back.GetProperty("transaction").GetProperty("description").GetString()));
        Assert.Equal((2_000_000L, 300_000L), (await Players.BalanceAsync(Server, player.Id), await Players.BonusAsync(Server, player.Id)));

        // The period reports count the owner's too (D-101).
        var totals = (await RawExpectAsync(Server, 200, HttpMethod.Get, "/reports?days=1", owner)).GetProperty("totals");
        Assert.True(totals.GetProperty("manualBonuses").GetInt64() >= 500_000);
        Assert.True(totals.GetProperty("manualBonusWithdrawn").GetInt64() >= 200_000);
        Assert.True(totals.GetProperty("bonuses").GetInt64() >= totals.GetProperty("manualBonuses").GetInt64());
    }

    [Fact]
    public async Task A_cashier_credits_only_once_allowed_up_to_the_owners_cap_and_x_z_and_the_shift_report_show_it()
    {
        var owner = await LoginAsync(Server, OwnerPin);
        var cashier = await LoginAsync(Server, CashierPin);
        Tick();
        var shiftId = await FreshShiftAsync(Server, cashier, openingCash: 100_000);
        var player = await Players.CreateAsync(Server, balance: 0);

        // Off by default, with a 50 000 сум cap ready.
        var limits = (await ExpectAsync(Server, 200, HttpMethod.Get, "/club", cashier)).GetProperty("limits");
        Assert.Equal((false, 5_000_000L), (limits.GetProperty("cashierManualBonus").GetBoolean(), limits.GetProperty("cashierManualBonusLimit").GetInt64()));
        var denied = await RawExpectAsync(Server, 403, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 100_000), Guid.NewGuid());
        Assert.Equal("ownerOnly", Reason(denied));
        Assert.Equal(403, (await RawAsync(Server, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 100_000, withdraw: true), Guid.NewGuid())).Status);

        // A wrong value of the switch or the cap is refused.
        Assert.Equal(400, (await RawAsync(Server, HttpMethod.Patch, "/club", owner,
            new { limits = new { minorAge = 18, minorCurfew = "22:00", cashierManualBonusLimit = -1 } })).Status);

        await AllowCashierAsync(owner, true, 1_000_000);
        try
        {
            var over = await RawExpectAsync(Server, 400, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 1_000_100), Guid.NewGuid());
            Assert.Equal(("amount", "limit", 1_000_000L), (over.GetProperty("error").GetProperty("details").GetProperty("field").GetString(), Reason(over),
                Amount(over.GetProperty("error").GetProperty("details").GetProperty("limit"))));

            Tick();
            await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 1_000_000, "компенсация: завис ПК"), Guid.NewGuid());
            Tick();
            await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 400_000, "ошибся", withdraw: true), Guid.NewGuid());
            Assert.Equal((0L, 600_000L), (await Players.BalanceAsync(Server, player.Id), await Players.BonusAsync(Server, player.Id)));

            // A tier bonus of a real top-up besides: 5 % of 5 000 000.
            Tick();
            await ExpectAsync(Server, 200, HttpMethod.Post, "/wallet/topup", cashier, new { userId = player.Id, amount = 5_000_000, method = "card" });

            // The owner's cap 0 — no cap.
            await AllowCashierAsync(owner, true, 0);
            Tick();
            await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 3_000_000, "подарок"), Guid.NewGuid());

            // X: «Бонусов начислено» has them, «из них вручную» apart; no cash, no drawer.
            var x = await Bar.XAsync(Server, cashier);
            Assert.Equal((250_000L + 4_000_000L, 4_000_000L, 2, 400_000L),
                (x.GetProperty("bonuses").GetInt64(), x.GetProperty("manualBonuses").GetInt64(), x.GetProperty("manualBonusCount").GetInt32(),
                    x.GetProperty("manualBonusWithdrawn").GetInt64()));
            Assert.Equal((0L, 5_000_000L), (x.GetProperty("topUpCash").GetInt64(), x.GetProperty("topUpOther").GetInt64()));
            Assert.Equal(100_000, await ExpectedCashAsync(Server, cashier));
            Assert.Equal(5_000_000L, (await RawExpectAsync(Server, 200, HttpMethod.Get, "/shift/operations", cashier)).GetProperty("today").GetProperty("taken").GetInt64());

            // The shift report: who, whom, how much, why.
            var report = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", cashier);
            var rows = report.GetProperty("manualBonuses").EnumerateArray().ToList();
            Assert.Equal(3, rows.Count);
            Assert.Equal((1_000_000L, false, "компенсация: завис ПК", "Кассир Азиз", player.Id),
                (rows[0].GetProperty("amount").GetInt64(), rows[0].GetProperty("withdraw").GetBoolean(), rows[0].GetProperty("reason").GetString(),
                    rows[0].GetProperty("staffName").GetString(), rows[0].GetProperty("client").GetProperty("id").GetGuid()));
            Assert.Equal((400_000L, true), (rows[1].GetProperty("amount").GetInt64(), rows[1].GetProperty("withdraw").GetBoolean()));
            Assert.DoesNotContain(report.GetProperty("operations").EnumerateArray(), o => o.GetProperty("amount").GetInt64() == 3_000_000);

            // The owner's own manual bonus while the shift runs is not in it, only in the owner's count.
            Tick();
            await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 700_000, "подарок"), Guid.NewGuid());
            var forOwner = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", owner);
            Assert.Equal(3, forOwner.GetProperty("manualBonuses").GetArrayLength());
            Assert.Equal(700_000L, forOwner.GetProperty("ownerOps").GetProperty("bonuses").GetInt64());

            // Z keeps the figures.
            Tick();
            await ExpectAsync(Server, 200, HttpMethod.Post, "/shift/close", cashier, new { closingCash = 100_000 });
            var closed = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", owner);
            Assert.Equal((4_000_000L, 400_000L), (closed.GetProperty("totals").GetProperty("manualBonuses").GetInt64(),
                closed.GetProperty("totals").GetProperty("manualBonusWithdrawn").GetInt64()));

            // Without an open shift a cashier may not (the owner still may).
            var shut = await RawExpectAsync(Server, 409, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 100_000), Guid.NewGuid());
            Assert.Equal("shiftClosed", Reason(shut));
            await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/bonus", owner, Body(player.Id, 100_000), Guid.NewGuid());

            // Switched off again: refused.
            await AllowCashierAsync(owner, false, null);
            await OpenShiftAsync(Server, cashier);
            Assert.Equal("ownerOnly", Reason(await RawExpectAsync(Server, 403, HttpMethod.Post, "/wallet/bonus", cashier, Body(player.Id, 100_000), Guid.NewGuid())));
        }
        finally
        {
            await AllowCashierAsync(owner, false, null);
        }
    }
}
