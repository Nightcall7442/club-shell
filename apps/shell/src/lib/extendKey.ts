import { isRefusal } from './pricing.ts';

/**
 * Longer than the Agent works on one request (120 s): by then an unanswered purchase has either happened, and shows on the
 * clock, or never will — the next press is a new purchase.
 */
export const EXTEND_KEY_HOLD_MS = 150_000;

/**
 * The idempotency key of buying time. A press whose answer never came (the Shell stops waiting after 15 s, the Agent goes on)
 * keeps its key, so pressing again asks about the same purchase instead of paying twice. A refusal keeps it too: it may be the
 * Agent's own after the server took the money without an answer, and a refused key buys as a new one would. Other minutes, another tariff or another
 * session is another purchase.
 */
export class ExtendKey {
  private held: { what: string; key: string; at: number } | null = null;
  private readonly newKey: () => string;
  private readonly now: () => number;

  constructor(newKey: () => string, now: () => number = Date.now) {
    this.newKey = newKey;
    this.now = now;
  }

  take(sessionId: string | undefined, minutes: number, tariffId: string | undefined): string {
    const what = `${sessionId ?? ''}|${minutes}|${tariffId ?? ''}`;
    if (this.held?.what !== what || this.now() - this.held.at >= EXTEND_KEY_HOLD_MS) {
      this.held = { what, key: this.newKey(), at: this.now() };
    }
    return this.held.key;
  }

  /** The purchase went through. */
  done(): void {
    this.held = null;
  }

  /** The purchase failed; `true` when nobody knows whether it went through — the session is worth re-reading. */
  failed(error: unknown): boolean {
    return !isRefusal(error);
  }
}
