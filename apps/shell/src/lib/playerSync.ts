/**
 * D-114: what the player is told when their settings reach their account (`sync.status`). Shell preferences are shown
 * quietly in the theme card; a failure to save them is said once until a save works again. A game's settings say
 * «Настройки … сохранены» when the game has closed (the periodic saves while it runs stay quiet), every failure and an
 * oversized bundle are said, and the restore before a launch is a short note.
 */
import type { PlayerMouse, PlayerSyncStatus } from '@clubshell/contracts';
import type { PushInput } from '@/store/notifications';

type Translate = (key: string, options?: Record<string, unknown>) => string;

/** The toast for `e`, or `null` when this one stays quiet. `running`: ids of the games running now. */
export function syncToast(
  e: PlayerSyncStatus,
  previous: PlayerSyncStatus | null | undefined,
  running: ReadonlySet<string>,
  t: Translate,
): PushInput | null {
  if (e.kind === 'prefs') {
    if (e.state === 'failed' && previous?.state !== 'failed') {
      return {
        id: 'sync-prefs',
        title: t('sync.prefsFailed'),
        body: t('sync.prefsFailedBody'),
        level: 'warning',
        ttlSec: 10,
        source: 'agent',
      };
    }
    return null;
  }
  if (e.kind !== 'gameSettings' || !e.gameId) {
    return null;
  }
  const title = e.title ?? '';
  const id = `sync-game-${e.gameId}`;
  switch (e.state) {
    case 'saved':
      return running.has(e.gameId)
        ? null
        : { id, title: t('sync.gameSaved', { title }), level: 'success', ttlSec: 5, source: 'agent' };
    case 'failed':
      return previous?.state === 'failed'
        ? null
        : {
            id,
            title: t('sync.gameFailed', { title }),
            body: t('sync.gameFailedBody'),
            level: 'warning',
            ttlSec: 10,
            source: 'agent',
          };
    case 'tooLarge':
      return {
        id,
        title: t('sync.gameTooLarge', { title }),
        body: t('sync.gameTooLargeBody'),
        level: 'error',
        ttlSec: 12,
        source: 'agent',
      };
    case 'restored':
      return { id, title: t('sync.gameRestored', { title }), level: 'info', ttlSec: 4, source: 'agent' };
    default:
      return null;
  }
}

/** What to do with settings the Agent pushed (`settings.changed`) beyond taking them into the store. */
export interface PushedPlan {
  /** Set the device volume (`sys_set_volume`): it differs from what the Shell had. */
  volume: { level: number; muted: boolean } | null;
  /** Apply the member's saved pointer settings (`pc_mouse_set`); `null` = nothing to apply. */
  mouse: PlayerMouse | null;
  /** What the Shell has applied of the account's pointer settings after this push. */
  appliedMouse: PlayerMouse | null;
}

interface PushedFields {
  volume: number;
  muted: boolean;
  accountPrefs?: boolean | null;
  mouse?: PlayerMouse | null;
}

/**
 * Settings the Agent pushed at sign-in (the member's account over the PC's) or at sign-out (the PC's own back): the
 * volume follows on the device, and a member's saved pointer settings are applied once — not again on every push
 * that carries the same ones, nor over the club's after sign-out (the Shell puts the club's mouse back itself).
 */
export function planPushed(before: PushedFields, next: PushedFields, appliedMouse: PlayerMouse | null): PushedPlan {
  const volume =
    next.volume !== before.volume || next.muted !== before.muted ? { level: next.volume, muted: next.muted } : null;
  if (next.accountPrefs !== true || !next.mouse) {
    return { volume, mouse: null, appliedMouse: next.accountPrefs === true ? appliedMouse : null };
  }
  return sameMouse(next.mouse, appliedMouse)
    ? { volume, mouse: null, appliedMouse }
    : { volume, mouse: next.mouse, appliedMouse: next.mouse };
}

/** Same pointer settings (the Agent's copy of the account against what the Shell last applied). */
export function sameMouse(a: PlayerMouse | null | undefined, b: PlayerMouse | null | undefined): boolean {
  if (!a || !b) {
    return !a && !b;
  }
  return a.speed === b.speed && a.enhancePrecision === b.enhancePrecision && a.doubleClickMs === b.doubleClickMs;
}
