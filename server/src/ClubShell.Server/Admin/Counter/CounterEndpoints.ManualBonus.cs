using System.Text.Json;
using ClubShell.Contracts.Errors;
using ClubShell.Contracts.Wallet;
using ClubShell.Server.Auth;
using ClubShell.Server.Idempotency;
using ClubShell.Server.Infrastructure;
using ClubShell.Server.Sessions;
using ClubShell.Server.Wallet;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace ClubShell.Server.Admin;

/// <summary>
/// A bonus credited by hand at the desk (beyond the contract, D-129): «Пополнить → Бонусы» — compensation, a gift — on the
/// bonus account (D-106: play time only), without money; and the correction that takes it back («Списать бонусы»).
/// </summary>
public static partial class CounterEndpoints
{
    /// <summary><c>ledger_entries.meta.kind</c> of a bonus credited by hand.</summary>
    public const string ManualBonusKind = "manualBonus";

    /// <summary><c>ledger_entries.meta.kind</c> of a bonus taken back by hand.</summary>
    public const string ManualBonusWithdrawKind = "manualBonusWithdraw";

    /// <summary>The description of a bonus credited by hand, followed by the reason (the player reads it in the PC's wallet).</summary>
    public const string ManualBonusDescription = "Бонус вручную: ";

    /// <summary>The description of a bonus taken back by hand, followed by the reason.</summary>
    public const string ManualBonusWithdrawDescription = "Списание бонусов вручную: ";

    /// <summary><c>limits.cashierManualBonusLimit</c> when the owner never set one: 50 000 сум per operation.</summary>
    public const long DefaultManualBonusLimit = 5_000_000;

    /// <summary>
    /// <c>POST /admin/wallet/bonus {userId, amount, reason, withdraw?}</c> → <c>200 {balance, bonusBalance, transaction}</c>
    /// (D-129). <c>amount</c> in tiyin, 1 … 100 000 000; <c>reason</c> 1–200 characters. The owner always; a cashier only
    /// with <c>limits.cashierManualBonus</c> (else <c>403 ownerOnly</c>) and up to <c>limits.cashierManualBonusLimit</c> per
    /// operation (default 5 000 000, 0 — no cap; else <c>400 validation {field: amount, reason: limit, limit}</c>), in an open
    /// shift (<c>409 shiftClosed</c>). The club API key never (<c>403 staffOnly</c>). Ledger: a <c>bonus</c> row on the bonus
    /// account (<c>meta {kind: manualBonus, reason, staff}</c>); <c>withdraw</c> — an <c>adjustment</c> of −amount on the bonus
    /// account (<c>meta.kind = manualBonusWithdraw</c>), never below zero (<c>402 insufficientFunds {account: bonus}</c>). No
    /// payment method, no cash: the drawer, the cash and «Принято за смену» stay the same; X/Z count it in <c>bonuses</c> and
    /// apart as <c>manualBonuses</c>/<c>manualBonusWithdrawn</c>. The owner's is the owner's own operation (D-101: no shift).
    /// Journal <c>manualBonus</c> / <c>manualBonusWithdraw</c> with the client, the amount and the reason.
    /// <c>Idempotency-Key</c> required, strict (a reused key with another body is refused).
    /// </summary>
    private static async Task<IResult> ManualBonusAsync(HttpContext context, [FromBody] JsonElement body, IdempotencyStore store, SessionService sessions)
    {
        var staff = StaffOnly(context);
        var r = Api.Read<AdminManualBonusRequest>(body, "userId", "amount", "reason");
        var amount = r.Amount!.Value is < 1 ? throw ApiException.Validation("amount", "min")
            : r.Amount.Value > 100_000_000 ? throw ApiException.Validation("amount", "max") : r.Amount.Value;
        var reason = AdminInput.Text(r.Reason?.Trim(), "reason", 200);
        var withdraw = r.Withdraw ?? false;
        var effects = new SessionEffects();
        var result = await store.ExecuteHttpAsync(context, ShiftEndpoints.Principal(staff), keyRequired: true, body, async (c, tx) =>
        {
            if (!staff.IsOwner)
            {
                var (allowed, limit) = await ManualBonusRuleAsync(c, tx, staff.ClubId);
                if (!allowed)
                {
                    throw ApiException.Forbidden("ownerOnly", "Only the owner, or a cashier the owner allowed, credits a bonus by hand");
                }

                if (limit > 0 && amount > limit)
                {
                    throw new ApiException(StatusCodes.Status400BadRequest, ErrorCode.Validation, "Over the cashier's limit of a manual bonus",
                        new { field = "amount", reason = "limit", limit = Money.Uzs(limit) });
                }

                await ShiftEndpoints.RequireOpenAsync(c, tx, staff);
            }

            var now = sessions.Clock.GetUtcNow();
            var userId = r.UserId!.Value;
            var who = await c.QuerySingleOrDefaultAsync<string?>(
                """
                SELECT u.display_name FROM wallets w JOIN users u ON u.id = w.user_id
                WHERE u.id = @userId AND u.network_id = @NetworkId AND u.deleted_at IS NULL
                FOR UPDATE OF w
                """,
                new { userId, staff.NetworkId }, tx)
                ?? throw ApiException.NotFound("user");
            var id = Guid.CreateVersion7(now);
            var meta = new { kind = withdraw ? ManualBonusWithdrawKind : ManualBonusKind, reason, staff = staff.Name };
            var line = withdraw
                ? new LedgerLine("adjustment", -amount, ManualBonusWithdrawDescription + reason, staff.ClubId, StaffId: staff.StaffId, Meta: meta, Id: id,
                    ShiftRequired: true, OwnerOp: staff.OwnerOp, Account: Ledger.Bonus)
                : new LedgerLine("bonus", amount, ManualBonusDescription + reason, staff.ClubId, StaffId: staff.StaffId, Meta: meta, Id: id,
                    ShiftRequired: true, OwnerOp: staff.OwnerOp, Account: Ledger.Bonus);
            var balance = await Ledger.PostAsync(c, tx, userId, allowOverdraft: false, now, line);
            var row = await c.QuerySingleAsync<TransactionRow>($"SELECT {TransactionRow.Columns} FROM ledger_entries WHERE id = @id", new { id }, tx);
            await Audit.WriteAsync(c, tx, staff, now, withdraw ? "manualBonusWithdraw" : "manualBonus", userId, amount: amount, detail: $"{who}: {reason}",
                meta: new { reason, transactionId = id, bonusAfter = row.BalanceAfter }, ownerOp: staff.OwnerOp);
            effects.Wallets.Add(userId);
            return new IdempotentResult(StatusCodes.Status200OK, AdminJson.ToElement(new AdminManualBonusResponse(
                Money.Uzs(balance), Money.Uzs(row.BalanceAfter), row.ToWire())));
        }, strictBody: true);
        await sessions.PublishAsync(effects);
        return result;
    }

    /// <summary>
    /// The owner's rule for cashiers (D-129): <c>limits.cashierManualBonus</c> (absent — off) and the cap of one operation
    /// <c>limits.cashierManualBonusLimit</c> (absent or null — <see cref="DefaultManualBonusLimit"/>; 0 — none).
    /// </summary>
    public static async Task<(bool Allowed, long Limit)> ManualBonusRuleAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid clubId)
    {
        var (allowed, limit) = await c.QuerySingleAsync<(bool?, long?)>(
            """
            SELECT CASE WHEN jsonb_typeof(settings -> 'limits' -> 'cashierManualBonus') = 'boolean'
                        THEN (settings -> 'limits' ->> 'cashierManualBonus')::boolean END,
                   CASE WHEN jsonb_typeof(settings -> 'limits' -> 'cashierManualBonusLimit') = 'number'
                        THEN (settings -> 'limits' ->> 'cashierManualBonusLimit')::numeric::bigint END
            FROM clubs WHERE id = @clubId
            """,
            new { clubId }, tx);
        return (allowed ?? false, limit ?? DefaultManualBonusLimit);
    }
}

/// <summary><c>POST /admin/wallet/bonus</c> (beyond the contract, D-129).</summary>
public sealed record AdminManualBonusRequest(Guid? UserId, long? Amount, string? Reason, bool? Withdraw);

/// <summary>The answer of a manual bonus: the main balance, the bonus account after it, its ledger row (<c>bonus: true</c>).</summary>
public sealed record AdminManualBonusResponse(Money Balance, Money BonusBalance, Transaction Transaction);
