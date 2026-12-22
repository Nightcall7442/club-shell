import { useCallback, useEffect, useRef } from 'react';

/**
 * A read the page repeats by timer and after its own actions. On a slow link the answers must neither pile up nor go
 * back in time: a timer's read (`load(true)`) waits its turn while one is on its way, a read after an action
 * (`load()`) always goes out, and an answer older than the one shown is dropped.
 */
export function usePolled<T>(
  read: () => Promise<T>,
  done: (value: T) => void,
  failed?: (e: unknown) => void,
): (timer?: boolean) => Promise<void> {
  const latest = useRef({ read, done, failed });
  latest.current = { read, done, failed };
  const state = useRef({ alive: true, sent: 0, shown: 0, running: 0 });
  useEffect(() => {
    const s = state.current;
    s.alive = true;
    return () => {
      s.alive = false;
    };
  }, []);
  return useCallback(async (timer = false) => {
    const s = state.current;
    if (timer && s.running > 0) return;
    const n = ++s.sent;
    const current = (): boolean => s.alive && n > s.shown;
    s.running += 1;
    try {
      const value = await latest.current.read();
      if (!current()) return;
      s.shown = n;
      latest.current.done(value);
    } catch (e) {
      if (!current()) return;
      s.shown = n;
      latest.current.failed?.(e);
    } finally {
      s.running -= 1;
    }
  }, []);
}
