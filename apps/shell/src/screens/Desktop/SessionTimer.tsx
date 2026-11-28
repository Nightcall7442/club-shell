/**
 * Session countdown: a status-line row with a tick scale, or a card with an SVG ring (used / total); `mm:ss`
 * under 10 minutes or `hh:mm:ss` otherwise, paused/locked badges and a pulsing danger state under 5 minutes. Clicking a timed session opens {@link ExtendSessionModal}
 * (30/60/120 minute presets priced by the server's quote → `session_extend`); not for open-ended or package sessions.
 */
import { useEffect, useMemo, useState, type CSSProperties } from 'react';
import clsx from 'clsx';
import { useTranslation } from 'react-i18next';
import { SESSION_OPEN_ENDED, type Money, type Tariff } from '@clubshell/contracts';
import { Badge } from '@/components/ui/Badge';
import { Button } from '@/components/ui/Button';
import { DotAmount } from '@/components/ui/DotAmount';
import { Modal } from '@/components/ui/Modal';
import { formatPrice, PriceNote } from '@/components/ui/PriceNote';
import { useLocale } from '@/hooks/useLocale';
import { usePrice } from '@/hooks/usePrice';
import { MMSS_BELOW_SEC, useSession } from '@/hooks/useSession';
import { payForTime } from '@/lib/bonus';
import { formatMoney } from '@/lib/format';
import { hhmmss, mmss } from '@/lib/time';
import { useNotificationsStore } from '@/store/notifications';
import { selectBalanceAmount, selectBonusAmount, selectTariff, useWalletStore } from '@/store/wallet';

/** Minute presets of the extend dialog. */
export const EXTEND_PRESETS: readonly number[] = [30, 60, 120];

/** `mm:ss` under 10 minutes, `hh:mm:ss` otherwise; time used for open-ended sessions; `--:--` without one. */
export function timerLabel(isOpen: boolean, secondsLeft: number, secondsUsed: number): string {
  if (!isOpen) {
    return '--:--';
  }
  if (secondsLeft === SESSION_OPEN_ENDED) {
    return hhmmss(secondsUsed);
  }
  return secondsLeft < MMSS_BELOW_SEC ? mmss(secondsLeft) : hhmmss(secondsLeft);
}

/** Presets allowed by the tariff (`minMinutes`/`maxMinutes`); every preset when the tariff is unknown or too strict. */
export function allowedPresets(tariff: Tariff | null): number[] {
  if (!tariff) {
    return [...EXTEND_PRESETS];
  }
  const ok = EXTEND_PRESETS.filter(
    (m) => m >= tariff.minMinutes && (tariff.maxMinutes == null || m <= tariff.maxMinutes),
  );
  return ok.length > 0 ? ok : [...EXTEND_PRESETS];
}

// ---------------------------------------------------------------------------------------------------------------------
// Ring
// ---------------------------------------------------------------------------------------------------------------------

export interface RingProps {
  /** 0–1. */
  progress: number;
  size: number;
  stroke: number;
  tone: 'primary' | 'accent' | 'danger' | 'muted';
  label: string;
  valueText: string;
}

const RING_STROKE: Record<RingProps['tone'], string> = {
  primary: 'stroke-primary',
  accent: 'stroke-accent',
  danger: 'stroke-danger',
  muted: 'stroke-muted',
};

export function Ring({ progress, size, stroke, tone, label, valueText }: RingProps): JSX.Element {
  const r = (size - stroke) / 2;
  const c = 2 * Math.PI * r;
  const pct = Math.min(1, Math.max(0, progress));
  return (
    <svg
      role="progressbar"
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={100}
      aria-valuenow={Math.round(pct * 100)}
      aria-valuetext={valueText}
      width={size}
      height={size}
      viewBox={`0 0 ${size} ${size}`}
      className="shrink-0 -rotate-90"
    >
      <circle cx={size / 2} cy={size / 2} r={r} fill="none" strokeWidth={stroke} className="stroke-text/10" />
      <circle
        cx={size / 2}
        cy={size / 2}
        r={r}
        fill="none"
        strokeWidth={stroke}
        strokeLinecap="round"
        strokeDasharray={c}
        strokeDashoffset={c * (1 - pct)}
        className={clsx('transition-[stroke-dashoffset] duration-1000 ease-linear', RING_STROKE[tone])}
      />
    </svg>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Timer
// ---------------------------------------------------------------------------------------------------------------------

export interface SessionTimerProps {
  /** One status-line row (caption, number, tick scale, +) instead of the large ring card. */
  compact?: boolean;
  className?: string;
}

export function SessionTimer({ compact = false, className }: SessionTimerProps): JSX.Element {
  const { t } = useTranslation();
  const { locale } = useLocale();
  const s = useSession();
  // Open-ended time (pay as you go, a desk's postpaid): show what it has cost so far.
  const due = s.isOpen && s.isOpenEnded && s.cost ? formatMoney(s.cost, locale) : null;
  const [extendOpen, setExtendOpen] = useState(false);
  // A package has a fixed length: "+30 min" on its tariff would charge a whole package.
  const packageSession = useWalletStore((w) => selectTariff(s.tariffId)(w)?.isPackage === true);

  const total = s.secondsUsed + Math.max(0, s.secondsLeft);
  const progress = s.isOpenEnded ? 1 : total > 0 ? s.secondsUsed / total : 0;
  const label = timerLabel(s.isOpen, s.secondsLeft, s.secondsUsed);
  const tone: RingProps['tone'] = !s.isOpen
    ? 'muted'
    : s.isCritical
      ? 'danger'
      : s.isWarning
        ? 'accent'
        : s.isOpenEnded
          ? 'muted'
          : 'primary';
  const canExtend = s.isOpen && !s.isOpenEnded && !packageSession;

  const badge = s.isLocked ? (
    <Badge tone="danger" size="sm" dot>
      {t('session.state.locked')}
    </Badge>
  ) : s.isPaused ? (
    <Badge tone="accent" size="sm" dot>
      {t('session.state.paused')}
    </Badge>
  ) : s.isOpenEnded && s.isPayAtDesk ? (
    // The player's own pay as you go says so in the meter beside it (D-115).
    <Badge tone="muted" size="sm">
      {t('session.openEnded')}
    </Badge>
  ) : null;

  const ringSize = 168;
  const ringStroke = 6;
  const caption = !s.isOpen ? t('session.noSession') : s.isOpenEnded ? t('session.timeUsed') : t('session.timeLeft');

  const valueClass = s.isCritical ? 'timer-critical' : s.isWarning ? 'timer-warning' : 'text-text';

  return (
    <>
      <button
        type="button"
        data-nav="true"
        disabled={!canExtend}
        aria-label={`${t('session.timerLabel')}: ${label}${canExtend ? `. ${t('session.extend')}` : ''}`}
        title={canExtend ? t('session.extend') : undefined}
        onClick={() => canExtend && setExtendOpen(true)}
        className={clsx(
          'focus-ring hud-focus group relative flex select-none text-left transition-colors duration-[var(--dur-fast)] disabled:cursor-default',
          canExtend && 'hover:bg-text/[0.04]',
          compact
            ? 'h-12 items-center gap-3 rounded-md px-3'
            : 'glass flex-col items-center justify-center gap-3 rounded-xl px-8 py-6',
          className,
        )}
      >
        {compact ? (
          <>
            <span className="hud-label flex items-center gap-2">
              {caption}
              {badge}
            </span>
            <span className={clsx('num-dot text-[1.45rem] leading-none', valueClass)}>{label}</span>
            {due !== null ? (
              <span className="flex flex-col leading-tight">
                <span className="hud-label">{t('session.due')}</span>
                <span className="tnum whitespace-nowrap text-sm font-semibold">{due}</span>
              </span>
            ) : (
              /* Time left on an instrument scale: lit ticks are what remains. */
              <span
                aria-hidden="true"
                className={clsx(
                  'tick-scale block w-[clamp(4rem,5vw,6rem)]',
                  tone === 'danger' ? 'text-danger' : tone === 'accent' ? 'text-accent' : 'text-text/80',
                )}
                style={{ '--value': Math.min(1, Math.max(0, 1 - progress)) } as CSSProperties}
              />
            )}
            {canExtend && <PlusButton />}
          </>
        ) : (
          <>
            <div className="relative flex items-center justify-center">
              <Ring
                progress={progress}
                size={ringSize}
                stroke={ringStroke}
                tone={tone}
                label={t('session.timerLabel')}
                valueText={label}
              />
              <span
                className={clsx('tnum absolute text-4xl font-semibold leading-none', valueClass)}
                aria-hidden="true"
              >
                {label}
              </span>
            </div>
            <span className="flex flex-col items-center gap-2">
              <span className="text-sm text-muted">{caption}</span>
              {badge}
              {due !== null && (
                <span className="tnum text-sm">
                  {t('session.due')}: <span className="font-semibold">{due}</span>
                </span>
              )}
              {canExtend && <span className="text-sm text-primary">{t('session.extend')}</span>}
            </span>
          </>
        )}
      </button>
      <ExtendSessionModal open={extendOpen} onClose={() => setExtendOpen(false)} />
    </>
  );
}

/**
 * Small "+" square at the end of a status-line row (time left, balance) that fills in when the row is hovered: says "add"
 * without a word, and the row around it stays the target.
 */
export function PlusButton(): JSX.Element {
  return (
    <span
      aria-hidden="true"
      className="inline-flex h-8 w-8 shrink-0 items-center justify-center rounded-md bg-text/[0.06] text-muted transition-colors duration-[var(--dur-fast)] group-hover:bg-primary group-hover:text-on-primary [&>svg]:h-4 [&>svg]:w-4"
    >
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round">
        <path d="M12 5v14M5 12h14" />
      </svg>
    </span>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Extend dialog
// ---------------------------------------------------------------------------------------------------------------------

export interface ExtendSessionModalProps {
  open: boolean;
  onClose: () => void;
}

/** An extend preset with the server's price for it. */
function ExtendChip({
  tariff,
  minutes,
  active,
  onSelect,
}: {
  tariff: Tariff | null;
  minutes: number;
  active: boolean;
  onSelect: () => void;
}): JSX.Element {
  const { t } = useTranslation();
  const { locale } = useLocale();
  const price = usePrice(tariff, minutes);
  return (
    <button
      type="button"
      role="radio"
      aria-checked={active}
      data-nav="true"
      onClick={onSelect}
      className={clsx(
        'focus-ring flex flex-col items-center gap-1 rounded-lg px-3 py-4',
        active ? 'choice choice-on' : 'choice text-muted',
      )}
    >
      <DotAmount value={t('session.extendMinutes', { minutes })} className="text-[1.7rem] leading-none text-text" />
      {price && <span className="tnum text-sm">{formatPrice(price, locale)}</span>}
    </button>
  );
}

export function ExtendSessionModal({ open, onClose }: ExtendSessionModalProps): JSX.Element {
  const { t } = useTranslation();
  const { locale } = useLocale();
  const { session, tariffId, extend, busy, isOpen, isOpenEnded, isGuest } = useSession();
  const tariff = useWalletStore(selectTariff(tariffId));
  const tariffsLoaded = useWalletStore((s) => s.tariffs.length > 0);
  const loadTariffs = useWalletStore((s) => s.loadTariffs);
  const balance = useWalletStore(selectBalanceAmount);
  const bonus = useWalletStore(selectBonusAmount);
  const push = useNotificationsStore((s) => s.push);
  const pushError = useNotificationsStore((s) => s.pushError);

  const presets = useMemo(() => allowedPresets(tariff), [tariff]);
  const [minutes, setMinutes] = useState<number>(60);
  const [submitting, setSubmitting] = useState(false);

  useEffect(() => {
    if (open && !tariffsLoaded) {
      void loadTariffs();
    }
  }, [open, tariffsLoaded, loadTariffs]);

  useEffect(() => {
    if (open) {
      setMinutes(presets.includes(60) ? 60 : (presets[0] ?? 60));
    }
  }, [open, presets]);

  const prepaid = session?.isPrepaid ?? true;
  const isPackage = tariff?.isPackage === true;
  const cost = usePrice(open && prepaid && !isPackage ? tariff : null, minutes);
  // D-106: the bonus account pays play time first.
  const pay = cost ? payForTime(balance, bonus, cost.amount) : null;
  const after: Money | null = pay?.balanceAfter ?? null;
  const insufficient = after !== null && after.amount < 0;
  const disabled = !isOpen || isOpenEnded || !prepaid || isPackage || insufficient || submitting || busy;

  const confirm = async (): Promise<void> => {
    if (disabled) {
      return;
    }
    setSubmitting(true);
    try {
      await extend(minutes, tariffId ?? undefined);
      push({ title: t('session.extended', { minutes }), level: 'success', source: 'local' });
      onClose();
    } catch (e) {
      pushError(e, t('session.extendTitle'));
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <Modal
      open={open}
      onClose={onClose}
      title={t('session.extendTitle')}
      description={t('session.extendHint')}
      size="md"
      footer={
        <>
          <Button variant="ghost" size="lg" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button variant="cta" size="lg" loading={submitting} disabled={disabled} onClick={() => void confirm()}>
            {submitting ? t('session.extending') : t('session.extendMinutes', { minutes })}
          </Button>
        </>
      }
    >
      <div className="flex flex-col gap-5">
        <div role="radiogroup" aria-label={t('session.minutes')} className="grid grid-cols-3 gap-3">
          {presets.map((m) => (
            <ExtendChip
              key={m}
              tariff={open && prepaid && !isPackage ? tariff : null}
              minutes={m}
              active={m === minutes}
              onSelect={() => setMinutes(m)}
            />
          ))}
        </div>

        <dl className="grid grid-cols-2 gap-x-4 gap-y-2 text-base">
          <dt className="text-muted">{t('session.tariff')}</dt>
          <dd className="text-right font-semibold">{tariff?.name ?? '—'}</dd>
          <dt className="text-muted">{t('wallet.balance')}</dt>
          <dd className="tnum text-right font-semibold">{formatMoney(balance, locale)}</dd>
          {bonus.amount > 0 && (
            <>
              <dt className="text-muted">{t('wallet.bonus')}</dt>
              <dd className="tnum text-right font-semibold text-accent">{formatMoney(bonus, locale)}</dd>
            </>
          )}
          {cost && (
            <>
              <dt className="text-muted">{t('wallet.estimatedCost')}</dt>
              <dd className="tnum text-right font-semibold">{formatPrice(cost, locale)}</dd>
              {(cost.base || cost.approximate) && (
                <dd className="col-span-2 text-right">
                  <PriceNote view={cost} />
                </dd>
              )}
              {pay && pay.fromBonus.amount > 0 && (
                <>
                  <dt className="text-muted">{t('wallet.fromBonus')}</dt>
                  <dd className="tnum text-right font-semibold text-accent">−{formatMoney(pay.fromBonus, locale)}</dd>
                </>
              )}
              <dt className="text-muted">{t('wallet.balanceAfter')}</dt>
              <dd className={clsx('tnum text-right font-semibold', insufficient ? 'text-danger' : 'text-success')}>
                {after ? formatMoney(after, locale) : '—'}
              </dd>
            </>
          )}
        </dl>

        {!prepaid && (
          <p className="text-sm text-muted">{t(isGuest ? 'session.extendPostpaidGuest' : 'session.extendPostpaid')}</p>
        )}
        {prepaid && isPackage && <p className="text-sm text-muted">{t('session.extendPackage')}</p>}
        {insufficient && (
          <p role="alert" className="text-sm text-danger">
            {t('wallet.notEnough')}. {t('shop.topUpFirst')}
          </p>
        )}
      </div>
    </Modal>
  );
}
