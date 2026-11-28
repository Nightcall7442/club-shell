/**
 * D-115: what a signed-in player without a session sees on the lock screen — in the card itself, never a modal. A member
 * plays at once: pay as you go starts by itself on the cheapest hourly tariff open on this PC
 * ({@link pickPayAsYouGoTariff}), charged per minute from the balance (the bonus account first, D-106), and the Shell
 * goes home. Without money for a minute: «Пополните баланс на кассе», and the game starts by itself once money arrives
 * (`wallet.updated`). The club server out of reach: pay as you go waits for it (the Agent refuses it offline). Any other
 * refusal is shown with the server's own words and a retry. A guest is sent to the desk, which opens their time. «Позвать
 * администратора» stays in the lock screen's footer.
 */
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import type { Money, Tariff } from '@clubshell/contracts';
import { Button } from '@/components/ui/Button';
import { formatPrice } from '@/components/ui/PriceNote';
import { Spinner } from '@/components/ui/Spinner';
import { useLocale } from '@/hooks/useLocale';
import { usePrice } from '@/hooks/usePrice';
import {
  classifyStartFailure,
  minuteCost,
  payAsYouGoView,
  pickPayAsYouGoTariff,
  type StartFailure,
} from '@/lib/autoStart';
import { timeFunds } from '@/lib/bonus';
import { formatMoney } from '@/lib/format';
import { toShellApiError, type ShellApiError } from '@/lib/tauri';
import { tariffAvailableNow } from '@/lib/tariffs';
import { serverNow } from '@/lib/time';
import { selectIsGuest, useAuthStore } from '@/store/auth';
import { describeError, useNotificationsStore } from '@/store/notifications';
import { useSessionStore } from '@/store/session';
import { useSettingsStore } from '@/store/settings';
import { useWalletStore } from '@/store/wallet';

/** An offline refusal is tried again this often while the link says it is up (the Agent may know better). */
const OFFLINE_RETRY_MS = 20_000;

/**
 * D-118: an offline refusal while the link says it is up is first tried again quietly, this many times this far apart,
 * before the player reads «Нет связи с сервером клуба»: a request that failed on a blip (the server busy for a moment,
 * a proxy dropping a connection) mostly goes through on the next try.
 */
const QUIET_RETRIES = 2;
const QUIET_RETRY_MS = 3_000;

/**
 * The refusal as the player reads it, plus the server's own words underneath (`code · reason: message`), so a start that
 * failed is never a mystery. Self-contained: the shared error mapping is someone else's.
 */
export function startErrorLines(e: unknown): { text: string; detail: string } {
  const err: ShellApiError = toShellApiError(e);
  const d = typeof err.details === 'object' && err.details !== null ? (err.details as Record<string, unknown>) : {};
  const reason = typeof d['rule'] === 'string' ? d['rule'] : typeof d['reason'] === 'string' ? d['reason'] : null;
  const head = reason ? `${err.code} · ${reason}` : err.code;
  return { text: describeError(err), detail: err.message ? `${head}: ${err.message}` : head };
}

function Panel({
  title,
  hint,
  tone = 'muted',
  children,
  actions,
  busy = false,
}: {
  title: string;
  hint?: ReactNode;
  tone?: 'muted' | 'danger' | 'accent';
  children?: ReactNode;
  actions?: ReactNode;
  busy?: boolean;
}): JSX.Element {
  return (
    <div
      role={tone === 'danger' ? 'alert' : 'status'}
      aria-live="polite"
      data-testid="payg-gate"
      className="flex flex-col items-center gap-5 py-4 text-center"
    >
      {busy && <Spinner size="xl" />}
      <div>
        <h1
          className={
            tone === 'danger'
              ? 'font-display text-3xl font-light leading-tight tracking-tight text-danger'
              : 'font-display text-3xl font-light leading-tight tracking-tight text-text'
          }
        >
          {title}
        </h1>
        {hint && <p className="mt-2 text-balance text-base text-muted">{hint}</p>}
      </div>
      {children}
      {actions && <div className="flex w-full flex-wrap items-center justify-center gap-3">{actions}</div>}
    </div>
  );
}

/** Balance and bonus, as a quiet line. */
function FundsLine({ balance, bonus }: { balance: Money | null; bonus: Money | null }): JSX.Element | null {
  const { t } = useTranslation();
  const { locale } = useLocale();
  if (!balance) {
    return null;
  }
  return (
    <p className="tnum text-base text-muted">
      {t('wallet.balance')}: <span className="font-semibold text-text">{formatMoney(balance, locale)}</span>
      {bonus && bonus.amount > 0 && (
        <>
          {' · '}
          {t('wallet.bonus')}: <span className="font-semibold text-accent">{formatMoney(bonus, locale)}</span>
        </>
      )}
    </p>
  );
}

function RateLine({ tariff, perHour }: { tariff: Tariff; perHour: string }): JSX.Element {
  const { t } = useTranslation();
  return <p className="text-sm text-muted">{t('session.payg.rateHint', { tariff: tariff.name, price: perHour })}</p>;
}

export interface PayAsYouGoGateProps {
  onLogout: () => void;
}

export function PayAsYouGoGate({ onLogout }: PayAsYouGoGateProps): JSX.Element {
  const { t } = useTranslation();
  const { locale } = useLocale();
  const isGuest = useAuthStore(selectIsGuest);
  const armed = useAuthStore((s) => s.autoStartArmed);
  const arm = useAuthStore((s) => s.armAutoStart);
  const disarm = useAuthStore((s) => s.disarmAutoStart);
  const walletBalance = useWalletStore((s) => s.balance?.amount ?? null);
  const userBalance = useAuthStore((s) => s.user?.balance ?? null);
  const balance = walletBalance ?? userBalance;
  const walletBonus = useWalletStore((s) => s.balance?.bonus ?? null);
  const userBonus = useAuthStore((s) => s.user?.bonus ?? null);
  const bonus = walletBonus ?? userBonus;
  const tariffs = useWalletStore((s) => s.tariffs);
  const loadTariffs = useWalletStore((s) => s.loadTariffs);
  const start = useSessionStore((s) => s.start);
  const reload = useSessionStore((s) => s.load);
  const lastEnded = useSessionStore((s) => s.lastEnded);
  const pcZone = useSettingsStore((s) => s.pcInfo?.pc.zone ?? '');
  const serverOnline = useNotificationsStore((s) => s.agentConnected && s.serverConnectivity === 'online');

  const [loadState, setLoadState] = useState<'idle' | 'loading' | 'done'>('idle');
  const [starting, setStarting] = useState(false);
  const [failure, setFailure] = useState<StartFailure | null>(null);
  const [failed, setFailed] = useState<{ text: string; detail: string } | null>(null);

  useEffect(() => {
    if (tariffs.length > 0 || loadState !== 'idle') {
      return;
    }
    setLoadState('loading');
    void loadTariffs().finally(() => setLoadState('done'));
  }, [tariffs.length, loadState, loadTariffs]);
  const tariffsReady = tariffs.length > 0 || loadState === 'done';

  // The tariff open now follows the club clock (minute resolution).
  const [now, setNow] = useState(() => serverNow());
  useEffect(() => {
    const timer = setInterval(() => setNow(serverNow()), 60_000);
    return () => clearInterval(timer);
  }, []);
  const availableNow = useCallback((x: Tariff) => tariffAvailableNow(x, pcZone, now), [pcZone, now]);
  const tariff = useMemo(() => pickPayAsYouGoTariff(tariffs, availableNow), [tariffs, availableNow]);
  const price = usePrice(tariff, null);
  const perHour = price ? formatPrice(price, locale) : null;
  const minute = price ? minuteCost(price.amount) : null;
  const funds = balance ? timeFunds(balance, bonus).amount : null;

  const view = payAsYouGoView({
    isGuest,
    armed,
    starting,
    tariffsReady,
    tariff,
    funds,
    minute,
    serverOnline,
    failure,
  });

  // Waiting for money (also after the time ran out with none left): a top-up starts the game by itself.
  useEffect(() => {
    if (view === 'noFunds' && !armed) {
      arm();
    }
  }, [view, armed, arm]);

  // The link came back: an offline refusal is tried again (and every so often while it says it is up).
  const wasOnline = useRef(serverOnline);
  useEffect(() => {
    if (serverOnline && !wasOnline.current && failure?.kind === 'offline') {
      setFailure(null);
    }
    wasOnline.current = serverOnline;
  }, [serverOnline, failure]);
  useEffect(() => {
    if (failure?.kind !== 'offline' || !serverOnline) {
      return undefined;
    }
    const timer = setTimeout(() => setFailure(null), OFFLINE_RETRY_MS);
    return () => clearTimeout(timer);
  }, [failure, serverOnline]);

  const inFlight = useRef(false);
  const quietRetries = useRef(0);
  const [quietTick, setQuietTick] = useState(0);
  const serverOnlineNow = useRef(serverOnline);
  useEffect(() => {
    serverOnlineNow.current = serverOnline;
  }, [serverOnline]);
  useEffect(() => {
    if (view !== 'start' || !tariff || inFlight.current) {
      return;
    }
    inFlight.current = true;
    setStarting(true);
    setFailed(null);
    start(tariff.id, false)
      .then(() => {
        // The lock screen goes home as the session opens.
        disarm();
        setFailure(null);
        quietRetries.current = 0;
      })
      .catch((e: unknown) => {
        const err = toShellApiError(e);
        const kind = classifyStartFailure(err.code, err.details);
        if (kind === null) {
          // A session is open after all (the desk, another window): take it.
          disarm();
          void reload();
          return;
        }
        if (kind === 'offline' && serverOnlineNow.current && quietRetries.current < QUIET_RETRIES) {
          // Still «starting» for the player; the next try in a moment (quietTick re-runs this effect).
          quietRetries.current += 1;
          setTimeout(() => setQuietTick((n) => n + 1), QUIET_RETRY_MS);
          return;
        }
        quietRetries.current = 0;
        setFailure({ kind, funds });
        if (kind === 'error') {
          disarm();
          setFailed(startErrorLines(err));
        }
      })
      .finally(() => {
        inFlight.current = false;
        setStarting(false);
      });
  }, [view, tariff, start, disarm, reload, funds, quietTick]);

  const retry = (): void => {
    setFailure(null);
    setFailed(null);
    arm();
  };

  const leave = (
    <Button variant="ghost" size="lg" onClick={onLogout} disabled={starting}>
      {t('lock.logoutInstead')}
    </Button>
  );
  const ended = lastEnded ? (
    <p className="rounded-md bg-accent/15 px-4 py-2 text-sm text-accent">
      {t('session.endedTitle')} · {t(`session.endedReason.${lastEnded.reason}`)}
    </p>
  ) : null;

  switch (view) {
    case 'guest':
      return (
        <Panel title={t('session.guestNoSession.title')} hint={t('session.guestNoSession.hint')} actions={leave}>
          {ended}
        </Panel>
      );
    case 'loading':
    case 'start':
    case 'starting':
      return (
        <Panel busy title={t('session.payg.starting')} hint={t('session.payg.startingHint')}>
          {tariff && perHour && <RateLine tariff={tariff} perHour={perHour} />}
        </Panel>
      );
    case 'noFunds':
      return (
        <Panel
          tone="accent"
          title={t('session.payg.noFundsTitle')}
          hint={t('session.payg.noFundsHint')}
          actions={leave}
        >
          {ended}
          <FundsLine balance={balance} bonus={bonus} />
          {tariff && perHour && <RateLine tariff={tariff} perHour={perHour} />}
        </Panel>
      );
    case 'offline':
      return (
        <Panel
          tone="accent"
          title={t('session.payg.offlineTitle')}
          hint={t('session.payg.offlineHint')}
          actions={leave}
        />
      );
    case 'noTariff':
      return <Panel title={t('session.payg.noTariffTitle')} hint={t('session.payg.noTariffHint')} actions={leave} />;
    case 'curfewNoBirthDate':
      return (
        <Panel
          tone="danger"
          title={t('session.payg.curfewTitle')}
          hint={t('session.payg.curfewHint')}
          actions={
            <>
              {leave}
              <Button variant="secondary" size="lg" onClick={retry}>
                {t('session.payg.retry')}
              </Button>
            </>
          }
        />
      );
    case 'error':
      return (
        <Panel
          tone="danger"
          title={t('session.payg.errorTitle')}
          hint={failed?.text}
          actions={
            <>
              {leave}
              <Button variant="cta" size="lg" onClick={retry}>
                {t('session.payg.retry')}
              </Button>
            </>
          }
        >
          {failed?.detail && (
            <p data-testid="payg-error-detail" className="break-words font-mono text-xs text-muted">
              {failed.detail}
            </p>
          )}
        </Panel>
      );
    case 'ended':
      return (
        <Panel
          title={t('session.endedTitle')}
          hint={lastEnded ? t(`session.endedReason.${lastEnded.reason}`) : undefined}
          actions={
            <>
              {leave}
              <Button variant="cta" size="lg" onClick={retry}>
                {t('session.payg.playOn')}
              </Button>
            </>
          }
        >
          <FundsLine balance={balance} bonus={bonus} />
          <p className="text-sm text-muted">
            {perHour && tariff
              ? t('session.payg.playOnHint', { tariff: tariff.name, price: perHour })
              : t('session.payg.startingHint')}
          </p>
        </Panel>
      );
  }
}
