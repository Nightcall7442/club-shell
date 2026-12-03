/**
 * D-118: the Shell ↔ Agent pipe drops for a moment now and then (the Agent's service restarts a subsystem, Windows is busy
 * at logon); the player must not see «Служба клуба отключена» for that. A drop is shown only once the pipe stayed down
 * for {@link AGENT_LINK_GRACE_MS}; a reconnect within it is silent. The Agent does the same for its own link to the club
 * server (`ServerConnection.OfflineGrace`, 20 s), so `sys.connectivity` already arrives debounced. What reacts to the pipe
 * itself (reloading what an Agent restart lost) still runs on every real reconnect: {@link LinkGrace.update} reports it.
 */

/** How long the pipe may stay down before the Shell says so. */
export const AGENT_LINK_GRACE_MS = 15_000;

export interface LinkUpdate {
  /** The link came back after it was down (also within the grace): reload what a restart of the Agent lost. */
  reconnected: boolean;
  /** The link shown to the player changed: `true` — back (after a shown drop), `false` — down for the whole grace. */
  shown: boolean | null;
}

type Timer = ReturnType<typeof setTimeout>;

/** Debounces the shown state of a link: down only after `graceMs` without it, up at once. */
export class LinkGrace {
  private raw: boolean;
  private shownUp: boolean;
  private timer: Timer | null = null;
  private readonly onShown: (up: boolean) => void;
  private readonly graceMs: number;
  private readonly schedule: (fn: () => void, ms: number) => Timer;
  private readonly cancel: (timer: Timer) => void;

  constructor(
    onShown: (up: boolean) => void,
    graceMs = AGENT_LINK_GRACE_MS,
    initiallyUp = true,
    schedule: (fn: () => void, ms: number) => Timer = (fn, ms) => setTimeout(fn, ms),
    cancel: (timer: Timer) => void = (timer) => clearTimeout(timer),
  ) {
    this.onShown = onShown;
    this.graceMs = graceMs;
    this.schedule = schedule;
    this.cancel = cancel;
    this.raw = initiallyUp;
    this.shownUp = initiallyUp;
  }

  /** Whether the player is told the link is up. */
  get isShownUp(): boolean {
    return this.shownUp;
  }

  /** The link as the transport reports it now. */
  update(up: boolean): LinkUpdate {
    const wasUp = this.raw;
    this.raw = up;
    if (up) {
      this.clear();
      const shown = this.shownUp ? null : true;
      this.shownUp = true;
      if (shown !== null) this.onShown(true);
      return { reconnected: !wasUp, shown };
    }

    if (wasUp && this.shownUp && this.timer === null) {
      this.timer = this.schedule(() => {
        this.timer = null;
        if (!this.raw && this.shownUp) {
          this.shownUp = false;
          this.onShown(false);
        }
      }, this.graceMs);
    }
    return { reconnected: false, shown: null };
  }

  /** Stops a pending timer (the store is torn down). */
  dispose(): void {
    this.clear();
  }

  private clear(): void {
    if (this.timer !== null) {
      this.cancel(this.timer);
      this.timer = null;
    }
  }
}
