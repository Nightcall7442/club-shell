/**
 * The status line's pay-as-you-go meter (D-115): while the player's own session runs by the minute from the balance,
 * «Оплата по факту · 15 000 сум/час» and how long the money still pays for (balance + bonus, D-106, less what the
 * session has cost so far — the server settles at the end). The timer beside it shows the time played and what it has
 * cost. Not for the desk's postpaid (paid at the desk, no cap) or prepaid time.
 */
import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { formatPrice } from '@/components/ui/PriceNote';
import { useLocale } from '@/hooks/useLocale';
import { usePrice } from '@/hooks/usePrice';
import { useSession } from '@/hooks/useSession';
import { minutesCovered } from '@/lib/autoStart';
import { timeFunds } from '@/lib/bonus';
import { formatDurationSec } from '@/lib/format';
import { useAuthStore } from '@/store/auth';
import { selectTariff, useWalletStore } from '@/store/wallet';

export function PayAsYouGoMeter(): JSX.Element | null {
  const { t } = useTranslation();
  const { locale } = useLocale();
  const s = useSession();
  const own = s.isOpen && s.isOpenEnded && !s.isPayAtDesk && !s.isGuest && s.session?.isPrepaid === false;
  const tariff = useWalletStore(selectTariff(own ? s.tariffId : null));
  const walletBalance = useWalletStore((w) => w.balance?.amount ?? null);
  const walletBonus = useWalletStore((w) => w.balance?.bonus ?? null);
  const userBalance = useAuthStore((a) => a.user?.balance ?? null);
  const userBonus = useAuthStore((a) => a.user?.bonus ?? null);
  const price = usePrice(own ? tariff : null, null);
  // A session restored after a restart, or opened before the tariffs were read: the rate needs them.
  const needTariffs = useWalletStore((w) => own && w.tariffs.length === 0);
  useEffect(() => {
    if (needTariffs) {
      void useWalletStore.getState().loadTariffs();
    }
  }, [needTariffs]);
  if (!own || !price) {
    return null;
  }
  const balance = walletBalance ?? userBalance;
  const funds = balance ? timeFunds(balance, walletBonus ?? userBonus).amount : null;
  const minutes = funds === null ? null : minutesCovered(funds, s.cost?.amount ?? 0, price.amount);
  const rate = t('session.payg.rate', { price: formatPrice(price, locale) });
  const covers = minutes === null ? null : formatDurationSec(minutes * 60, { compact: true });
  const low = minutes !== null && minutes <= 10;
  const status = t('session.payg.status', { price: formatPrice(price, locale), duration: covers ?? '—' });
  return (
    <div
      role="status"
      data-testid="payg-meter"
      aria-label={status}
      title={status}
      className="flex h-12 shrink-0 items-center gap-3 px-2"
    >
      <span className="flex flex-col leading-tight">
        <span className="hud-label whitespace-nowrap">{t('session.payg.rateLabel')}</span>
        <span className="tnum whitespace-nowrap text-sm font-semibold text-text">{rate}</span>
      </span>
      {covers !== null && (
        /* A 1366 px status line has no room for it next to «Завершить и выйти»: the label (and title) still say it. */
        <span className="hidden flex-col border-l border-text/15 pl-3 leading-tight min-[1600px]:flex">
          <span className="hud-label whitespace-nowrap">{t('session.payg.coversLabel')}</span>
          <span className={`tnum whitespace-nowrap text-sm font-semibold ${low ? 'text-danger' : 'text-text'}`}>
            {t('session.payg.covers', { duration: covers })}
          </span>
        </span>
      )}
    </div>
  );
}
