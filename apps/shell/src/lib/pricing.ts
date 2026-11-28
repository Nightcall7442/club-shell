/**
 * What a price on a tariff card or in a buy dialog shows: the server's quote (`session.quote`: day rate and the
 * player's discount applied) when it answered, else the list price marked approximate (offline, an older Agent). Pure
 * (type imports only) so the rules are unit-tested; `usePrice` feeds it.
 */
import type { Money, SessionQuote, Tariff } from '@clubshell/contracts';

/** Where a quote request stands. */
export type QuoteState =
  | { status: 'loading' }
  | { status: 'ok'; quote: SessionQuote }
  | { status: 'failed'; error?: unknown };

export interface PriceView {
  /** The amount to show (and to check the balance against). */
  amount: Money;
  /** The list price to strike through next to a discounted amount; `null` without a discount. */
  base: Money | null;
  /** Player discount in percent (0 = none). */
  discountPct: number;
  /** `group` | `loyalty` | `happyHour` (or a club's own name), when the server says which. */
  discountReason: string | null;
  /** The quote failed: `amount` is the list price, shown as approximate. */
  approximate: boolean;
  /**
   * The club server answered the quote with a refusal (D-111: `policyDenied birthDateRequired`, `minorCurfew`, a tariff
   * rule, a lost sign-in…): the error to name instead of «no connection», which only a real connection failure says.
   * `null` when the quote answered, is loading, or could not reach the server.
   */
  refusal: unknown;
  /** The quote has not answered yet: `amount` is the list price for now. */
  loading: boolean;
}

/** List price of `minutes` (`null` = one hour) on `tariff`; a package costs its price whatever the minutes. */
export function listPrice(tariff: Tariff, minutes: number | null): Money {
  if (tariff.isPackage && tariff.packagePrice) {
    return tariff.packagePrice;
  }
  const m = minutes ?? 60;
  const total = tariff.pricePerHour.amount * m;
  // As the contracts' `tariffPriceFor`: pro rata per minute, rounded up to the minor unit.
  return { amount: Math.floor(total / 60) + (total % 60 === 0 ? 0 : 1), currency: tariff.pricePerHour.currency };
}

export function priceView(state: QuoteState, list: Money): PriceView {
  if (state.status === 'ok') {
    const q = state.quote;
    const discounted = q.discountPct > 0 && q.base.amount > q.total.amount;
    return {
      amount: q.total,
      base: discounted ? q.base : null,
      discountPct: q.discountPct > 0 ? q.discountPct : 0,
      discountReason: q.discountPct > 0 ? (q.discountReason ?? null) : null,
      approximate: false,
      loading: false,
      refusal: null,
    };
  }
  return {
    amount: list,
    base: null,
    discountPct: 0,
    discountReason: null,
    approximate: state.status === 'failed',
    loading: state.status === 'loading',
    refusal: state.status === 'failed' && isRefusal(state.error) ? state.error : null,
  };
}

/** Codes that mean the server (or the Agent) could not be asked, or an older Agent cannot quote: «no connection». */
const UNREACHABLE: ReadonlySet<string> = new Set([
  'agentOffline',
  'serverUnavailable',
  'timeout',
  'rateLimited',
  'internal',
  'protocolError',
  'versionMismatch',
  'notImplemented',
]);

/**
 * D-111: whether a failed `session.quote` is the server's answer — a refusal the player must be told (the start would
 * be refused the same way) — rather than a connection failure (`agentOffline`, a 5xx, `conflict offlineUnavailable` from
 * an Agent without the server). An error without a code (a mock, a bug) counts as unreachable.
 */
export function isRefusal(error: unknown): boolean {
  if (typeof error !== 'object' || error === null) return false;
  const { code, details } = error as { code?: unknown; details?: unknown };
  if (typeof code !== 'string' || UNREACHABLE.has(code)) return false;
  const reason =
    typeof details === 'object' && details !== null ? (details as Record<string, unknown>)['reason'] : undefined;
  return !(code === 'conflict' && reason === 'offlineUnavailable');
}
