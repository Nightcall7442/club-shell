/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { EXTEND_KEY_HOLD_MS, ExtendKey } from './extendKey.ts';

function keys(): { key: ExtendKey; advance: (ms: number) => void } {
  let n = 0;
  let now = 0;
  return {
    key: new ExtendKey(
      () => `k${++n}`,
      () => now,
    ),
    advance: (ms) => {
      now += ms;
    },
  };
}

describe('ExtendKey', () => {
  it('keeps the key while the outcome is unknown: the second press is the same purchase', () => {
    const { key, advance } = keys();
    assert.equal(key.take('s', 30, 't'), 'k1');
    assert.equal(key.failed({ code: 'timeout' }), true);
    advance(20_000);
    assert.equal(key.take('s', 30, 't'), 'k1');
    assert.equal(key.failed({ code: 'serverUnavailable' }), true);
    assert.equal(key.take('s', 30, 't'), 'k1');
  });

  it('a success ends the purchase, a refusal keeps the key: the server may have taken the money before it', () => {
    const { key } = keys();
    key.take('s', 30, 't');
    key.done();
    assert.equal(key.take('s', 30, 't'), 'k2');
    assert.equal(key.failed({ code: 'timeout' }), true);
    assert.equal(key.failed({ code: 'policyDenied' }), false);
    assert.equal(key.take('s', 30, 't'), 'k2');
  });

  it('another amount, tariff or session, and a press long after, is another purchase', () => {
    const { key, advance } = keys();
    key.take('s', 30, 't');
    assert.equal(key.take('s', 60, 't'), 'k2');
    assert.equal(key.take('s', 60, 'u'), 'k3');
    assert.equal(key.take('z', 60, 'u'), 'k4');
    advance(EXTEND_KEY_HOLD_MS);
    assert.equal(key.take('z', 60, 'u'), 'k5');
  });
});
