import type { Session } from '@clubshell/contracts';
import { ExtendKey } from './extendKey';
import { log } from './logger';
import { api, uuid } from './tauri';

const extendKey = new ExtendKey(uuid);

/**
 * `session_extend` of `session`, paid once however often it is pressed ({@link ExtendKey}). When the answer never came the
 * session is read again into `reread` — the time may have been bought — and the error is rethrown.
 */
export async function buyTime(
  session: Session | null,
  minutes: number,
  tariffId: string | undefined,
  reread: (session: Session | null) => void,
): Promise<Session> {
  const key = extendKey.take(session?.id, minutes, tariffId);
  try {
    const extended = await api.session.extend(minutes, tariffId, key);
    extendKey.done();
    return extended;
  } catch (e) {
    if (extendKey.failed(e)) {
      try {
        reread(await api.session.get());
      } catch (again) {
        log.warn('session re-read after an unanswered extend failed', again);
      }
    }
    throw e;
  }
}
