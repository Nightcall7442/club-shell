/**
 * D-117: a game that "starts, then shows an error and quits" ended this soon after its `running` event. The player is
 * told so (and to call the desk with the error's text) instead of a calm «GTA V закрыта».
 */
export const EARLY_EXIT_SEC = 120;

/** What the player is told about a game's `exited` event. */
export interface GameExitView {
  /** The game ended within {@link EARLY_EXIT_SEC} of its start. */
  early: boolean;
  /** Whole seconds it ran (null when its start is unknown). */
  ranSec: number | null;
  /** The exit code as the log writes it (`0xC0000135`), or null for 0 / unknown. */
  code: string | null;
}

/** `0`, `1`… as is; an NTSTATUS / HRESULT (negative as a 32-bit int) in hex; null for 0, -1 (unknown) and none. */
export function exitCodeText(code: number | null | undefined): string | null {
  if (code == null || code === 0 || code === -1 || !Number.isFinite(code)) return null;
  if (code > 0 && code < 0x10000) return String(code);
  return `0x${(code >>> 0).toString(16).toUpperCase().padStart(8, '0')}`;
}

/** How long the game ran (from its `running` start to the `exited` event) and whether that was an early exit. */
export function gameExitView(
  startedAt: string | null | undefined,
  exitedAt: string,
  exitCode?: number | null,
): GameExitView {
  const start = startedAt ? Date.parse(startedAt) : Number.NaN;
  const end = Date.parse(exitedAt);
  const ranSec = Number.isFinite(start) && Number.isFinite(end) ? Math.max(0, Math.round((end - start) / 1000)) : null;
  return { early: ranSec !== null && ranSec < EARLY_EXIT_SEC, ranSec, code: exitCodeText(exitCode) };
}
