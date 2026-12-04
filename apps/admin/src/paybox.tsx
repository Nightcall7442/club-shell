/**
 * The one way money is taken at the counter: type any amount (or fill it from a preset), pick how the client pays (cash
 * unless chosen otherwise; Alt+1..5), for cash optionally what was handed over for the change, then ONE button that
 * says exactly what happens — «Пополнить · Карта · 50 000 сум»; Enter presses it. Picking a method never books money:
 * the five buttons that each paid at once made one slip of the hand a refund. What the money is for (a top-up, a top-up then a session) is the caller's `onPay`: the box only builds
 * the {@link Payment}, shows the busy state and the server's refusal inline, and refreshes the shift totals after. A
 * split payment later becomes a list of payments without changing the callers. While no shift is open the buttons stay
 * in place, disabled, with the reason and a button that opens the shift.
 *
 * `exact` takes an amount the server checks to the tiyin (a debt, a walk-in guest's price): it is shown read-only with
 * its tiyin, without presets, and sent unchanged; "Получено" still gives the change.
 *
 * Every payment carries its own `Idempotency-Key` ({@link Payment.key}), taken when the cashier presses a method and
 * kept until a definite answer. A lost answer (no response or 5xx) may still have booked the money: the box then freezes
 * the amount and the method and offers only the same payment again, under the same key however late (the server replays
 * the first result instead of booking twice, D-46). Cash typed in "Получено" below the amount refuses cash; a held
 * Enter pays once.
 *
 * Variant F (spec §7): the amount is the big Unbounded field with the focus glow (and, for a top-up, «Баланс станет»),
 * the presets only fill it, the cash handed over leads to the change box («Сдача», amber «Не хватает»), cash is the XL
 * cut-corner button that sums it up, the other methods are two-line buttons with their hotkey.
 */
import { useEffect, useId, useMemo, useRef, useState } from 'react';
import clsx from 'clsx';
import type { Money } from '@clubshell/contracts';
import { adminApi, newKey, type BonusTier, type PayMethod, type TopUpPromo } from '@/api';
import { GameArt } from '@/art';
import { useClub } from '@/club';
import { describe, isLostAnswer } from '@/errors';
import { exactDigits, money, moneyExact, moneyParts } from '@/format';
import { t } from '@/i18n';
import { ArrowRightIcon, CashIcon } from '@/icons';
import { PAY_METHOD_LABEL } from '@/labels';
import { Receipt, printDocument, type ReceiptData } from '@/print';
import { useShift } from '@/shift';
import { Button, KEY_HINT, Kbd, Note, Sheet, StatusDot, TOUCH_QUERY, useMedia, type ButtonSize } from '@/ui';

/**
 * The bonus a desk top-up of `amount` will credit (D-84, D-106), as the server reckons it: on the new money only — the part
 * above a debt the top-up first repays — the larger of the tier table's percent and the «x2» promotion's while it runs
 * (half-up to whole сум). The promotion's days and hours are read on this computer's clock, which at the desk is the
 * club's. `promoPct` is set when the promotion gives the larger bonus.
 */
export function topUpBonusPreview(
  amount: number,
  balanceBefore: number,
  rules: { tiers: BonusTier[]; promo: TopUpPromo | null },
  at: Date = new Date(),
): { bonus: number; promoPct: number | null } {
  const bonusable = Math.max(0, amount - Math.max(0, -balanceBefore));
  const percent = (pct: number): number => Math.floor((bonusable * pct + 5_000) / 10_000) * 100;
  const tier = [...rules.tiers].sort((a, b) => b.minAmount - a.minAmount).find((x) => bonusable >= x.minAmount);
  const promo = rules.promo;
  const promoPct =
    bonusable > 0 && promo && bonusable >= promo.minAmount && promoActive(promo, at) ? promo.bonusPct : 0;
  const byTier = tier ? percent(tier.bonusPct) : 0;
  const byPromo = percent(promoPct);
  return { bonus: Math.max(byTier, byPromo), promoPct: byPromo > 0 && byPromo >= byTier ? promoPct : null };
}

/** Whether the «x2» promotion runs at `at`, by the server's rule (`TopUpPromo.ActiveAt`). */
function promoActive(p: TopUpPromo, at: Date): boolean {
  if (!p.enabled || (p.until && at.getTime() >= Date.parse(p.until))) return false;
  const mins = (hhmm: string | null): number | null =>
    hhmm && /^\d{2}:\d{2}$/.test(hhmm) ? Number(hhmm.slice(0, 2)) * 60 + Number(hhmm.slice(3)) : null;
  const from = mins(p.from);
  const to = mins(p.to);
  const minute = at.getHours() * 60 + at.getMinutes();
  if (from === null || to === null || from === to) return p.days.length === 0 || p.days.includes(at.getDay());
  const overnight = to < from;
  const inside = overnight ? minute >= from || minute < to : minute >= from && minute < to;
  const day = overnight && minute < to ? (at.getDay() + 6) % 7 : at.getDay();
  return inside && (p.days.length === 0 || p.days.includes(day));
}

/** Counter methods in button order; `code` is the Alt+digit hotkey (layout-independent `KeyboardEvent.code`). */
export const PAY_METHODS: { id: PayMethod; label: string; hint: string; code: string }[] = [
  { id: 'cash', label: PAY_METHOD_LABEL.cash, hint: 'Alt+1', code: 'Digit1' },
  { id: 'card', label: PAY_METHOD_LABEL.card, hint: 'Alt+2', code: 'Digit2' },
  { id: 'payme', label: PAY_METHOD_LABEL.payme, hint: 'Alt+3', code: 'Digit3' },
  { id: 'click', label: PAY_METHOD_LABEL.click, hint: 'Alt+4', code: 'Digit4' },
  { id: 'uzum', label: PAY_METHOD_LABEL.uzum, hint: 'Alt+5', code: 'Digit5' },
];

const PRESETS = [20_000, 50_000, 100_000, 200_000];
/** Whole сум a cashier can type: 999 999 999 (more than {@link MAX_AMOUNT} is shown as an error, not cut off). */
const MAX_DIGITS = 9;
/** The server's limit of one counter payment, minor units: 1 000 000 сум. */
export const MAX_AMOUNT = 100_000_000;

/** One payment as the cashier took it. Amounts are minor units (tiyin). */
export interface Payment {
  method: PayMethod;
  amount: number;
  /** Cash handed over, for the change; null when not typed or not cash. */
  received: number | null;
  /** `Idempotency-Key` of this payment: the same on a retry after a lost answer, a new one for the next payment. */
  key: string;
}

/** `45000` → `45 000`. */
export function groupDigits(digits: string): string {
  return digits.replace(/\B(?=(\d{3})+(?!\d))/g, ' ');
}

const uzs = (minor: number): string => money({ amount: minor, currency: 'UZS' });

function digitsOf(text: string): string {
  return text.replace(/\D/g, '').replace(/^0+/, '').slice(0, MAX_DIGITS);
}

function sumDigits(minor: number): string {
  return minor > 0 ? String(Math.ceil(minor / 100)) : '';
}

/** The method's name in the console language. */
export function methodName(method: string): string {
  return t(PAY_METHOD_LABEL[method as PayMethod] ?? method);
}

/**
 * One `Idempotency-Key` for a money action outside the pay box (a payout, a postpaid seat): {@link HeldKey.take} gives
 * the key held for the action or a new one, {@link HeldKey.settle} drops it after a definite answer (a success, a 4xx)
 * and keeps it after a lost one, so the retry replays instead of booking twice (D-46). {@link HeldKey.reset} drops it
 * when the action itself changes (another PC): a key never goes out with another body than the one it was taken for.
 */
export interface HeldKey {
  take: () => string;
  settle: (error?: unknown) => void;
  reset: () => void;
}

export function useHeldKey(): HeldKey {
  const key = useRef<string | null>(null);
  return useMemo(
    () => ({
      take: () => (key.current ??= newKey()),
      settle: (error?: unknown) => {
        if (error === undefined || !isLostAnswer(error)) key.current = null;
      },
      reset: () => {
        key.current = null;
      },
    }),
    [],
  );
}

/**
 * True once the console knows no shift is open: money buttons stay in place but are off. Never for the owner, whose money
 * is the owner's own and joins no shift (D-101).
 */
export function useShiftClosed(): boolean {
  const { loaded, shift } = useShift();
  const owner = useClub().staff?.role === 'owner';
  return loaded && !shift && !owner;
}

/**
 * The owner's money at the desk (D-101): a quiet line that it stays out of the cashier's shift — not in its drawer, X/Z or
 * feed; cash taken is the owner's in hand. Nothing for a cashier.
 */
export function OwnerOpNote({ className }: { className?: string }): JSX.Element | null {
  const owner = useClub().staff?.role === 'owner';
  if (!owner) return null;
  return (
    <p data-owner-note className={clsx('text-xs text-muted', className)}>
      {t('Операция владельца: не войдёт в смену кассира, наличные — у вас')}
    </p>
  );
}

/** Why a money button is off while no shift is open, with the way out; nothing in an open shift or for the owner. */
export function ShiftClosedNote(): JSX.Element | null {
  const shift = useShift();
  const owner = useClub().staff?.role === 'owner';
  if (!shift.loaded || shift.shift || owner) return null;
  return (
    <Note tone="warn">
      <span className="flex items-center justify-between gap-3">
        <span>{t('Смена не открыта')}</span>
        <Button size="sm" variant="secondary" className="-my-1" onClick={shift.requestOpen}>
          {t('Открыть смену')}
        </Button>
      </span>
    </Note>
  );
}

/** The label row over a step of the box: a mono caption (`text` while it is the step to do), a hint on the right. */
function StepLabel({
  label,
  hint,
  mono,
  active,
  htmlFor,
}: {
  label: string;
  hint?: string;
  /** The hint as a mono caption («ввод с клавиатуры») rather than a line of text. */
  mono?: boolean;
  active?: boolean;
  /** The field the caption names (the amount): a `<label>`, so the hint stays out of the field's name. */
  htmlFor?: string;
}): JSX.Element {
  const Caption = htmlFor ? 'label' : 'span';
  return (
    <span className="flex min-h-3 items-baseline justify-between gap-3">
      <Caption htmlFor={htmlFor} className={clsx('label-sm shrink-0', active && 'text-text')}>
        {label}
      </Caption>
      {hint && (
        <span className={clsx('min-w-0 truncate', mono ? 'label-sm' : 'text-[11px] leading-none text-muted')}>
          {hint}
        </span>
      )}
    </span>
  );
}

export function PayBox({
  initial = 0,
  min = 0,
  exact,
  verb,
  autoFocus = true,
  hints = true,
  disabled,
  amountLabel,
  balanceBefore,
  bonusOf,
  totalShown,
  onPay,
}: {
  /** Minor units the amount starts with (e.g. what a session lacks). */
  initial?: number;
  /** The least the box takes (minor units); 0 — any positive amount. */
  min?: number;
  /** Exactly this, to the tiyin, read-only: a debt or a guest's price the server checks exactly. */
  exact?: number;
  /** Prefix of the method buttons: "Посадить" → "Посадить · Наличные". */
  verb?: string;
  autoFocus?: boolean;
  /**
   * Show the keys (Enter — cash, Alt+2..5) on the method buttons. Off where the page's focus lives outside the box and
   * those keys do something else there (the bar: Enter in its search adds a product).
   */
  hints?: boolean;
  /** Why the box cannot take money yet (e.g. the price is being recounted); null or absent — it can. */
  disabled?: string | null;
  /**
   * The amount field's caption (default «Сумма»); a top-up says «Сумма пополнения» (the field is still found by
   * «Сумма»).
   */
  amountLabel?: string;
  /** The payee's balance now (minor units): the field shows what it becomes with the typed amount. */
  balanceBefore?: number;
  /** The bonus the typed amount will credit (a top-up): shown under the field before the money is taken. */
  bonusOf?: (amount: number) => { bonus: number; promoPct: number | null } | null;
  /**
   * The host already shows the `exact` amount (the bar's «Итого»): the box leaves out its own read-only «Сумма» line and
   * starts at «Получено наличными».
   */
  totalShown?: boolean;
  /** Does what the money is for; a throw is shown inline under the buttons, a success spends the box. */
  onPay: (p: Payment) => Promise<void>;
}): JSX.Element {
  // A touch screen has no keyboard: the key hints are left out there.
  const keys = !useMedia(TOUCH_QUERY);
  const amountId = useId();
  const receivedId = useId();
  const shift = useShift();
  const [digits, setDigits] = useState(sumDigits(initial));
  const [received, setReceived] = useState('');
  const [busy, setBusy] = useState<PayMethod | null>(null);
  const [method, setMethod] = useState<PayMethod>('cash');
  // One box takes one payment: after it the buttons stay off until the caller moves on (a double Enter pays once).
  const [spent, setSpent] = useState(false);
  const inFlight = useRef(false);
  const [error, setError] = useState<string | null>(null);
  // The payment whose answer was lost: only it may be sent again (same body, same key), nothing else.
  const [unknown, setUnknown] = useState<Payment | null>(null);
  const amountRef = useRef<HTMLInputElement>(null);
  const alive = useRef(true);
  // Set on every mount: StrictMode mounts twice, and a box left "dead" would never leave its busy state.
  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);
  // A new shortfall (another tariff or duration) refills the field.
  useEffect(() => setDigits(sumDigits(initial)), [initial]);

  const fixed = exact !== undefined;
  const amount = fixed ? exact : Number(digits || '0') * 100;
  const receivedMinor = Number(received || '0') * 100;
  const closed = useShiftClosed();
  const tooLow = !fixed && amount > 0 && amount < min;
  const tooHigh = amount > MAX_AMOUNT;
  const preview = amount > 0 && bonusOf ? bonusOf(amount) : null;
  // Cash handed over below the amount: the cashier has not got the money yet.
  const cashShort = receivedMinor > 0 && receivedMinor < amount;
  const ready =
    amount > 0 && !tooLow && !tooHigh && !closed && !disabled && busy === null && !spent && unknown === null;

  const send = async (p: Payment): Promise<void> => {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(p.method);
    setError(null);
    try {
      await onPay(p);
      if (alive.current) {
        setSpent(true);
        setUnknown(null);
      }
    } catch (e) {
      inFlight.current = false;
      if (alive.current) {
        const lost = isLostAnswer(e);
        setUnknown(lost ? p : null);
        setError(
          lost
            ? t('Ответ сервера не пришёл: деньги могли пройти. Повторите этот же платёж — дважды он не проведётся.')
            : describe(e),
        );
      }
    } finally {
      if (alive.current) setBusy(null);
      // The chip's cash / cashless, and a `shiftClosed` refusal brings the gate state up to date.
      shift.refresh();
    }
  };

  const pay = (): void => {
    if (!ready || (method === 'cash' && cashShort)) return;
    void send({
      method,
      amount,
      received: method === 'cash' && receivedMinor > 0 ? receivedMinor : null,
      key: newKey(),
    });
  };
  const frozen = busy !== null || unknown !== null;

  // The change box: what goes back to the client (accent) or what is still missing (amber); nothing typed — a dash.
  const change = receivedMinor > 0 && amount > 0 ? receivedMinor - amount : null;
  const after = balanceBefore !== undefined && !fixed ? moneyParts(balanceBefore + amount) : null;
  const cashSummary =
    amount > 0
      ? [moneyExact(amount), change !== null && change > 0 ? t('сдача {sum}', { sum: exactDigits(change) }) : null]
          .filter(Boolean)
          .join(' · ')
      : '';

  return (
    <div
      className="flex flex-col"
      onKeyDown={(e) => {
        if (e.key === 'Enter' && e.target instanceof HTMLInputElement) {
          e.preventDefault();
          // A held Enter (auto-repeat) is not a second decision.
          if (!e.repeat) pay();
          return;
        }
        // Alt+1..5 only picks the method: the money goes with the button (or Enter).
        const m = e.altKey ? PAY_METHODS.find((x) => x.code === e.code) : undefined;
        if (m && !frozen) {
          e.preventDefault();
          setMethod(m.id);
        }
      }}
    >
      {!(fixed && totalShown) && (
        <StepLabel
          htmlFor={amountId}
          label={amountLabel ?? t('Сумма')}
          hint={fixed ? t('Ровно эта сумма, до тийина') : keys ? t('Ввод с клавиатуры') : undefined}
          mono
          active={!fixed}
        />
      )}
      {/* A typed amount is the hero field; an exact one (a debt, a guest's price, a cart) is a read-only 52 px line. */}
      {!(fixed && totalShown) && (
        <div
          className={clsx(
            'mt-2 flex items-center gap-4 rounded-md border transition-shadow duration-200',
            fixed
              ? 'h-[52px] border-accent/[0.12] bg-text/[0.03] pl-4 pr-4'
              : 'h-[76px] border-transparent bg-bg/[0.62] pl-5 pr-[18px] focus-within:shadow-glow [&:not(:focus-within)]:border-line-field',
          )}
        >
          <span className={clsx('flex min-w-0 flex-1 items-baseline', fixed ? 'gap-2' : 'gap-2.5')}>
            <input
              id={amountId}
              ref={amountRef}
              inputMode="numeric"
              autoComplete="off"
              autoFocus={autoFocus && !fixed}
              // read-only, not disabled, while paying: the focus stays here for the next Enter after a refusal
              readOnly={frozen || fixed}
              aria-readonly={frozen || fixed}
              className={clsx(
                'tnum min-w-[1ch] max-w-full flex-[0_1_auto] bg-transparent font-display font-medium leading-none text-hi caret-accent outline-none [field-sizing:content] placeholder:text-muted',
                fixed ? 'text-[22px] tracking-[-0.01em]' : 'text-[36px] tracking-[-0.02em]',
              )}
              value={fixed ? exactDigits(exact) : groupDigits(digits)}
              placeholder="0"
              onChange={(e) => {
                if (!fixed) setDigits(digitsOf(e.target.value));
              }}
            />
            <span className={clsx('shrink-0 font-medium leading-none text-muted', fixed ? 'text-[13px]' : 'text-base')}>
              {t('сум')}
            </span>
          </span>
          {after && (
            <span className="flex shrink-0 flex-col items-end gap-[7px]">
              <span className="label-sm text-[9px]">{t('Баланс станет')}</span>
              <span className="flex items-baseline gap-1 whitespace-nowrap">
                <span className="num-dot text-base leading-none text-text">{after.num}</span>
                <span className="text-[10.5px] font-medium leading-none text-muted">{after.unit}</span>
              </span>
            </span>
          )}
        </div>
      )}
      {preview && preview.bonus > 0 && !tooLow && !tooHigh && (
        <p data-topup-bonus-preview className="mt-2 text-xs font-medium leading-5 text-accent">
          {preview.promoPct
            ? t('+ бонус {sum} по акции +{pct}% — на бонусный счёт, только на время', {
                sum: moneyExact(preview.bonus),
                pct: preview.promoPct,
              })
            : t('+ бонус {sum} — на бонусный счёт, только на время', { sum: moneyExact(preview.bonus) })}
        </p>
      )}
      {tooLow && <p className="mt-2 text-xs font-medium text-warning">{t('Не меньше {sum}', { sum: uzs(min) })}</p>}
      {tooHigh && (
        <p className="mt-2 text-xs font-medium text-warning">{t('Не больше {sum}', { sum: uzs(MAX_AMOUNT) })}</p>
      )}

      {!fixed && (
        <>
          <div className="mt-3.5">
            <StepLabel label={t('Быстрые суммы')} />
          </div>
          <div className="mt-2 grid grid-cols-4 gap-2">
            {PRESETS.map((p) => (
              <button
                type="button"
                key={p}
                disabled={frozen}
                className={clsx(
                  'choice focus-ring tnum h-11 rounded-md px-1 text-[13.5px] font-semibold disabled:cursor-not-allowed disabled:opacity-70',
                  digits === String(p) && 'choice-on',
                )}
                onClick={() => {
                  setDigits(String(p));
                  amountRef.current?.focus();
                }}
              >
                {groupDigits(String(p))}
              </button>
            ))}
          </div>
        </>
      )}

      {/* Five methods in one row: a narrow box (the bar's column, a phone) sets them smaller so «Наличные» stays whole, and
          only a box too narrow even for that takes three a row. */}
      <div className={clsx('[container-type:inline-size]', !(fixed && totalShown) && 'mt-[18px]')}>
        <StepLabel label={t('Способ оплаты')} hint={hints && keys ? 'Alt+1…5' : undefined} />
        <div
          role="radiogroup"
          aria-label={t('Способ оплаты')}
          className="mt-2 grid grid-cols-5 gap-2 [@container(max-width:419px)]:gap-1.5 [@container(max-width:349px)]:grid-cols-3"
        >
          {PAY_METHODS.map((m) => (
            <button
              type="button"
              role="radio"
              key={m.id}
              aria-checked={method === m.id}
              disabled={frozen}
              onClick={() => setMethod(m.id)}
              className={clsx(
                'choice focus-ring flex h-11 items-center justify-center gap-1.5 rounded-md px-1 text-[13.5px] font-semibold disabled:cursor-not-allowed disabled:opacity-60 [@container(max-width:419px)]:px-0.5 [@container(max-width:419px)]:text-[12px]',
                method === m.id && 'choice-on',
              )}
            >
              <span className="truncate">{t(m.label)}</span>
            </button>
          ))}
        </div>
      </div>

      {method === 'cash' && (
        <div className={clsx('grid grid-cols-[minmax(0,1fr)_20px_minmax(0,1fr)] items-end gap-2.5', 'mt-3.5')}>
          <div className="flex min-w-0 flex-col gap-2">
            <StepLabel htmlFor={receivedId} label={t('Получено наличными')} />
            <span className="relative block">
              <input
                id={receivedId}
                inputMode="numeric"
                autoComplete="off"
                autoFocus={autoFocus && fixed}
                readOnly={frozen}
                className="focus-ring tnum h-[52px] w-full rounded-md border border-line-field bg-bg/50 pl-4 pr-11 font-display text-xl font-medium tracking-[-0.01em] text-hi caret-accent placeholder:font-sans placeholder:text-[13px] placeholder:font-normal placeholder:tracking-normal placeholder:text-muted hover:border-line-field-hover focus-visible:border-transparent"
                value={groupDigits(received)}
                placeholder={t('необязательно')}
                onChange={(e) => setReceived(digitsOf(e.target.value))}
              />
              <span className="pointer-events-none absolute right-3.5 top-1/2 -translate-y-1/2 text-[13px] font-medium text-muted">
                {t('сум')}
              </span>
            </span>
          </div>
          <span aria-hidden="true" className="flex h-[52px] items-center justify-center text-muted">
            <ArrowRightIcon size={18} />
          </span>
          <div className="flex min-w-0 flex-col gap-2" aria-live="polite">
            <span
              className={clsx(
                'label-sm min-h-3',
                change === null ? '' : change >= 0 ? 'font-semibold text-accent' : 'font-semibold text-warning',
              )}
            >
              {change !== null && change < 0 ? t('Не хватает') : t('Сдача')}
            </span>
            <span
              className={clsx(
                'flex h-[52px] items-center justify-between gap-2 rounded-md border px-4',
                change === null
                  ? 'border-accent/10 bg-bg/30'
                  : change >= 0
                    ? 'border-accent/[0.34] bg-[linear-gradient(180deg,rgb(var(--c-accent)/0.12),rgb(var(--c-accent)/0.05))]'
                    : 'border-warning/40 bg-warning/[0.08]',
              )}
            >
              <span
                className={clsx(
                  'tnum min-w-0 truncate font-display text-[22px] font-medium leading-none tracking-[-0.01em]',
                  change === null ? 'text-muted' : change >= 0 ? 'text-white' : 'text-warning',
                )}
              >
                {change === null ? '—' : exactDigits(Math.abs(change))}
              </span>
              {change !== null && (
                <span className="shrink-0 text-[13px] font-medium leading-none text-dim">{t('сум')}</span>
              )}
            </span>
          </div>
        </div>
      )}

      <OwnerOpNote className="mt-3.5" />
      {(closed || (disabled && !closed)) && (
        <div className="mt-3.5 flex flex-col gap-2">
          <ShiftClosedNote />
          {disabled && !closed && <p className="text-xs text-muted">{disabled}</p>}
        </div>
      )}

      {unknown ? (
        <Button
          variant="primary"
          size="xl"
          className="mt-5"
          disabled={busy !== null}
          onClick={() => void send(unknown)}
        >
          {busy !== null
            ? '…'
            : t('Повторить · {sum} · {method}', {
                sum: moneyExact(unknown.amount),
                method: methodName(unknown.method),
              })}
        </Button>
      ) : (
        <Button
          variant="primary"
          size="xl"
          disabled={!ready || (method === 'cash' && cashShort)}
          className="mt-5 w-full"
          onClick={() => pay()}
        >
          {method === 'cash' && <CashIcon size={20} strong />}
          <span className="shrink-0">
            {busy !== null ? '…' : `${verb ?? t('Принять оплату')} · ${t(PAY_METHOD_LABEL[method])}`}
          </span>
          <span className="flex h-5 min-w-0 flex-1 flex-wrap items-center justify-end overflow-hidden">
            <span aria-hidden="true" className="h-5 w-0" />
            {busy === null && amount > 0 && (
              <span className="h-5 whitespace-nowrap text-[13px] font-semibold leading-5 opacity-80">
                {method === 'cash' ? cashSummary : moneyExact(amount)}
              </span>
            )}
          </span>
          {hints && (
            <Kbd onPrimary className="h-6 px-2 text-[10.5px]">
              Enter
            </Kbd>
          )}
        </Button>
      )}
      {error && (
        <Note tone="err" role="alert" className="mt-3">
          {error}
        </Note>
      )}
    </div>
  );
}

/** D-129: the reasons a desk gives for a bonus by hand, one tap each (the field stays free text). */
const BONUS_REASONS = ['Компенсация', 'Подарок', 'Акция', 'Постоянный клиент'];
const WITHDRAW_REASONS = ['Ошибочное начисление', 'Отмена подарка'];
/** `limits.cashierManualBonusLimit` the server applies when the owner never set one: 50 000 сум. */
export const DEFAULT_MANUAL_BONUS_LIMIT = 5_000_000;

/**
 * Who may credit a bonus by hand at this desk (D-129) and how much at once: the owner always, without a cap; a cashier
 * only once the owner switched «Кассир может начислять бонусы вручную» on, up to the owner's cap (0 — none).
 */
export function useManualBonus(): { allowed: boolean; limit: number } {
  const { staff, limits } = useClub();
  if (staff?.role === 'owner') return { allowed: true, limit: 0 };
  return {
    allowed: limits?.cashierManualBonus === true,
    limit: limits?.cashierManualBonusLimit ?? DEFAULT_MANUAL_BONUS_LIMIT,
  };
}

/**
 * «Бонусы» of the top-up sheet (D-129): a bonus credited by hand — or, «Списать», taken back — on the bonus account,
 * without money: no payment method, nothing into the drawer. The amount, a required reason (a tap on a usual one fills
 * it), then one button that says what happens: «Начислить бонус 20 000 сум». A lost answer offers only the same
 * operation again under the same key (D-46).
 */
function BonusBox({
  bonusBefore,
  limit,
  onDone,
  userId,
}: {
  /** The bonus account now (minor units); null — not known. */
  bonusBefore: number | null;
  /** The cap of one operation for this staff member (minor units); 0 — none. */
  limit: number;
  userId: string;
  onDone: (r: { amount: number; withdraw: boolean; bonusBalance: Money; reason: string }) => void;
}): JSX.Element {
  const amountId = useId();
  const reasonId = useId();
  const owner = useClub().staff?.role === 'owner';
  const closed = useShiftClosed();
  const held = useHeldKey();
  const [withdraw, setWithdraw] = useState(false);
  const [digits, setDigits] = useState('');
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // The operation whose answer was lost: only it may be sent again (same body, same key).
  const [unknown, setUnknown] = useState<{ amount: number; reason: string; withdraw: boolean } | null>(null);
  const amountRef = useRef<HTMLInputElement>(null);
  const amount = Number(digits || '0') * 100;
  const overLimit = limit > 0 && amount > limit;
  const tooHigh = amount > MAX_AMOUNT;
  const overBonus = withdraw && bonusBefore !== null && amount > bonusBefore;
  const ready =
    amount > 0 && reason.trim().length > 0 && !overLimit && !tooHigh && !overBonus && !closed && !busy && !unknown;
  const after = bonusBefore !== null && amount > 0 ? moneyParts(bonusBefore + (withdraw ? -amount : amount)) : null;

  const send = async (op: { amount: number; reason: string; withdraw: boolean }): Promise<void> => {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      const r = await adminApi.manualBonus(
        { userId, amount: op.amount, reason: op.reason, ...(op.withdraw ? { withdraw: true } : {}) },
        held.take(),
      );
      held.settle();
      setUnknown(null);
      onDone({ amount: op.amount, withdraw: op.withdraw, bonusBalance: r.bonusBalance, reason: op.reason });
    } catch (e) {
      held.settle(e);
      const lost = isLostAnswer(e);
      setUnknown(lost ? op : null);
      setError(
        lost
          ? t('Ответ сервера не пришёл: бонус мог начислиться. Повторите эту же операцию — дважды она не проведётся.')
          : describe(e),
      );
    } finally {
      setBusy(false);
    }
  };
  const submit = (): void => {
    if (ready) void send({ amount, reason: reason.trim(), withdraw });
  };
  const frozen = busy || unknown !== null;
  const reasons = withdraw ? WITHDRAW_REASONS : BONUS_REASONS;

  return (
    <div
      data-bonus-box
      className="flex flex-col"
      onKeyDown={(e) => {
        if (e.key === 'Enter' && e.target instanceof HTMLInputElement) {
          e.preventDefault();
          if (!e.repeat) submit();
        }
      }}
    >
      <div role="radiogroup" aria-label={t('Начислить или списать')} className="grid grid-cols-2 gap-2">
        {[false, true].map((w) => (
          <button
            type="button"
            role="radio"
            key={String(w)}
            aria-checked={withdraw === w}
            disabled={frozen}
            onClick={() => {
              setWithdraw(w);
              setError(null);
              held.reset();
            }}
            className={clsx(
              'choice focus-ring h-9 rounded-md px-2 text-[12.5px] font-semibold disabled:cursor-not-allowed disabled:opacity-60',
              withdraw === w && 'choice-on',
            )}
          >
            {w ? t('Списать бонусы') : t('Начислить бонус')}
          </button>
        ))}
      </div>

      <div className="mt-3.5">
        <StepLabel
          htmlFor={amountId}
          label={withdraw ? t('Сколько списать') : t('Сумма бонуса')}
          hint={limit > 0 ? t('Не больше {sum} за раз', { sum: moneyExact(limit) }) : undefined}
          active
        />
      </div>
      <div className="mt-2 flex h-[76px] items-center gap-4 rounded-md border border-transparent bg-bg/[0.62] pl-5 pr-[18px] transition-shadow duration-200 focus-within:shadow-glow [&:not(:focus-within)]:border-line-field">
        <span className="flex min-w-0 flex-1 items-baseline gap-2.5">
          <input
            id={amountId}
            ref={amountRef}
            inputMode="numeric"
            autoComplete="off"
            autoFocus
            readOnly={frozen}
            aria-readonly={frozen}
            className="tnum min-w-[1ch] max-w-full flex-[0_1_auto] bg-transparent font-display text-[36px] font-medium leading-none tracking-[-0.02em] text-hi caret-accent outline-none [field-sizing:content] placeholder:text-muted"
            value={groupDigits(digits)}
            placeholder="0"
            onChange={(e) => {
              setDigits(digitsOf(e.target.value));
              held.reset();
            }}
          />
          <span className="shrink-0 text-base font-medium leading-none text-muted">{t('сум')}</span>
        </span>
        {after && (
          <span className="flex shrink-0 flex-col items-end gap-[7px]">
            <span className="label-sm text-[9px]">{t('Бонусы станут')}</span>
            <span className="flex items-baseline gap-1 whitespace-nowrap">
              <span className="num-dot text-base leading-none text-accent">{after.num}</span>
              <span className="text-[10.5px] font-medium leading-none text-muted">{after.unit}</span>
            </span>
          </span>
        )}
      </div>
      {overLimit && (
        <p className="mt-2 text-xs font-medium text-warning">
          {t('Кассир может начислить не больше {sum} за раз', { sum: moneyExact(limit) })}
        </p>
      )}
      {tooHigh && !overLimit && (
        <p className="mt-2 text-xs font-medium text-warning">{t('Не больше {sum}', { sum: uzs(MAX_AMOUNT) })}</p>
      )}
      {overBonus && bonusBefore !== null && (
        <p className="mt-2 text-xs font-medium text-warning">
          {t('На бонусном счёте только {sum}', { sum: moneyExact(bonusBefore) })}
        </p>
      )}

      {!withdraw && (
        <div className="mt-3 grid grid-cols-4 gap-2">
          {PRESETS.map((p) => (
            <button
              type="button"
              key={p}
              disabled={frozen || (limit > 0 && p * 100 > limit)}
              className={clsx(
                'choice focus-ring tnum h-10 rounded-md px-1 text-[13px] font-semibold disabled:cursor-not-allowed disabled:opacity-50',
                digits === String(p) && 'choice-on',
              )}
              onClick={() => {
                setDigits(String(p));
                held.reset();
                amountRef.current?.focus();
              }}
            >
              {groupDigits(String(p))}
            </button>
          ))}
        </div>
      )}

      <div className="mt-[18px] flex flex-col gap-2">
        <StepLabel htmlFor={reasonId} label={t('Причина')} hint={t('обязательно')} />
        <div className="flex flex-wrap gap-1.5">
          {reasons.map((r) => (
            <button
              type="button"
              key={r}
              disabled={frozen}
              aria-pressed={reason === t(r)}
              className={clsx(
                'choice focus-ring h-8 rounded-full px-3 text-[12px] font-medium disabled:cursor-not-allowed disabled:opacity-60',
                reason === t(r) && 'choice-on',
              )}
              onClick={() => {
                setReason(t(r));
                held.reset();
              }}
            >
              {t(r)}
            </button>
          ))}
        </div>
        <input
          id={reasonId}
          autoComplete="off"
          maxLength={200}
          readOnly={frozen}
          className="focus-ring h-11 w-full rounded-md border border-line-field bg-bg/50 px-3.5 text-[13.5px] text-hi placeholder:text-muted hover:border-line-field-hover focus-visible:border-transparent"
          placeholder={t('Например: сбой ПК, день рождения')}
          value={reason}
          onChange={(e) => {
            setReason(e.target.value);
            held.reset();
          }}
        />
      </div>

      <p data-bonus-note className="mt-3.5 text-xs leading-5 text-muted">
        {withdraw
          ? t('Списывается с бонусного счёта, не ниже нуля. Деньги не возвращаются.')
          : t('Без оплаты: только на игровое время, в кассу и «Принято за смену» не входит.')}
        {owner && <> {t('Операция владельца: не войдёт в смену кассира.')}</>}
      </p>
      {closed && (
        <div className="mt-3.5">
          <ShiftClosedNote />
        </div>
      )}

      <Button
        variant="primary"
        size="xl"
        className="mt-5 w-full"
        disabled={unknown ? busy : !ready}
        onClick={() => {
          if (unknown) void send(unknown);
          else submit();
        }}
      >
        <span className="min-w-0 truncate">
          {busy
            ? '…'
            : unknown
              ? t('Повторить · {sum}', { sum: moneyExact(unknown.amount) })
              : withdraw
                ? amount > 0
                  ? t('Списать бонусы {sum}', { sum: moneyExact(amount) })
                  : t('Списать бонусы')
                : amount > 0
                  ? t('Начислить бонус {sum}', { sum: moneyExact(amount) })
                  : t('Начислить бонус')}
        </span>
      </Button>
      {error && (
        <Note tone="err" role="alert" className="mt-3">
          {error}
        </Note>
      )}
    </div>
  );
}

/** Who is being topped up: enough to show whose balance moves. */
export interface Payee {
  id: string;
  displayName: string;
  balance: Money;
  bonus?: Money | null;
}

/** «Чек»: prints the slip of the money just taken. */
export function ReceiptButton({
  receipt,
  className,
  size,
}: {
  receipt: ReceiptData;
  className?: string;
  size?: ButtonSize;
}): JSX.Element {
  return (
    <Button size={size} className={className} onClick={() => void printDocument(<Receipt r={receipt} />, 'receipt')}>
      {t('Чек')}
    </Button>
  );
}

/**
 * The footer of a money sheet (spec §7.9): whose shift takes the money (the green dot), and «Esc отмена». It never says
 * «Смена открыта» (that line belongs to the shift page alone); without a shift it leaves the left side to the box's own
 * note. Once the money is taken (`done`) there is nothing left to cancel: Esc only closes the sheet, and it says so.
 */
export function PayFooter({ done = false }: { done?: boolean } = {}): JSX.Element {
  const { shift } = useShift();
  return (
    <>
      <span className="flex min-w-0 items-center gap-[9px] font-medium">
        {shift && (
          <>
            <StatusDot tone="ok" />
            <span className="truncate">{t('Смена · {name}', { name: shift.staffName })}</span>
          </>
        )}
      </span>
      <span className={clsx('flex shrink-0 items-center gap-2 text-xs text-muted', KEY_HINT)}>
        <Kbd className="h-[22px] px-[7px] text-text">Esc</Kbd>
        {done ? t('закрыть') : t('отмена')}
      </span>
    </>
  );
}

/**
 * Where a top-up happens, for the sheet's header: from a seat it is the PC, its zone and the game being played, with the
 * game's art as a 150 px hero (spec §7); from the client search there is none and the header is plain.
 */
export interface TopUpContext {
  /** Mono line over the title: «ПК 02 · STANDARD · COUNTER-STRIKE 2». */
  caption?: string;
  /** The hero picture (the game's hero or cover); none — the plain header with the caption. */
  art?: string | null;
  /** Under the title over the hero: «@dilnoza · ••4521». */
  sub?: string;
}

/** The sheet's hero: the game's art under its scrims, the caption, the title with a dim «·», the client's handle. */
function TopUpHero({ title, context }: { title: string; context: TopUpContext }): JSX.Element {
  const cut = title.indexOf(' · ');
  return (
    <div className="relative h-[150px] shrink-0 overflow-hidden [@media(max-height:840px)]:h-[112px]">
      <GameArt src={context.art} variant="hero" edge />
      <div className="absolute left-6 right-[62px] top-3.5 flex h-9 items-center">
        {context.caption && <span className="label-sm truncate text-text/[0.86]">{context.caption}</span>}
      </div>
      <div className="absolute inset-x-6 bottom-3.5">
        <h2 className="truncate font-display text-[26px] font-medium leading-[1.1] tracking-[-0.02em] text-white [text-shadow:0_2px_12px_rgb(0_0_0/0.6)]">
          {cut > 0 ? (
            <>
              {title.slice(0, cut)} <span className="text-artlabel">·</span> {title.slice(cut + 3)}
            </>
          ) : (
            title
          )}
        </h2>
        {context.sub && (
          <p className="mt-2 truncate text-xs leading-none text-text/80 [text-shadow:0_1px_3px_rgb(0_0_0/0.8)]">
            {context.sub}
          </p>
        )}
      </div>
    </div>
  );
}

/**
 * Top-up of one client's balance as a sheet: the client, the pay box, then the new balance. Used by the seat panel
 * ("Пополнить", F2; with the seat as `context`, so the game's art heads it) and the top-bar search; guests are never
 * topped up (D-36), their debts go through the settle sheet.
 */
export function TopUpSheet({
  payee,
  initial,
  title,
  context,
  onClose,
  onDone,
}: {
  payee: Payee;
  initial?: number;
  title?: string;
  context?: TopUpContext;
  onClose: () => void;
  onDone?: () => void;
}): JSX.Element {
  const club = useClub();
  const manual = useManualBonus();
  // D-129: «Основной баланс» — money, «Бонусы» — a bonus by hand, without money (when this staff member may).
  const [target, setTarget] = useState<'main' | 'bonus'>('main');
  const [bonusDone, setBonusDone] = useState<{
    amount: number;
    withdraw: boolean;
    bonusBalance: Money;
    reason: string;
  } | null>(null);
  const [done, setDone] = useState<{
    paid: number;
    method: PayMethod;
    balance: Money;
    change: number | null;
    /** The tier or x2 bonus credited to the bonus account (D-106). */
    bonus: number;
    receipt: ReceiptData;
  } | null>(null);
  const heading = title ?? t('Пополнить · {name}', { name: payee.displayName });
  const balance = moneyParts((done?.balance ?? payee.balance).amount);
  // After the top-up the well shows the bonus it credited too (D-106), as the balance well shows the new balance.
  const bonusNow = bonusDone
    ? bonusDone.bonusBalance.amount
    : payee.bonus || done?.bonus
      ? (payee.bonus?.amount ?? 0) + (done?.bonus ?? 0)
      : null;
  const bonus = bonusNow !== null ? moneyParts(bonusNow) : null;
  return (
    <Sheet
      title={heading}
      onClose={onClose}
      caption={context?.art ? undefined : context?.caption}
      hero={context?.art ? <TopUpHero title={heading} context={context} /> : undefined}
      footer={<PayFooter done={done !== null || bonusDone !== null} />}
    >
      <dl className="grid grid-cols-2 gap-2">
        <div className="well flex h-[60px] flex-col justify-between px-3.5 py-3">
          <dt className="label-sm">{t('Баланс')}</dt>
          <dd className="flex items-baseline gap-[5px] whitespace-nowrap">
            <span className="num-dot text-xl leading-none text-hi">{balance.num}</span>
            <span className="text-[11.5px] font-medium leading-none text-muted">{balance.unit}</span>
          </dd>
        </div>
        <div className="well flex h-[60px] flex-col justify-between px-3.5 py-3">
          <dt className="label-sm">{t('Бонусы')}</dt>
          <dd className="flex items-baseline gap-[5px] whitespace-nowrap">
            {bonus ? (
              <>
                {/* The accent only for a real bonus: an empty «0» does not draw the eye. */}
                <span className={clsx('num-dot text-xl leading-none', (bonusNow ?? 0) > 0 ? 'text-accent' : 'text-hi')}>
                  {bonus.num}
                </span>
                <span className="text-[11.5px] font-medium leading-none text-muted">{bonus.unit}</span>
              </>
            ) : (
              <span className="num-dot text-xl leading-none text-muted">—</span>
            )}
          </dd>
        </div>
      </dl>
      {manual.allowed && !done && !bonusDone && (
        <div role="radiogroup" aria-label={t('Куда зачислить')} className="grid grid-cols-2 gap-2">
          {(['main', 'bonus'] as const).map((k) => (
            <button
              type="button"
              role="radio"
              key={k}
              aria-checked={target === k}
              onClick={() => setTarget(k)}
              className={clsx(
                'choice focus-ring h-11 rounded-md px-2 text-[13.5px] font-semibold',
                target === k && 'choice-on',
              )}
            >
              {k === 'main' ? t('Основной баланс') : t('Бонусы')}
            </button>
          ))}
        </div>
      )}
      {bonusDone ? (
        <>
          <Note tone="ok" role="status">
            <span data-manual-bonus-done>
              {bonusDone.withdraw
                ? t('Бонусы списаны · {sum} · на бонусах {bonus}', {
                    sum: moneyExact(bonusDone.amount),
                    bonus: money(bonusDone.bonusBalance),
                  })
                : t('Бонус начислен · {sum} · на бонусах {bonus}', {
                    sum: moneyExact(bonusDone.amount),
                    bonus: money(bonusDone.bonusBalance),
                  })}
            </span>
            <span className="mt-1 block">{bonusDone.reason}</span>
          </Note>
          <Button variant="primary" autoFocus onClick={onClose}>
            {t('Готово')}
          </Button>
        </>
      ) : target === 'bonus' && manual.allowed && !done ? (
        <BonusBox
          userId={payee.id}
          bonusBefore={payee.bonus ? payee.bonus.amount : null}
          limit={manual.limit}
          onDone={(r) => {
            setBonusDone(r);
            onDone?.();
          }}
        />
      ) : done ? (
        <>
          <Note tone="ok" role="status">
            {t('Баланс пополнен · {sum} · {method} · теперь {balance}', {
              sum: uzs(done.paid),
              method: methodName(done.method),
              balance: money(done.balance),
            })}
            {done.change !== null && done.change > 0 && (
              <span className="mt-1 block font-semibold">{t('Сдача: {sum}', { sum: moneyExact(done.change) })}</span>
            )}
            {done.bonus > 0 && (
              <span data-topup-bonus className="mt-1 block">
                {t('Бонус {sum} — на бонусный счёт, только на время', { sum: moneyExact(done.bonus) })}
              </span>
            )}
          </Note>
          <div className="grid grid-cols-2 gap-2">
            <ReceiptButton receipt={done.receipt} />
            <Button variant="primary" autoFocus onClick={onClose}>
              {t('Готово')}
            </Button>
          </div>
        </>
      ) : (
        <PayBox
          initial={initial}
          amountLabel={t('Сумма пополнения')}
          verb={t('Пополнить')}
          balanceBefore={payee.balance.amount}
          bonusOf={
            club.bonusRules
              ? (amount) =>
                  topUpBonusPreview(amount, payee.balance.amount, club.bonusRules ?? { tiers: [], promo: null })
              : undefined
          }
          onPay={async (p) => {
            const r = await adminApi.topUp({ userId: payee.id, amount: p.amount, method: p.method }, p.key);
            setDone({
              paid: p.amount,
              method: p.method,
              balance: r.balance,
              change: p.received !== null ? p.received - p.amount : null,
              bonus: r.bonus?.amount ?? 0,
              receipt: {
                kind: 'topup',
                at: r.transaction.createdAt,
                ref: r.transaction.id,
                club: club.clubName,
                cashier: club.staff?.name ?? null,
                client: payee.displayName,
                guest: false,
                pc: null,
                paid: { amount: p.amount, method: p.method },
                received: p.received,
                balance: r.balance.amount,
              },
            });
            onDone?.();
          }}
        />
      )}
    </Sheet>
  );
}
