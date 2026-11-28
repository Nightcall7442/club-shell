/** `pnpm --filter @clubshell/shell test` (Node's own runner, which strips the types itself). */
import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import type { PlayerSyncStatus } from '@clubshell/contracts';
import { planPushed, sameMouse, syncToast } from './playerSync.ts';

const t = (key: string, o?: Record<string, unknown>): string => (o?.['title'] ? `${key}:${String(o['title'])}` : key);
const at = '2026-11-28T18:00:00.000Z';
const game = (state: PlayerSyncStatus['state']): PlayerSyncStatus => ({
  kind: 'gameSettings',
  state,
  at,
  gameId: 'g1',
  title: 'PUBG',
});
const mouse = { speed: 14, enhancePrecision: false, doubleClickMs: 400 };

describe('playerSync: what the player hears (D-114)', () => {
  it('says a game’s settings are saved once it has closed, not during play', () => {
    assert.equal(syncToast(game('saved'), null, new Set(['g1']), t), null);
    const toast = syncToast(game('saved'), null, new Set(), t);
    assert.equal(toast?.title, 'sync.gameSaved:PUBG');
    assert.equal(toast?.level, 'success');
  });

  it('says a failure once until a save works, and always an oversized bundle', () => {
    assert.equal(syncToast(game('failed'), null, new Set(['g1']), t)?.level, 'warning');
    assert.equal(syncToast(game('failed'), game('failed'), new Set(['g1']), t), null);
    assert.equal(syncToast(game('tooLarge'), game('tooLarge'), new Set(), t)?.level, 'error');
    assert.equal(syncToast(game('restored'), null, new Set(), t)?.title, 'sync.gameRestored:PUBG');
  });

  it('keeps Shell preference saves quiet and warns once when they fail', () => {
    const prefs = (state: PlayerSyncStatus['state']): PlayerSyncStatus => ({ kind: 'prefs', state, at });
    assert.equal(syncToast(prefs('saved'), null, new Set(), t), null);
    assert.equal(syncToast(prefs('failed'), prefs('saved'), new Set(), t)?.title, 'sync.prefsFailed');
    assert.equal(syncToast(prefs('failed'), prefs('failed'), new Set(), t), null);
  });
});

describe('playerSync: settings the Agent pushed (hydration at sign-in)', () => {
  const pc = { volume: 60, muted: false, accountPrefs: false, mouse: null };

  it('applies the member’s volume and pointer settings at sign-in, once', () => {
    const signedIn = { volume: 25, muted: true, accountPrefs: true, mouse };
    const plan = planPushed(pc, signedIn, null);
    assert.deepEqual(plan.volume, { level: 25, muted: true });
    assert.deepEqual(plan.mouse, mouse);
    const again = planPushed(signedIn, { ...signedIn }, plan.appliedMouse);
    assert.equal(again.volume, null);
    assert.equal(again.mouse, null, 'the same pointer settings are not applied twice');
  });

  it('applies nothing over the club’s at sign-out and forgets what it applied', () => {
    const plan = planPushed({ volume: 25, muted: true, accountPrefs: true, mouse }, pc, mouse);
    assert.deepEqual(plan.volume, { level: 60, muted: false });
    assert.equal(plan.mouse, null);
    assert.equal(plan.appliedMouse, null);
  });

  it('an empty overlay at sign-in (the account not read yet) keeps the PC’s pointer', () => {
    const plan = planPushed(pc, { ...pc, accountPrefs: true }, null);
    assert.equal(plan.mouse, null);
    assert.ok(sameMouse(null, undefined));
    assert.ok(!sameMouse(mouse, { ...mouse, speed: 15 }));
  });
});
