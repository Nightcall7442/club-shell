/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { LinkGrace } from './linkGrace.ts';

/** A clock the test moves by hand. */
function fakeTimers(): {
  schedule: (fn: () => void, ms: number) => ReturnType<typeof setTimeout>;
  cancel: (t: ReturnType<typeof setTimeout>) => void;
  advance: (ms: number) => void;
} {
  let now = 0;
  let seq = 0;
  const due = new Map<number, { at: number; fn: () => void }>();
  return {
    schedule: (fn, ms) => {
      seq += 1;
      due.set(seq, { at: now + ms, fn });
      return seq as unknown as ReturnType<typeof setTimeout>;
    },
    cancel: (t) => {
      due.delete(t as unknown as number);
    },
    advance: (ms) => {
      now += ms;
      for (const [id, d] of [...due]) {
        if (d.at <= now) {
          due.delete(id);
          d.fn();
        }
      }
    },
  };
}

describe('LinkGrace (D-118)', () => {
  it('keeps a blip from the player but still reports the reconnect', () => {
    const t = fakeTimers();
    const shown: boolean[] = [];
    const link = new LinkGrace((up) => shown.push(up), 15_000, true, t.schedule, t.cancel);

    assert.deepEqual(link.update(false), { reconnected: false, shown: null });
    t.advance(14_000);
    assert.deepEqual(link.update(true), { reconnected: true, shown: null });
    t.advance(60_000);
    assert.deepEqual(shown, []);
    assert.equal(link.isShownUp, true);
  });

  it('shows a drop that lasts the whole grace, and the way back at once', () => {
    const t = fakeTimers();
    const shown: boolean[] = [];
    const link = new LinkGrace((up) => shown.push(up), 15_000, true, t.schedule, t.cancel);

    link.update(false);
    link.update(false); // Reconnect attempts that fail do not restart the grace.
    t.advance(15_000);
    assert.deepEqual(shown, [false]);
    assert.equal(link.isShownUp, false);

    assert.deepEqual(link.update(true), { reconnected: true, shown: true });
    assert.deepEqual(shown, [false, true]);
  });

  it('starts a new grace for the next drop', () => {
    const t = fakeTimers();
    const shown: boolean[] = [];
    const link = new LinkGrace((up) => shown.push(up), 1_000, true, t.schedule, t.cancel);

    link.update(false);
    t.advance(500);
    link.update(true);
    link.update(false);
    t.advance(900);
    assert.deepEqual(shown, []);
    t.advance(100);
    assert.deepEqual(shown, [false]);
  });
});
