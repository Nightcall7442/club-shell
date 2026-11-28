/**
 * The two HUD bars that frame every authenticated screen, like a game's pause menu.
 *
 * - Top: club mark and the PC line (name · zone · graphics card · Hz, → the PC block on Home), the section tabs
 *   (`LB` · tabs · `RB`), a link dot only while the link is down, the PC's vitals (temperatures, FPS in a game), the
 *   clock, one sound-and-language menu that shows the volume, and lock.
 * - Bottom (status line): the player (→ profile), time left (→ add time), the pay-as-you-go rate and what the money
 *   still covers (D-115), balance (→ wallet / top up), the dock of open programs in the middle (→ bring one to the
 *   front), the controller prompts for what the buttons do here and "end and leave" at the right end.
 *
 * Every control is a `data-nav` button.
 */
import { useCallback, useEffect, useRef, useState } from 'react';
import clsx from 'clsx';
import { useTranslation } from 'react-i18next';
import { useLocation, useNavigate } from 'react-router-dom';
import type { Locale, Money } from '@clubshell/contracts';
import { Avatar } from '@/components/ui/Avatar';
import { Button } from '@/components/ui/Button';
import { DotAmount } from '@/components/ui/DotAmount';
import { Popover } from '@/components/ui/Popover';
import { useGamepadConnected } from '@/hooks/useGamepad';
import { useTweenedNumber } from '@/hooks/useTweenedNumber';
import { useLocale } from '@/hooks/useLocale';
import { useSession } from '@/hooks/useSession';
import { formatMoney } from '@/lib/format';
import { formatClock, serverNow } from '@/lib/time';
import { NavBar, visibleNavItems } from '@/screens/Desktop/NavBar';
import { PayAsYouGoMeter } from '@/screens/Desktop/PayAsYouGoMeter';
import { LeaveButton } from '@/screens/Desktop/LeaveButton';
import { RunningDock } from '@/screens/Desktop/RunningDock';
import { PlusButton, SessionTimer } from '@/screens/Desktop/SessionTimer';
import { PcBadge } from '@/screens/Pc/PcBadge';
import { PcVitals } from '@/screens/Pc/PcVitals';
import { useNotificationsStore } from '@/store/notifications';
import { selectFeatures, useSettingsStore } from '@/store/settings';
import { useWalletStore } from '@/store/wallet';
import { ClubMark } from '@/components/brand/ClubMark';
import { useClub, useScreenLook } from '@/hooks/useClub';
import { logoBox, nameClass } from '@/lib/look';

// ---------------------------------------------------------------------------------------------------------------------
// Icons
// ---------------------------------------------------------------------------------------------------------------------

const svgProps = {
  viewBox: '0 0 24 24',
  fill: 'none',
  stroke: 'currentColor',
  strokeWidth: 2,
  strokeLinecap: 'round',
  strokeLinejoin: 'round',
  'aria-hidden': true,
} as const;

const IconVolume = ({ muted }: { muted: boolean }): JSX.Element => (
  <svg {...svgProps}>
    <path d="M4 10v4h3l5 4V6L7 10H4Z" />
    {muted ? <path d="M16 9l5 6M21 9l-5 6" /> : <path d="M15.5 8.5a5 5 0 0 1 0 7M18.5 5.5a9 9 0 0 1 0 13" />}
  </svg>
);
const IconLock = (): JSX.Element => (
  <svg {...svgProps}>
    <rect x="5" y="11" width="14" height="10" rx="2" />
    <path d="M8 11V7a4 4 0 0 1 8 0v4" />
  </svg>
);
const IconGlobe = (): JSX.Element => (
  <svg {...svgProps}>
    <circle cx="12" cy="12" r="9" />
    <path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18" />
  </svg>
);

// ---------------------------------------------------------------------------------------------------------------------
// Clock
// ---------------------------------------------------------------------------------------------------------------------

export function Clock({ format }: { format: string }): JSX.Element {
  const { t } = useTranslation();
  const [now, setNow] = useState(() => serverNow());
  useEffect(() => {
    const id = setInterval(() => setNow(serverNow()), 1000);
    return () => clearInterval(id);
  }, []);
  return (
    <time
      dateTime={now.toISOString()}
      aria-label={t('desktop.clock')}
      className="num-dot text-2xl leading-none text-text"
    >
      {formatClock(now, format)}
    </time>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Sound and language (one menu: both are set once per visit; the trigger shows the volume, so a glance tells it)
// ---------------------------------------------------------------------------------------------------------------------

const VOLUME_COMMIT_MS = 150;

export function SystemMenu(): JSX.Element {
  const { t } = useTranslation();
  const volume = useSettingsStore((s) => s.settings.volume);
  const muted = useSettingsStore((s) => s.settings.muted);
  const setVolume = useSettingsStore((s) => s.setVolume);
  const toggleMute = useSettingsStore((s) => s.toggleMute);
  const { locale, setLocale, locales, names } = useLocale();
  const pushError = useNotificationsStore((s) => s.pushError);
  const [open, setOpen] = useState(false);
  const [local, setLocal] = useState(volume);
  const timer = useRef<number | null>(null);

  useEffect(() => setLocal(volume), [volume]);
  useEffect(
    () => () => {
      if (timer.current !== null) {
        window.clearTimeout(timer.current);
      }
    },
    [],
  );

  const commit = (level: number): void => {
    setLocal(level);
    if (timer.current !== null) {
      window.clearTimeout(timer.current);
    }
    timer.current = window.setTimeout(() => {
      timer.current = null;
      setVolume(level, false).catch((e: unknown) => pushError(e, t('desktop.volume')));
    }, VOLUME_COMMIT_MS);
  };

  const close = useCallback(() => setOpen(false), []);
  const silent = muted || volume === 0;
  // The trigger shows the level, so its name says it too.
  const level = silent ? t('settings.muted') : t('settings.volumeLevel', { level: volume });

  const choose = (next: Locale): void => {
    setOpen(false);
    if (next !== locale) {
      setLocale(next).catch((e: unknown) => pushError(e, t('desktop.language')));
    }
  };

  return (
    <Popover
      open={open}
      onClose={close}
      label={t('desktop.soundAndLanguage')}
      className="w-72"
      trigger={
        <Button
          variant="ghost"
          className="!gap-1.5 !px-2.5 text-muted hover:text-text"
          data-popover-trigger="true"
          aria-label={`${t('desktop.soundAndLanguage')}, ${level}`}
          title={t('desktop.soundAndLanguage')}
          aria-haspopup="dialog"
          aria-expanded={open}
          icon={<IconVolume muted={silent} />}
          onClick={() => setOpen((v) => !v)}
        >
          {silent ? null : <span className="num-dot text-base leading-none">{volume}</span>}
        </Button>
      }
    >
      <div className="flex flex-col gap-3">
        <div className="flex items-center justify-between">
          <span className="hud-label">{t('desktop.volume')}</span>
          <span className="num-dot text-lg leading-none text-text">{local}%</span>
        </div>
        <input
          type="range"
          min={0}
          max={100}
          step={5}
          value={local}
          data-nav="true"
          aria-label={t('desktop.volume')}
          onChange={(e) => commit(Number(e.currentTarget.value))}
          className="focus-ring h-2 w-full cursor-pointer"
        />
        <Button
          variant="secondary"
          size="md"
          block
          icon={<IconVolume muted={!muted} />}
          onClick={() => toggleMute().catch((e: unknown) => pushError(e, t('desktop.volume')))}
        >
          {muted ? t('desktop.unmute') : t('desktop.mute')}
        </Button>
      </div>
      <div className="my-3 h-px bg-text/10" aria-hidden="true" />
      <p className="hud-label mb-2 flex items-center gap-2">
        <span className="inline-flex h-4 w-4" aria-hidden="true">
          <IconGlobe />
        </span>
        {t('desktop.language')}
      </p>
      <ul role="listbox" aria-label={t('desktop.language')} className="flex flex-col gap-1">
        {locales.map((l) => (
          <li key={l} role="none">
            <button
              type="button"
              role="option"
              aria-selected={l === locale}
              data-nav="true"
              onClick={() => choose(l)}
              className={clsx(
                'focus-ring flex w-full items-center justify-between rounded-md px-3 py-2 text-left text-base transition-colors duration-[var(--dur-fast)]',
                l === locale
                  ? 'bg-accent/10 text-text shadow-[inset_2px_0_0_rgb(var(--c-accent))]'
                  : 'text-text hover:bg-text/[0.06]',
              )}
            >
              <span>{names[l]}</span>
              <span className="font-mono text-[0.65rem] uppercase tracking-[0.12em] text-muted">{l}</span>
            </button>
          </li>
        ))}
      </ul>
    </Popover>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Connectivity
// ---------------------------------------------------------------------------------------------------------------------

/** A dot that only appears when something is wrong: a green "all fine" light is one more thing to look past. */
export function ConnectivityIndicator(): JSX.Element | null {
  const { t } = useTranslation();
  const agentConnected = useNotificationsStore((s) => s.agentConnected);
  const server = useNotificationsStore((s) => s.serverConnectivity);
  if (agentConnected && server === 'online') {
    return null;
  }
  const label = agentConnected ? t('desktop.serverOffline') : t('kiosk.agentDisconnected');
  return (
    <span
      role="status"
      title={label}
      aria-label={`${t('desktop.connection')}: ${label}`}
      className="inline-flex h-5 w-5 shrink-0 items-center justify-center"
    >
      <span
        aria-hidden="true"
        className={clsx('h-2 w-2 rounded-full', agentConnected ? 'bg-accent' : 'anim-live-dot bg-danger')}
      />
    </span>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Balance
// ---------------------------------------------------------------------------------------------------------------------

/**
 * Balance in the status line: opens the wallet, where top-ups live; the "+" says so when top-ups are enabled. The bonus
 * account (D-106) sits next to it in the accent, its rule as the hint: it pays play time only.
 */
function BalanceButton({ amount, bonus, topUp }: { amount: Money; bonus: Money | null; topUp: boolean }): JSX.Element {
  const { t } = useTranslation();
  const { locale } = useLocale();
  const navigate = useNavigate();
  const money = formatMoney(amount, locale);
  const counting = useTweenedNumber(amount.amount);
  const shownBonus = bonus !== null && bonus.amount > 0 ? bonus : null;
  const said = shownBonus
    ? `${t('desktop.balance')}: ${money}. ${t('wallet.bonus')}: ${formatMoney(shownBonus, locale)} (${t('wallet.bonusOnlyTime')})`
    : `${t('desktop.balance')}: ${money}`;
  const hint = [shownBonus ? t('wallet.bonusOnlyTime') : null, topUp ? t('desktop.topUp') : null].filter(Boolean);
  return (
    <button
      type="button"
      data-nav="true"
      aria-label={topUp ? `${said}. ${t('desktop.topUp')}` : said}
      title={hint.length > 0 ? hint.join(' · ') : undefined}
      onClick={() => navigate('/wallet')}
      className="focus-ring group flex h-12 items-center gap-3 rounded-md px-3 text-left transition-colors duration-[var(--dur-fast)] hover:bg-text/[0.04]"
    >
      <span className="hud-label">{t('desktop.balance')}</span>
      <DotAmount
        value={formatMoney({ ...amount, amount: counting }, locale)}
        className="text-[1.45rem] leading-none text-text"
      />
      {shownBonus && (
        <span data-bonus className="flex items-center gap-2 border-l border-text/15 pl-3">
          <span className="hud-label">{t('wallet.bonus')}</span>
          <DotAmount value={formatMoney(shownBonus, locale)} className="text-[1.15rem] leading-none text-accent" />
        </span>
      )}
      {topUp && <PlusButton />}
    </button>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Controller prompts
// ---------------------------------------------------------------------------------------------------------------------

/** A face-button glyph (Ⓐ-style disc) with what it does here. */
function Prompt({ glyph, label, round = true }: { glyph: string; label: string; round?: boolean }): JSX.Element {
  return (
    <span className="flex items-center gap-2 whitespace-nowrap">
      <span
        aria-hidden="true"
        className={clsx(
          'inline-flex h-6 min-w-6 items-center justify-center border border-text/25 px-1 font-mono text-[0.62rem] font-medium text-text',
          round ? 'rounded-full' : 'rounded-md',
        )}
      >
        {glyph}
      </span>
      <span className="hud-label text-text/70">{label}</span>
    </span>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Top bar
// ---------------------------------------------------------------------------------------------------------------------

export function TopBar(): JSX.Element {
  const { t } = useTranslation();
  const club = useClub();
  const look = useScreenLook('desktop');
  const navigate = useNavigate();
  const features = useSettingsStore(selectFeatures);
  const showClock = useSettingsStore((s) => s.shellConfig?.ui.showClock ?? true);
  const clockFormat = useSettingsStore((s) => s.shellConfig?.ui.clockFormat ?? 'HH:mm');
  const pushError = useNotificationsStore((s) => s.pushError);
  const { isActive, isGuest, lock, busy } = useSession();
  const [locking, setLocking] = useState(false);

  const onLock = async (): Promise<void> => {
    setLocking(true);
    try {
      await lock('user');
      navigate('/lock');
    } catch (e) {
      pushError(e, t('session.lockTitle'));
    } finally {
      setLocking(false);
    }
  };

  return (
    <div className="grid h-full w-full grid-cols-[1fr_auto_1fr] items-center gap-[var(--gap)] px-[var(--gutter)]">
      {/* Club mark + PC */}
      {/* The owner may hide the logo or the name, or size the logo (D-105); the PC line stays. */}
      <div className="flex min-w-0 items-center gap-3" data-testid="topbar-brand" data-size={look.logo.size}>
        {look.logo.show &&
          (look.logo.size === 'm' ? (
            <ClubMark className="h-6 w-6" />
          ) : (
            <ClubMark size={logoBox('desktop', look.logo.size)} />
          ))}
        <div className="min-w-0 leading-tight">
          {look.logo.name && (
            <div
              className={clsx(
                'truncate font-display font-normal tracking-tight text-text',
                nameClass('desktop', look.logo.size),
              )}
            >
              {club.name}
            </div>
          )}
          <PcBadge className={clsx(look.logo.name && 'mt-0.5')} />
        </div>
      </div>

      <NavBar className="justify-center" />

      <div className="flex items-center justify-end gap-2">
        <ConnectivityIndicator />
        {/* Many section tabs leave the right side little room: the vitals keep one reading then. */}
        <PcVitals compact={visibleNavItems(features).length > 6} />
        {showClock && <Clock format={clockFormat} />}
        <span aria-hidden="true" className="mx-2 h-6 w-px bg-text/15" />
        <SystemMenu />
        {/* A guest has no PIN or password to unlock with (the Agent refuses a guest's lock: `guestLock`). */}
        {isActive && !isGuest && (
          <Button
            variant="ghost"
            iconOnly
            aria-label={t('desktop.lock')}
            title={t('desktop.lock')}
            className="h-10 w-10 text-muted hover:text-text"
            loading={locking || busy}
            icon={<IconLock />}
            onClick={() => void onLock()}
          />
        )}
      </div>
    </div>
  );
}

// ---------------------------------------------------------------------------------------------------------------------
// Status line
// ---------------------------------------------------------------------------------------------------------------------

export function StatusBar(): JSX.Element {
  const { t } = useTranslation();
  const navigate = useNavigate();
  // The avatar is the only way to the profile, so it carries the "you are here" state.
  const onProfile = useLocation().pathname.startsWith('/profile');
  const features = useSettingsStore(selectFeatures);
  const { user, isGuest } = useSession();
  // The wallet store follows `wallet.updated`; the user record only refreshes on login.
  const walletBalance = useWalletStore((w) => w.balance?.amount ?? null);
  const balance = walletBalance ?? user?.balance ?? null;
  const walletBonus = useWalletStore((w) => w.balance?.bonus ?? null);
  const bonus = walletBonus ?? user?.bonus ?? null;
  const role = isGuest ? t('desktop.guestBadge') : user?.role === 'vip' ? t('desktop.vipBadge') : null;
  const pad = useGamepadConnected();

  // Three columns like the top bar, so the dock sits under the section tabs. The player's side has no `min-w-0`: its
  // content is the column's minimum, so on a narrow screen the dock moves right instead of squeezing the name away.
  return (
    <div className="grid h-full w-full grid-cols-[1fr_auto_1fr] items-center gap-[var(--gap)] border-t border-[color:var(--hairline)] bg-bg/90 px-[var(--gutter)]">
      <div className="col-start-1 flex items-center gap-2">
        {user && (
          <button
            type="button"
            data-nav="true"
            aria-label={`${t('desktop.userMenu')}: ${user.displayName}`}
            aria-current={onProfile ? 'page' : undefined}
            disabled={!features.profile}
            onClick={() => navigate('/profile')}
            className={clsx(
              'focus-ring flex h-12 min-w-0 items-center gap-2.5 rounded-md pl-1.5 pr-3 text-left transition-colors duration-[var(--dur-fast)] hover:bg-text/[0.04] disabled:cursor-default disabled:hover:bg-transparent',
              onProfile && 'bg-text/[0.08]',
            )}
          >
            <Avatar name={user.displayName} src={user.avatarUrl ?? null} size="sm" />
            <span className="min-w-0 leading-tight">
              <span className="block max-w-[12rem] truncate text-sm font-medium text-text">{user.displayName}</span>
              {role && <span className="hud-label block truncate">{role}</span>}
            </span>
          </button>
        )}
        <span aria-hidden="true" className="mx-1 h-6 w-px bg-text/15" />
        <SessionTimer compact />
        <PayAsYouGoMeter />
        {balance && <BalanceButton amount={balance} bonus={bonus} topUp={features.topup} />}
      </div>

      <div className="col-start-2">
        <RunningDock />
      </div>

      <div className="col-start-3 flex items-center justify-end gap-6">
        {/* Controller prompts only with a pad connected: a keyboard player already knows Enter and Esc. */}
        {pad && (
          <div aria-label={t('desktop.prompts.title')} className="flex items-center gap-6">
            <Prompt glyph="A" label={t('desktop.prompts.select')} />
            <Prompt glyph="B" label={t('desktop.prompts.back')} />
            <Prompt glyph="LB RB" label={t('desktop.prompts.sections')} round={false} />
          </div>
        )}
        <LeaveButton />
      </div>
    </div>
  );
}
