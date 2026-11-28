/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { exitCodeText, gameExitView } from './gameExit.ts';

describe('gameExitView (D-117: a game that quits right after its start)', () => {
  it('calls an exit within two minutes early and says how long it ran', () => {
    const v = gameExitView('2026-11-28T10:00:00Z', '2026-11-28T10:00:14Z', -1073741515);
    assert.deepEqual(v, { early: true, ranSec: 14, code: '0xC0000135' });
  });

  it('is not early after a real session, nor when the start is unknown', () => {
    assert.equal(gameExitView('2026-11-28T10:00:00Z', '2026-11-28T10:40:00Z', 0).early, false);
    assert.deepEqual(gameExitView(null, '2026-11-28T10:00:14Z'), { early: false, ranSec: null, code: null });
  });

  it('writes exit codes as the agent log does', () => {
    assert.equal(exitCodeText(0), null);
    assert.equal(exitCodeText(-1), null);
    assert.equal(exitCodeText(undefined), null);
    assert.equal(exitCodeText(1), '1');
    assert.equal(exitCodeText(-1073741819), '0xC0000005');
    assert.equal(exitCodeText(0xe0434352 | 0), '0xE0434352');
  });
});
