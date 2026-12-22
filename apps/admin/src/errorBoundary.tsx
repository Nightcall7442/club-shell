/**
 * What a failed render or a page chunk that did not load looks like: a line and «Обновить страницу» instead of an empty
 * window. After an update of the console the old page's chunks are gone from the server, so {@link reloadOnStaleChunks}
 * takes the new version by itself — never while a payment waits for its answer (its key lives in this page).
 */
import { Component, type ReactNode } from 'react';
import { moneyPending } from '@/api';
import { t } from '@/i18n';
import { Button, Note } from '@/ui';

const RELOADED_KEY = 'clubshell.admin.chunkReload';
/** A chunk still missing this soon after a reload is not a stale page: no second automatic reload. */
const RELOAD_ONCE_MS = 60_000;

export function reloadOnStaleChunks(): void {
  window.addEventListener('vite:preloadError', () => {
    if (moneyPending()) return;
    try {
      if (Date.now() - Number(sessionStorage.getItem(RELOADED_KEY) ?? 0) < RELOAD_ONCE_MS) return;
      sessionStorage.setItem(RELOADED_KEY, String(Date.now()));
    } catch {
      return; // nothing to remember the reload by: the page says what to do instead
    }
    window.location.reload();
  });
}

export class ErrorBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  override state = { failed: false };

  static getDerivedStateFromError(): { failed: boolean } {
    return { failed: true };
  }

  override render(): ReactNode {
    if (!this.state.failed) return this.props.children;
    return (
      <div role="alert" className="mx-auto flex max-w-[496px] flex-col gap-4 px-6 py-16 text-center">
        <p className="font-display text-[22px] font-medium leading-7 text-hi">{t('Страница не открылась')}</p>
        <p className="text-sm leading-6 text-dim">
          {t('Возможно, консоль обновилась или пропала связь с сервером. Обновите страницу — входить заново не нужно.')}
        </p>
        {moneyPending() && (
          <Note tone="warn">
            {t(
              'Последняя операция с деньгами осталась без ответа сервера: после обновления найдите её в ленте смены, прежде чем повторять.',
            )}
          </Note>
        )}
        <Button variant="primary" onClick={() => window.location.reload()}>
          {t('Обновить страницу')}
        </Button>
      </div>
    );
  }
}
