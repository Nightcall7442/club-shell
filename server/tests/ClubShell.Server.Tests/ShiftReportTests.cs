using System.Text.Json;
using static ClubShell.Server.Tests.Staff;

namespace ClubShell.Server.Tests;

/// <summary>
/// The shift's full report (D-116, <c>GET /admin/shift/{id}/report</c>): the Z (or the live X) with the drawer's difference,
/// every desk top-up with its client, method and bonus (a cancelled one marked), what was given back (a desk end's unused
/// time, a top-up cancel, a bar void, a guest payout), the seats, the goods sold net of voided sales, the write-offs and the
/// whole feed oldest first; the owner's own operations stay out of it and are counted apart for the owner only. Who reads
/// which shift is the feed's rule. The seeded tiers: 5 % from 5 000 000.
/// </summary>
public sealed class ShiftReportTests(ServerFixture server) : LedgerCheckedTest(server), IClassFixture<ServerFixture>
{
    private void Tick() => Server.Clock.Advance(TimeSpan.FromSeconds(1));

    private static List<JsonElement> List(JsonElement report, string key) => [.. report.GetProperty(key).EnumerateArray()];

    [Fact]
    public async Task A_closed_shift_reports_its_money_by_method_top_ups_refunds_bar_and_difference()
    {
        var owner = await LoginAsync(Server, OwnerPin);
        var cashier = await LoginAsync(Server, CashierPin);
        Tick();
        var shiftId = await FreshShiftAsync(Server, cashier, openingCash: 100_000);
        var alice = await Players.CreateAsync(Server, balance: 0);
        var bob = await Players.CreateAsync(Server, balance: 0);
        var debtor = await Players.CreateAsync(Server, balance: -300_000);
        var cola = await Bar.ProductAsync(Server, owner, 150_000, null, title: "Cola R");
        var chips = await Bar.ProductAsync(Server, owner, 80_000, null, title: "Chips R");

        Tick();
        var top = await ExpectAsync(Server, 200, HttpMethod.Post, "/wallet/topup", cashier, new { userId = alice.Id, amount = 6_000_000, method = "cash" });
        Assert.Equal(300_000, Amount(top.GetProperty("bonus")));
        Tick();
        var wrong = (await ExpectAsync(Server, 200, HttpMethod.Post, "/wallet/topup", cashier, new { userId = bob.Id, amount = 400_000, method = "payme" }))
            .GetProperty("transaction").GetProperty("id").GetGuid();
        Tick();
        await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/topup/cancel", cashier, new { transactionId = wrong, reasonCode = "wrongClient", note = "не тот" }, Guid.NewGuid());
        Tick();
        await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/topup", cashier, new { userId = debtor.Id, amount = 300_000, method = "card", settleDebt = true });
        Tick();
        await Bar.SoldAsync(Server, cashier, Bar.Sale(Guid.NewGuid(), 380_000, "cash", null, null, (cola, 2), (chips, 1)));
        Tick();
        var voided = await Bar.CashAsync(Server, cashier, chips, 80_000, method: "click");
        Tick();
        await Bar.VoidAsync(Server, cashier, voided, "returned");
        Tick();
        await RawExpectAsync(Server, 200, HttpMethod.Post, "/shift/cash", cashier, new { kind = "out", amount = 50_000, reasonCode = "collection" }, Guid.NewGuid());
        // The owner's own top-up while the shift runs (D-101): not the cashier's.
        Tick();
        await ExpectAsync(Server, 200, HttpMethod.Post, "/wallet/topup", owner, new { userId = bob.Id, amount = 700_000, method = "cash" });

        // Expected: 100 000 + 6 000 000 cash + 380 000 bar cash − 50 000 = 6 430 000; counted 1 000 short.
        Tick();
        Assert.Equal(6_430_000, await ExpectedCashAsync(Server, cashier));
        var live = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", cashier);
        Assert.True(live.GetProperty("open").GetBoolean());
        Assert.Equal((6_430_000L, JsonValueKind.Null), (live.GetProperty("expectedCash").GetInt64(), live.GetProperty("difference").ValueKind));
        Tick();
        await ExpectAsync(Server, 200, HttpMethod.Post, "/shift/close", cashier, new { closingCash = 6_429_000 });

        var r = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", owner);
        Assert.False(r.GetProperty("open").GetBoolean());
        Assert.Equal((shiftId, "Кассир Азиз", 100_000L, 6_429_000L), (r.GetProperty("shift").GetProperty("id").GetGuid(), r.GetProperty("shift").GetProperty("closedBy").GetString(),
            r.GetProperty("shift").GetProperty("openingCash").GetInt64(), r.GetProperty("shift").GetProperty("closingCash").GetInt64()));
        Assert.Equal((6_430_000L, -1_000L), (r.GetProperty("expectedCash").GetInt64(), r.GetProperty("difference").GetInt64()));

        // Money by method: the Z (the payme top-up netted out by its cancel, the owner's cash nowhere).
        var totals = r.GetProperty("totals");
        var byMethod = totals.GetProperty("topUpByMethod");
        Assert.Equal((6_000_000L, 300_000L, 0L, 50_000L), (byMethod.GetProperty("cash").GetInt64(), byMethod.GetProperty("card").GetInt64(),
            byMethod.GetProperty("payme").GetInt64(), totals.GetProperty("cashOut").GetInt64()));
        Assert.Equal((380_000L, 0L), (totals.GetProperty("shopByMethod").GetProperty("cash").GetInt64(), totals.GetProperty("shopByMethod").GetProperty("click").GetInt64()));

        // Top-ups: who, how much, method, bonus; the cancelled one marked; the debt payment's purpose.
        var topUps = List(r, "topUps");
        Assert.Equal(3, topUps.Count);
        Assert.Equal((alice.Username, 6_000_000L, "cash", 300_000L, "topUp", false, "Кассир Азиз"), (topUps[0].GetProperty("client").GetProperty("username").GetString(),
            topUps[0].GetProperty("amount").GetInt64(), topUps[0].GetProperty("method").GetString(), topUps[0].GetProperty("bonus").GetInt64(),
            topUps[0].GetProperty("purpose").GetString(), topUps[0].GetProperty("cancelled").GetBoolean(), topUps[0].GetProperty("staffName").GetString()));
        Assert.Equal((bob.Id, "payme", true), (topUps[1].GetProperty("client").GetProperty("id").GetGuid(), topUps[1].GetProperty("method").GetString(),
            topUps[1].GetProperty("cancelled").GetBoolean()));
        Assert.Equal(("debt", "card", 0L), (topUps[2].GetProperty("purpose").GetString(), topUps[2].GetProperty("method").GetString(), topUps[2].GetProperty("bonus").GetInt64()));

        // Refunds: the top-up taken back by its method with the reason, the void by the sale's method.
        var refunds = List(r, "refunds");
        Assert.Equal(["topUpCancel", "shopVoid"], refunds.Select(x => x.GetProperty("kind").GetString()));
        Assert.Equal((400_000L, "payme", "wrongClient", "не тот", bob.Id), (refunds[0].GetProperty("amount").GetInt64(), refunds[0].GetProperty("method").GetString(),
            refunds[0].GetProperty("reasonCode").GetString(), refunds[0].GetProperty("note").GetString(), refunds[0].GetProperty("client").GetProperty("id").GetGuid()));
        Assert.Equal((80_000L, "click", "returned"), (refunds[1].GetProperty("amount").GetInt64(), refunds[1].GetProperty("method").GetString(),
            refunds[1].GetProperty("reasonCode").GetString()));

        // The bar: two sales, one void; the goods of the sale that stands, by sum.
        var bar = r.GetProperty("bar");
        Assert.Equal((2, 1, 460_000L, 80_000L), (bar.GetProperty("sales").GetInt32(), bar.GetProperty("voids").GetInt32(), bar.GetProperty("sold").GetInt64(),
            bar.GetProperty("voided").GetInt64()));
        Assert.Equal(["Cola R:2:300000", "Chips R:1:80000"], bar.GetProperty("items").EnumerateArray()
            .Select(i => $"{i.GetProperty("title").GetString()}:{i.GetProperty("qty").GetInt32()}:{i.GetProperty("total").GetInt64()}"));

        // The feed of the whole shift, oldest first, the owner's top-up not in it; the owner's operations counted apart.
        var kinds = List(r, "operations").Select(o => o.GetProperty("kind").GetString()).ToList();
        Assert.Equal(["shiftOpen", "topUp", "topUp", "topUpCancel", "debtPaid", "shopSale", "shopSale", "shopVoid", "cashOut", "shiftClose"], kinds);
        Assert.Equal(6_430_000, List(r, "operations").Where(o => o.GetProperty("kind").GetString() != "shiftClose").Sum(o => o.GetProperty("drawer").GetInt64()));
        var ownerOps = r.GetProperty("ownerOps");
        Assert.Equal((1, 700_000L), (ownerOps.GetProperty("count").GetInt32(), ownerOps.GetProperty("topUps").GetInt64()));
        Assert.Empty(List(r, "writeOffs"));

        // A cashier reads the last closed shift, without the owner's operations.
        var asCashier = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", cashier);
        Assert.Equal(JsonValueKind.Null, asCashier.GetProperty("ownerOps").ValueKind);
        Assert.Equal(-1_000, asCashier.GetProperty("difference").GetInt64());
    }

    [Fact]
    public async Task Seats_refunds_and_payouts_and_write_offs_are_in_the_report()
    {
        var owner = await LoginAsync(Server, OwnerPin);
        var cashier = await LoginAsync(Server, CashierPin);
        Tick();
        var shiftId = await FreshShiftAsync(Server, cashier);
        var seatPc = await TestAgent.CreateAsync(Server);
        var guestPc = await TestAgent.CreateAsync(Server);
        var member = await Players.CreateAsync(Server, balance: 0);
        var debtor = await Players.CreateAsync(Server, balance: -200_000);
        Tick();
        await ExpectAsync(Server, 201, HttpMethod.Post, "/sessions", cashier,
            new { pcId = seatPc.PcId, userId = member.Id, tariffId = Players.Standard, minutes = 60, payment = new { amount = 1_200_000, method = "cash" } });
        Tick();
        var guestId = (await DeskGuests.SeatAsync(Server, cashier, guestPc.PcId)).GetProperty("user").GetProperty("id").GetGuid();
        Tick();
        var payable = Amount((await ExpectAsync(Server, 200, HttpMethod.Post, "/sessions/end", cashier, new { pcId = guestPc.PcId })).GetProperty("payable"));
        Tick();
        await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/payout", cashier, new { userId = guestId, amount = payable }, Guid.NewGuid());
        Tick();
        await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/write-off", owner, new { userId = debtor.Id, amount = 200_000, reason = "тест" }, Guid.NewGuid());
        var cashierWriteOff = await Players.CreateAsync(Server, balance: -100_000);
        await Players.ScalarAsync<int>(Server, "UPDATE staff SET debt_write_off = true WHERE name = 'Кассир Азиз' RETURNING 1");
        Tick();
        await RawExpectAsync(Server, 200, HttpMethod.Post, "/wallet/write-off", cashier, new { userId = cashierWriteOff.Id, amount = 100_000, reason = "ПК выключили" }, Guid.NewGuid());
        await Players.ScalarAsync<int>(Server, "UPDATE staff SET debt_write_off = false WHERE name = 'Кассир Азиз' RETURNING 1");

        var r = await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{shiftId}/report", cashier);
        var s = r.GetProperty("sessions");
        Assert.Equal((2, 1, 1, 1, 0), (s.GetProperty("opened").GetInt32(), s.GetProperty("guests").GetInt32(), s.GetProperty("members").GetInt32(),
            s.GetProperty("ended").GetInt32(), s.GetProperty("postpaid").GetInt32()));
        var totals = r.GetProperty("totals");
        Assert.Equal((totals.GetProperty("sessions").GetInt64(), totals.GetProperty("refunds").GetInt64()), (s.GetProperty("charged").GetInt64(), s.GetProperty("refunded").GetInt64()));
        Assert.Equal(s.GetProperty("charged").GetInt64() - s.GetProperty("refunded").GetInt64(), s.GetProperty("net").GetInt64());

        // The seats' payments are top-ups «за сеанс»; the guest's unused time back to the balance, then the cash to the guest.
        Assert.Equal(["session", "session"], List(r, "topUps").Select(t => t.GetProperty("purpose").GetString()));
        var refunds = List(r, "refunds");
        Assert.Equal(["session", "payout"], refunds.Select(x => x.GetProperty("kind").GetString()));
        Assert.Equal((payable, "balance", guestId), (refunds[0].GetProperty("amount").GetInt64(), refunds[0].GetProperty("method").GetString(),
            refunds[0].GetProperty("client").GetProperty("id").GetGuid()));
        Assert.Equal((payable, "cash"), (refunds[1].GetProperty("amount").GetInt64(), refunds[1].GetProperty("method").GetString()));

        // The cashier's write-off is the shift's; the owner's is the owner's own (D-101).
        var writeOff = Assert.Single(List(r, "writeOffs"));
        Assert.Equal((100_000L, "ПК выключили", cashierWriteOff.Id), (writeOff.GetProperty("amount").GetInt64(), writeOff.GetProperty("reason").GetString(),
            writeOff.GetProperty("client").GetProperty("id").GetGuid()));
        Assert.DoesNotContain(List(r, "operations"), o => o.GetProperty("kind").GetString() == "topUp");
        await ExpectAsync(Server, 200, HttpMethod.Post, "/sessions/end", cashier, new { pcId = seatPc.PcId });
    }

    [Fact]
    public async Task Who_reads_which_report_is_the_feeds_rule()
    {
        var owner = await LoginAsync(Server, OwnerPin);
        var cashier = await LoginAsync(Server, CashierPin);
        var older = await FreshShiftAsync(Server, cashier);
        Tick();
        var last = await FreshShiftAsync(Server, cashier);
        Tick();
        var open = await FreshShiftAsync(Server, cashier);

        Contract.AssertError(await RawExpectAsync(Server, 403, HttpMethod.Get, $"/shift/{older}/report", cashier), "forbidden", "ownerOnly");
        await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{older}/report", owner);
        await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{last}/report", cashier);
        Assert.True((await RawExpectAsync(Server, 200, HttpMethod.Get, $"/shift/{open}/report", cashier)).GetProperty("open").GetBoolean());
        Assert.Equal("shift", (await RawExpectAsync(Server, 404, HttpMethod.Get, $"/shift/{Guid.NewGuid()}/report", owner))
            .GetProperty("error").GetProperty("details").GetProperty("what").GetString());
        Assert.Equal(("shiftId", "format"), Bar.Details(await RawExpectAsync(Server, 400, HttpMethod.Get, "/shift/nope/report", owner)));
        await RawExpectAsync(Server, 401, HttpMethod.Get, $"/shift/{open}/report", null);
    }
}
