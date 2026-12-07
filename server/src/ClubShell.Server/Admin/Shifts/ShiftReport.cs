using System.Text.Json;
using ClubShell.Server.Auth;
using ClubShell.Server.Infrastructure;
using Dapper;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;

namespace ClubShell.Server.Admin;

/// <summary>
/// The full report of a shift (beyond the contract, D-116): what the X/Z sums and the operations feed already hold, laid out
/// for the owner's «tap the closed shift, see everything» — no new money rule.
/// </summary>
public static partial class ShiftEndpoints
{
    /// <summary>Journal actions the report reads: the feed's, the debt write-offs, the bonuses credited or taken back by hand (D-129).</summary>
    private static readonly string[] ReportActions = [.. FeedKinds.Where(k => k != "debtPaid"), "debtWriteOff", "manualBonus", "manualBonusWithdraw"];

    /// <summary>At most this many journal entries of one shift are read (a busy club books a few hundred a day).</summary>
    private const int ReportMaxRows = 5000;

    /// <summary>
    /// <c>GET /admin/shift/{shiftId}/report</c> (beyond the contract, D-116). Who reads which shift is the feed's rule: a
    /// cashier the open shift and the last closed one (else <c>403 ownerOnly</c>), the owner any; <c>404 shift</c>, <c>400
    /// shiftId format</c>. The answer: the shift; <c>totals</c> — its Z (saved at the close) or, open, the live X;
    /// <c>expectedCash</c> — the server's figure (saved at the close, else now); <c>difference</c> = counted − expected (null
    /// while open). From the shift's journal (<c>audit_entries.shift_id</c>), oldest first: <c>topUps</c> — every desk top-up
    /// with its client (login too), method, tier bonus credited (D-106), cashier and <c>purpose</c> (<c>topUp</c>,
    /// <c>session</c> — paid with a seat, <c>debt</c>, <c>correction</c> — the right amount of a D-91 correction, <c>api</c> —
    /// the club API key), <c>cancelled</c> once taken back (D-91); <c>refunds</c> — the money given back: a desk end's unused
    /// time to the balance (<c>session</c>, method <c>balance</c>), a top-up taken back (<c>topUpCancel</c>, with its bonus and
    /// the corrected amount), a bar void (<c>shopVoid</c>, the sale's method) and a guest's cash payout (<c>payout</c>), each
    /// with its journal id (<c>id</c>, the row of <c>operations</c>); <c>sessions</c> — seats opened, extended, ended and
    /// moved, how many were postpaid, packages, guests' and members' seats, and the Z's time money (<c>charged</c>,
    /// <c>refunded</c>, <c>net</c>, <c>bonusSpent</c>); <c>bar</c> — sales and voids (count, sum) and the goods sold, net of
    /// voided sales, by title (by sum, then quantity, then title by code point); <c>writeOffs</c> — debts written off in the
    /// shift; <c>manualBonuses</c> (D-129) — bonuses credited (or, <c>withdraw</c>, taken back) by hand: who, whom, how much,
    /// why; <c>ownerOps</c> (owner only, else null) — the owner's own operations made while the shift ran (D-101: in no shift,
    /// so in none of the above): how many, top-ups net of their cancels, the bar net of voids, payouts, bonuses by hand net of
    /// those taken back; <c>operations</c> —
    /// the feed's rows of the whole shift, oldest first (up to 5 000).
    /// </summary>
    private static async Task<IResult> ReportAsync(HttpContext context, string shiftId, NpgsqlDataSource db, TimeProvider clock)
    {
        var staff = context.Features.GetRequiredFeature<StaffContext>();
        var id = Guid.TryParse(shiftId, out var parsed) ? parsed : throw ApiException.Validation("shiftId", "format");
        var now = clock.GetUtcNow();
        await using var c = await db.OpenConnectionAsync();
        var shift = await c.QuerySingleOrDefaultAsync<ShiftRow>(
            $"SELECT {ShiftRow.Columns} FROM shifts WHERE id = @id AND club_id = @ClubId", new { id, staff.ClubId })
            ?? throw ApiException.NotFound("shift");
        if (!staff.IsOwner && shift.ClosedAt is not null)
        {
            var lastClosed = await c.ExecuteScalarAsync<Guid?>(
                "SELECT id FROM shifts WHERE club_id = @ClubId AND closed_at IS NOT NULL ORDER BY closed_at DESC, id DESC LIMIT 1", new { staff.ClubId });
            if (lastClosed != id)
            {
                throw ApiException.Forbidden("ownerOnly", "A cashier reads the open shift and the last closed one");
            }
        }

        var wire = shift.ToWire();
        var totals = wire.Totals ?? await TotalsAsync(c, null, id);
        var expected = shift.ExpectedCash ?? Expected(shift.OpeningCash, totals);

        var rows = (await c.QueryAsync<OperationRow>(
            """
            SELECT a.id, a.at, a.action, a.staff_id, a.staff_name, a.user_id, a.pc_id, a.amount, a.meta::text AS meta, a.owner_op,
                   u.display_name AS user_name, u.role AS user_role, u.username AS login, p.name AS pc_name,
                   CASE WHEN a.action = 'shopSale'
                        THEN EXISTS (SELECT 1 FROM shop_sales v WHERE v.void_of = (a.meta ->> 'saleId')::uuid)
                        WHEN a.action = 'topUp'
                        THEN EXISTS (SELECT 1 FROM audit_entries x
                                     WHERE x.club_id = a.club_id AND x.shift_id IS NOT DISTINCT FROM a.shift_id AND x.action = 'topUpCancel'
                                       AND x.meta ->> 'cancelOf' = a.meta ->> 'transactionId') END AS voided
            FROM audit_entries a LEFT JOIN users u ON u.id = a.user_id LEFT JOIN pcs p ON p.id = a.pc_id
            WHERE a.club_id = @ClubId AND a.shift_id = @id AND a.action = ANY(@actions)
            ORDER BY a.at, a.id
            LIMIT @take
            """,
            new { staff.ClubId, id, actions = ReportActions, take = ReportMaxRows })).ToList();

        List<AdminOperation> operations = [];
        List<AdminReportTopUp> topUps = [];
        List<AdminReportRefund> refunds = [];
        List<AdminReportWriteOff> writeOffs = [];
        List<AdminReportManualBonus> manualBonuses = [];
        int opened = 0, extended = 0, ended = 0, moved = 0, postpaid = 0, packages = 0, guests = 0;
        foreach (var row in rows)
        {
            using var doc = JsonDocument.Parse(row.Meta);
            var meta = doc.RootElement;
            string? Text(string key) => meta.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            long? Number(string key) => meta.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
            bool Flag(string key) => meta.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
            Guid? Uuid(string key) => Text(key) is { } s && Guid.TryParse(s, out var g) ? g : null;
            var client = row.UserId is { } userId && row.UserName is not null
                ? new AdminReportClient(userId, row.UserName, row.Login ?? "", row.UserRole ?? "member") : null;

            if (row.Action == "debtWriteOff")
            {
                writeOffs.Add(new AdminReportWriteOff(row.Id, row.At, client, row.Amount, Text("reason"), row.StaffName));
                continue;
            }

            if (row.Action is "manualBonus" or "manualBonusWithdraw")
            {
                manualBonuses.Add(new AdminReportManualBonus(row.Id, row.At, client, row.Amount, row.Action == "manualBonusWithdraw", Text("reason"), row.StaffName));
                continue;
            }

            if (row.Action == "topUp")
            {
                var purpose = Flag("forSession") ? "session" : Flag("debt") ? "debt" : Uuid("correctionOf") is not null ? "correction"
                    : row.StaffId is null ? "api" : "topUp";
                topUps.Add(new AdminReportTopUp(
                    row.Id, row.At, Uuid("transactionId"), client, row.Amount, Text("method") ?? "cash", Number("bonus") ?? 0, row.StaffName, purpose,
                    row.Voided ?? false, Uuid("correctionOf")));
                if (Flag("forSession"))
                {
                    continue;
                }
            }

            var op = row.ToWire();
            operations.Add(op);
            switch (op.Kind)
            {
                case "sessionOpen":
                    opened++;
                    postpaid += op.Prepaid == false ? 1 : 0;
                    packages += op.Package == true ? 1 : 0;
                    guests += op.Client?.Role == "guest" ? 1 : 0;
                    break;
                case "sessionExtend":
                    extended++;
                    packages += op.Package == true ? 1 : 0;
                    break;
                case "sessionEnd":
                    ended++;
                    if (op.Amount > 0)
                    {
                        refunds.Add(new AdminReportRefund(op.Id, op.At, "session", client, op.Pc?.Name, op.Amount, "balance", null, null, op.StaffName, null, null));
                    }

                    break;
                case "sessionMove":
                    moved++;
                    break;
                case "topUpCancel":
                    refunds.Add(new AdminReportRefund(
                        op.Id, op.At, "topUpCancel", client, null, op.Amount, Text("method") ?? "cash", op.ReasonCode, op.Note, op.StaffName,
                        Number("bonus") ?? 0, Number("correctedTo")));
                    break;
                case "shopVoid":
                    refunds.Add(new AdminReportRefund(
                        op.Id, op.At, "shopVoid", client, op.Pc?.Name, op.Amount, op.Method ?? "balance", op.ReasonCode, op.Note, op.StaffName, null, null));
                    break;
                case "payout":
                    refunds.Add(new AdminReportRefund(op.Id, op.At, "payout", client, op.Pc?.Name, op.Amount, "cash", null, null, op.StaffName, null, null));
                    break;
            }
        }

        var bar = await c.QuerySingleAsync<(int Sales, long Sold)>(
            "SELECT count(*)::int, coalesce(sum(total), 0)::bigint FROM shop_sales WHERE shift_id = @id AND kind = 'sale'", new { id });
        var items = (await c.QueryAsync<AdminReportItem>(
            """
            SELECT l.title AS "Title", sum(l.qty)::int AS "Qty", sum(l.qty * l.price)::bigint AS "Total"
            FROM shop_sale_lines l JOIN shop_sales s ON s.id = l.sale_id
            WHERE s.shift_id = @id AND s.kind = 'sale' AND NOT EXISTS (SELECT 1 FROM shop_sales v WHERE v.void_of = s.id)
            GROUP BY l.title
            ORDER BY 3 DESC, 2 DESC, l.title COLLATE "C"
            """,
            new { id })).ToList();

        AdminReportOwnerOps? ownerOps = null;
        if (staff.IsOwner)
        {
            ownerOps = await c.QuerySingleAsync<AdminReportOwnerOps>(
                """
                SELECT count(*)::int AS "Count",
                       (coalesce(sum(amount) FILTER (WHERE action = 'topUp'), 0) - coalesce(sum(amount) FILTER (WHERE action = 'topUpCancel'), 0))::bigint AS "TopUps",
                       (coalesce(sum(amount) FILTER (WHERE action = 'shopSale'), 0) - coalesce(sum(amount) FILTER (WHERE action = 'shopVoid'), 0))::bigint AS "Shop",
                       coalesce(sum(amount) FILTER (WHERE action = 'payout'), 0)::bigint AS "Payouts",
                       (coalesce(sum(amount) FILTER (WHERE action = 'manualBonus'), 0)
                        - coalesce(sum(amount) FILTER (WHERE action = 'manualBonusWithdraw'), 0))::bigint AS "Bonuses"
                FROM audit_entries
                WHERE club_id = @ClubId AND owner_op AND action = ANY(@actions) AND at >= @from AND at <= @to
                """,
                new { staff.ClubId, actions = ReportActions, from = shift.OpenedAt, to = shift.ClosedAt ?? now });
        }

        var sessions = new AdminReportSessions(
            opened, extended, ended, moved, postpaid, packages, guests, opened - guests, totals.Sessions, totals.Refunds, totals.Sessions - totals.Refunds, totals.BonusSpent);
        return AdminJson.Ok(new AdminShiftReport(
            wire, shift.ClosedAt is null, totals, expected, shift.ClosingCash is { } counted ? counted - expected : null, now,
            topUps, refunds, sessions, new AdminReportBar(bar.Sales, totals.ShopVoidCount, bar.Sold, totals.ShopVoids, items), writeOffs, manualBonuses, ownerOps, operations));
    }
}

/// <summary>The shift's full report (D-116): see <c>ShiftEndpoints.ReportAsync</c>. Amounts in tiyin.</summary>
public sealed record AdminShiftReport(
    AdminShift Shift, bool Open, AdminShiftTotals Totals, long ExpectedCash, long? Difference, DateTimeOffset At,
    IReadOnlyList<AdminReportTopUp> TopUps, IReadOnlyList<AdminReportRefund> Refunds, AdminReportSessions Sessions, AdminReportBar Bar,
    IReadOnlyList<AdminReportWriteOff> WriteOffs, IReadOnlyList<AdminReportManualBonus> ManualBonuses, AdminReportOwnerOps? OwnerOps,
    IReadOnlyList<AdminOperation> Operations);

/// <summary>A client of the report, with the login the desk searches by.</summary>
public sealed record AdminReportClient(Guid Id, string DisplayName, string Username, string Role);

/// <summary>A desk top-up of the shift: <c>bonus</c> — the tier/promo bonus credited with it (D-106).</summary>
public sealed record AdminReportTopUp(
    Guid Id, DateTimeOffset At, Guid? TransactionId, AdminReportClient? Client, long Amount, string Method, long Bonus, string StaffName, string Purpose,
    bool Cancelled, Guid? CorrectionOf);

/// <summary>Money given back: <c>kind</c> session | topUpCancel | shopVoid | payout; <c>method</c> — how (balance, cash, …).</summary>
public sealed record AdminReportRefund(
    Guid Id, DateTimeOffset At, string Kind, AdminReportClient? Client, string? Pc, long Amount, string Method, string? ReasonCode, string? Note,
    string StaffName, long? Bonus, long? CorrectedTo);

public sealed record AdminReportSessions(
    int Opened, int Extended, int Ended, int Moved, int Postpaid, int Packages, int Guests, int Members, long Charged, long Refunded, long Net,
    long BonusSpent);

public sealed record AdminReportBar(int Sales, int Voids, long Sold, long Voided, IReadOnlyList<AdminReportItem> Items);

public sealed record AdminReportItem(string Title, int Qty, long Total);

public sealed record AdminReportWriteOff(Guid Id, DateTimeOffset At, AdminReportClient? Client, long Amount, string? Reason, string StaffName);

/// <summary>A bonus credited by hand (D-129), or taken back (<c>withdraw</c>): whom, how much, why, who.</summary>
public sealed record AdminReportManualBonus(Guid Id, DateTimeOffset At, AdminReportClient? Client, long Amount, bool Withdraw, string? Reason, string StaffName);

/// <summary>The owner's own operations while the shift ran; <c>bonuses</c> — bonuses by hand net of those taken back (D-129).</summary>
public sealed record AdminReportOwnerOps(int Count, long TopUps, long Shop, long Payouts, long Bonuses = 0);
