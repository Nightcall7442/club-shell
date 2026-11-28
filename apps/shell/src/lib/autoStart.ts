/**
 * Pay as you go on sign-in (D-115, the owner's decision in 1.0.32): no tariff picker — a member who signs in plays at
 * once, charged per minute from the balance (the bonus account first, D-106) at this PC's zone price, and the session
 * ends with the sign-out, billed for the minutes played. The server stops it when the money runs out (D-10) and warns
 * by money before that (D-109). These are the lock screen's rules as pure functions (type imports only), unit-tested.
 *
 * It used to be a one-off right after a sign-in, with the picker for everything else.
 */
import type { Money, Tariff } from '@clubshell/contracts';

/** The tariff pay as you go runs on: the cheapest hourly one open now on this PC (never a package), or null. */
export function pickPayAsYouGoTariff(
  tariffs: readonly Tariff[],
  availableNow: (tariff: Tariff) => boolean,
): Tariff | null {
  const open = tariffs.filter((t) => !t.isPackage && availableNow(t));
  return [...open].sort((a, b) => a.pricePerHour.amount - b.pricePerHour.amount)[0] ?? null;
}

/** One minute at `perHour` in minor units, rounded up (the server's minute, before its rounding to whole sums). */
export function minuteCost(perHour: Money): number {
  return Math.ceil(Math.max(0, perHour.amount) / 60);
}

/**
 * Whole minutes the money still pays for on a running pay-as-you-go session: `funds` (balance + bonus) less what the
 * session has cost so far, at `perHour`. Null when the price is unknown.
 */
export function minutesCovered(funds: number, cost: number, perHour: Money | null): number | null {
  if (!perHour || perHour.amount <= 0) {
    return null;
  }
  return Math.max(0, Math.floor(((funds - cost) * 60) / perHour.amount));
}

/** Why a start did not go. */
export type StartFailureKind = 'noFunds' | 'offline' | 'curfewNoBirthDate' | 'error';

export interface StartFailure {
  kind: StartFailureKind;
  /** Balance + bonus when it was refused (`noFunds`: tried again only once there is more). */
  funds: number | null;
}

/**
 * A refused start by the Agent's `code` and `details`: `insufficientFunds` — no money for the first minute; the club
 * server out of reach (`offlineUnavailable`, `agentOffline`) — pay as you go waits for it; `birthDateRequired` — the
 * minors' forbidden hours for an account without a date of birth (D-107/D-108); `sessionAlreadyActive` — `null`, the
 * caller re-reads the session; anything else is shown as it is.
 */
export function classifyStartFailure(code: string, details: unknown): StartFailureKind | null {
  const d = typeof details === 'object' && details !== null ? (details as Record<string, unknown>) : {};
  const reason = typeof d['reason'] === 'string' ? d['reason'] : null;
  const rule = typeof d['rule'] === 'string' ? d['rule'] : reason;
  if (code === 'sessionAlreadyActive') return null;
  if (code === 'insufficientFunds') return 'noFunds';
  if (code === 'agentOffline' || reason === 'offlineUnavailable') return 'offline';
  if (code === 'policyDenied' && rule === 'birthDateRequired') return 'curfewNoBirthDate';
  return 'error';
}

/** What the lock screen shows a signed-in player without a session. `start` — start pay as you go now. */
export type PayAsYouGoView =
  | 'guest'
  | 'loading'
  | 'starting'
  | 'noTariff'
  | 'noFunds'
  | 'offline'
  | 'curfewNoBirthDate'
  | 'error'
  | 'ended'
  | 'start';

export interface PayAsYouGoInput {
  isGuest: boolean;
  /** `auth.autoStartArmed`: start by itself as soon as it can. */
  armed: boolean;
  /** A start is in flight. */
  starting: boolean;
  /** The tariff list has been read. */
  tariffsReady: boolean;
  tariff: Tariff | null;
  /** Balance + bonus in minor units; null while unknown. */
  funds: number | null;
  /** One minute of the tariff for this player (the quote, else the list price). */
  minute: number | null;
  /** The club server is reachable (the Agent's link). */
  serverOnline: boolean;
  /** The last start's refusal, until it is tried again. */
  failure: StartFailure | null;
}

export function payAsYouGoView(i: PayAsYouGoInput): PayAsYouGoView {
  // A guest's time is opened and paid at the desk (the server refuses a guest's own pay as you go).
  if (i.isGuest) return 'guest';
  if (i.starting) return 'starting';
  if (i.failure?.kind === 'curfewNoBirthDate') return 'curfewNoBirthDate';
  if (i.failure?.kind === 'error') return 'error';
  if (!i.tariffsReady || i.funds === null) return 'loading';
  if (!i.tariff) return 'noTariff';
  if (i.funds < Math.max(1, i.minute ?? 1)) return 'noFunds';
  // The server said no money: not again until there is more (a discount the list price does not know of aside).
  if (i.failure?.kind === 'noFunds' && i.failure.funds !== null && i.funds <= i.failure.funds) return 'noFunds';
  if (!i.serverOnline || i.failure?.kind === 'offline') return 'offline';
  return i.armed ? 'start' : 'ended';
}
