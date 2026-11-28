/**
 * Store entry point. `bootstrapStores()` loads settings → theme + i18n + system info → auth status (+ session),
 * then wires every Agent/kiosk event listener and cross-store reaction exactly once. `resetStores()` clears the
 * user-scoped slices on logout (listeners stay, the lock screen still needs them); `teardownStores()` removes
 * the listeners and timers (HMR / tests) so a later `bootstrapStores()` starts clean.
 */
import type { PcReadiness, Session } from '@clubshell/contracts';
import i18n, { initI18n } from '@/i18n';
import { gameExitView } from '@/lib/gameExit';
import { LinkGrace } from '@/lib/linkGrace';
import { shouldAdoptSignIn } from '@/lib/idlePolicy';
import { log } from '@/lib/logger';
import { syncToast } from '@/lib/playerSync';
import { clearQuoteCache } from '@/lib/quotes';
import { api, events, isTauri } from '@/lib/tauri';
import { setAccentOverride, setDisplayFont } from '@/theme/themes';
import { useAuthStore } from './auth';
import { useChatStore } from './chat';
import { isLaunchCancelled, useGamesStore } from './games';
import { stopToastTimer, useNotificationsStore } from './notifications';
import { startSessionTicker, stopSessionTicker, useSessionStore } from './session';
import { useSettingsStore } from './settings';
import { useShopStore } from './shop';
import { useThemeStore } from './theme';
import { useWalletStore } from './wallet';

export * from './auth';
export * from './chat';
export * from './games';
export * from './notifications';
export * from './session';
export * from './settings';
export * from './shop';
export * from './theme';
export * from './wallet';

let bootPromise: Promise<void> | null = null;
let unsubscribes: (() => void)[] = [];

const t = (key: string, vars?: Record<string, unknown>): string => i18n.t(key, vars);

/**
 * The PC's readiness (SHELL_CHANGES 86), from `sys.readinessChanged` or from {@link startReadinessPoll}: the sign-in
 * screen opens once the games disks are attached, with a fresh game list.
 */
function applyReadiness(r: PcReadiness): void {
  const before = useAuthStore.getState().readiness?.state;
  useAuthStore.getState().onReadiness(r);
  if (r.state === 'ready' && before !== 'ready') {
    void useGamesStore.getState().load(true);
  }
}

/** How often readiness is re-read while the PC is not ready yet. */
const READINESS_POLL_MS = 5_000;

/**
 * While the screen says «Подготовка ПК…» or «ПК не готов…», readiness is re-read from `auth.status` every 5 s, so a
 * lost `sys.readinessChanged` never keeps the PC closed (SHELL_CHANGES 88). Quiet when ready or unknown.
 */
function startReadinessPoll(): () => void {
  let busy = false;
  const timer = setInterval(() => {
    const state = useAuthStore.getState().readiness?.state;
    if (busy || state === undefined || state === 'ready') {
      return;
    }
    busy = true;
    api.auth
      .status()
      .then(
        (res) => {
          if (res.readiness) {
            applyReadiness(res.readiness);
          }
        },
        (e: unknown) => log.debug('readiness poll failed', e),
      )
      .finally(() => {
        busy = false;
      });
  }, READINESS_POLL_MS);
  return () => clearInterval(timer);
}

/** How often the balance is re-read while someone is signed in, besides the `wallet.updated` push. */
export const BALANCE_POLL_MS = 30_000;
let balanceTimer: ReturnType<typeof setInterval> | null = null;

/**
 * A missed `wallet.updated` (a top-up at the desk while the link blinked, a per-minute charge) must not leave a wrong
 * balance on screen for the rest of the visit: it is re-read every 30 s while signed in.
 */
async function pollBalance(): Promise<void> {
  const userId = useAuthStore.getState().user?.id;
  if (!userId) {
    stopBalancePoll();
    return;
  }
  try {
    const b = await api.wallet.balance();
    // Signed out (or another player in) meanwhile: not theirs.
    if (useAuthStore.getState().user?.id !== userId) {
      return;
    }
    const before = useWalletStore.getState().balance;
    if (!before || before.amount.amount !== b.amount.amount || before.bonus.amount !== b.bonus.amount) {
      useWalletStore.getState().onUpdated(b);
      useAuthStore.getState().setBalance(b.amount, b.bonus);
    }
  } catch (e) {
    log.debug('balance poll failed', e);
  }
}

function startBalancePoll(): void {
  stopBalancePoll();
  balanceTimer = setInterval(() => void pollBalance(), BALANCE_POLL_MS);
}

function stopBalancePoll(): void {
  if (balanceTimer !== null) {
    clearInterval(balanceTimer);
    balanceTimer = null;
  }
}

/**
 * `auth.status` for a player the Agent restored after the Shell read «nobody» (D-100), at most this often: the Agent
 * pushes `session.updated` every second, and a session locked after its player's sign-in ended has no player either.
 */
export const ADOPT_READ_MS = 5_000;
let adoptReadAt = 0;

/** A `session.updated` of an open session while the Shell has no player: ask the Agent who is signed in (throttled). */
export function adoptRestoredSignIn(state: Session['state'], now: number = Date.now()): boolean {
  if (!shouldAdoptSignIn(useAuthStore.getState().user !== null, state, now, adoptReadAt, ADOPT_READ_MS)) {
    return false;
  }
  adoptReadAt = now;
  void useAuthStore.getState().adoptSignIn();
  return true;
}

/** Tests: forget the throttle. */
export function resetAdoptThrottle(): void {
  adoptReadAt = 0;
}

/** `auth.status` for who locked the session at most this often (the Agent pushes `session.updated` every second). */
const LOCK_READ_MS = 3_000;
let lockReadAt = 0;
let lockReadTimer: ReturnType<typeof setTimeout> | null = null;

/**
 * Re-reads `lockedByStaff` / `pinSet`; `force` on the lock itself, throttled for the pushes that follow — a push inside
 * the window is read at its end, so a takeover right after the player's own lock is not missed.
 */
function readLock(force = false): void {
  const wait = LOCK_READ_MS - (Date.now() - lockReadAt);
  if (!force && wait > 0) {
    lockReadTimer ??= setTimeout(() => {
      lockReadTimer = null;
      if (useSessionStore.getState().state === 'locked') {
        readLock(true);
      }
    }, wait);
    return;
  }
  lockReadAt = Date.now();
  void useAuthStore.getState().refreshLock();
}

function currentRoute(): string {
  return typeof window === 'undefined' ? '' : (window.location.hash.replace(/^#/, '').split('?')[0] ?? '');
}

/** Loads everything a logged-in user needs; each part fails on its own. */
async function loadUserData(): Promise<void> {
  // Sections the club server has not switched on are refused by the Agent (policyDenied); do not ask for them.
  const { features } = useSettingsStore.getState();
  await Promise.allSettled([
    useWalletStore.getState().load(),
    useGamesStore.getState().refreshRunning(),
    features.chat ? useChatStore.getState().load() : undefined,
    features.shop ? useShopStore.getState().loadOrders(true) : undefined,
  ]);
}

function wireListeners(): void {
  const auth = useAuthStore.getState;
  const session = useSessionStore.getState;
  const games = useGamesStore.getState;
  const wallet = useWalletStore.getState;
  const shop = useShopStore.getState;
  const chat = useChatStore.getState;
  const notify = useNotificationsStore.getState;
  const settings = useSettingsStore.getState;
  const theme = useThemeStore.getState;

  // D-118: «Служба клуба отключена» only after the pipe stayed down for AGENT_LINK_GRACE_MS, «подключена» once it is back.
  const agentLink = new LinkGrace((up) => {
    notify().setAgentConnectivity(up, up ? 0 : notify().agentAttempts);
    notify().push({
      id: 'agent-link',
      title: up ? t('notifications.agentOnline') : t('notifications.agentOffline'),
      level: up ? 'success' : 'error',
      ttlSec: up ? 4 : null,
      source: 'system',
    });
  });

  unsubscribes = [
    // ----- cross-store reactions ---------------------------------------------------------------------------------------
    useAuthStore.subscribe(
      (s) => s.user,
      (user, prev) => {
        if (user?.id !== prev?.id) {
          // Discounts are the player's: another player (or none) never sees the last one's prices.
          clearQuoteCache();
        }
        if (prev && !user) {
          stopBalancePoll();
          resetStores();
        } else if (user && (!prev || prev.id !== user.id)) {
          void loadUserData();
          startBalancePoll();
        }
      },
    ),
    // Who locked the session (the desk or the player) and whether a PIN unlocks it: read when it locks; a session
    // that is not locked any more is not the desk's lock either.
    useSessionStore.subscribe(
      (s) => s.state,
      (state, prev) => {
        if (state === 'locked' && prev !== 'locked') {
          readLock(true);
        } else if (state !== 'locked' && auth().lockedByStaff) {
          auth().setLockedByStaff(false);
        }
      },
    ),
    useSettingsStore.subscribe(
      (s) => s.settings.theme,
      (name) => {
        if (name !== theme().name) {
          void theme().load(name);
        }
      },
    ),
    // The owner's accent from the admin console, over whichever theme is active.
    useSettingsStore.subscribe((s) => s.settings.club?.accent ?? null, setAccentOverride, { fireImmediately: true }),
    // The owner's headings font (D-105), one of the bundled ones.
    useSettingsStore.subscribe((s) => s.settings.club?.look?.font ?? null, setDisplayFont, { fireImmediately: true }),
    useSettingsStore.subscribe(
      (s) => s.settings.locale,
      (locale) => {
        if (i18n.isInitialized && i18n.language !== locale) {
          void settings().applyLocale(locale);
        }
      },
    ),

    // ----- session -----------------------------------------------------------------------------------------------------
    events.on('session.updated', (s: Session) => {
      const wasLocked = session().state === 'locked';
      session().setSession(s);
      // The Agent restarted mid-session and restored its player after the Shell's reconnect read «nobody» (D-100).
      adoptRestoredSignIn(s.state);
      // A player's lock the desk took over stays `locked`: the Agent says so with a `session.updated`, and
      // `auth.status.lockedByStaff` tells which.
      if (wasLocked && s.state === 'locked' && !auth().lockedByStaff) {
        readLock();
      }
    }),
    events.on('session.warning', (w) => {
      session().onWarning(w);
      notify().notifySessionWarning(w);
    }),
    events.on('session.ended', (e) => {
      session().onEnded(e);
      // Pay as you go never starts by itself after a session ran out or was ended — unless there is no money left
      // to play on, and then only once some arrives (the lock screen's gate, D-115).
      auth().disarmAutoStart();
      notify().clearSessionWarning();
      games().reset();
      notify().push({
        title: t('session.endedTitle'),
        body: t(`session.endedReason.${e.reason}`),
        level: e.reason === 'timeUp' ? 'warning' : 'info',
        ttlSec: 10,
        source: 'system',
      });
    }),

    // ----- wallet / shop -----------------------------------------------------------------------------------------------
    events.on('wallet.updated', (b) => {
      wallet().onUpdated(b);
      auth().setBalance(b.amount, b.bonus);
    }),
    // SHELL_CHANGES 86: the sign-in screen opens once the games disks are attached, with a fresh game list.
    events.on('sys.readinessChanged', applyReadiness),
    startReadinessPoll(),
    // A disk that came (or went) later, a game the owner added: the list is re-read quietly, on any screen.
    events.on('games.changed', () => {
      void games().load(true);
    }),
    // D-86: a member's own theme, language, volume and favourites at sign-in, the PC's own back at sign-out.
    events.on('settings.changed', (s) => void settings().applyPushed(s)),
    // D-114: the member's settings reached their account (or not): «Настройки сохранены» or the error.
    events.on('sync.status', (e) => {
      const previous = settings().onSyncStatus(e);
      const running = new Set(games().running.map((r) => r.gameId));
      const toast = syncToast(e, previous, running, t);
      if (toast) {
        notify().push(toast);
      }
    }),
    events.on('saves.status', (e) => {
      const before = games().saves;
      games().onSavesStatus(e);
      if (before === e.state) {
        return;
      }
      // The player's saves (SHELL_CHANGES 23): said once, when the helper could not lay them out or keep them — and when
      // they still come back from the PC the player left (SHELL_CHANGES 92).
      if (e.state === 'transferring') {
        notify().push({
          id: 'saves',
          title: t('games.saves.transferring'),
          body: t('games.saves.transferringBody'),
          level: 'info',
          ttlSec: 10,
          source: 'agent',
        });
      }
      if (e.state === 'unavailable' || e.state === 'tooLarge') {
        notify().push({
          id: 'saves',
          title: t(`games.saves.${e.state}`),
          body: t(`games.saves.${e.state}Body`),
          level: 'warning',
          ttlSec: 12,
          source: 'agent',
        });
      }
    }),
    events.on('shop.orderUpdated', (o) => {
      const prev = shop().orders.find((x) => x.id === o.id);
      shop().onOrderUpdated(o);
      if (prev && prev.status !== o.status && o.status !== 'pending') {
        const short = o.id.slice(0, 6).toUpperCase();
        notify().push({
          id: `order-${o.id}`,
          title:
            o.status === 'done'
              ? t('notifications.orderDone')
              : t('notifications.orderUpdated', { id: short, status: t(`shop.status.${o.status}`) }),
          body: t(`shop.statusHint.${o.status}`),
          level: o.status === 'done' ? 'success' : o.status === 'cancelled' ? 'warning' : 'info',
          action: { label: t('notifications.view'), command: '/shop', args: null },
          source: 'agent',
        });
      }
    }),

    // ----- chat / notifications / admin --------------------------------------------------------------------------------
    events.on('chat.message', (m) => {
      chat().onMessage(m);
      if (m.senderId !== auth().user?.id && currentRoute() !== '/chat') {
        notify().push({
          id: `chat-${m.id}`,
          title: t('notifications.newMessage', { name: m.senderName }),
          body: m.text,
          level: 'info',
          action: { label: t('notifications.open'), command: '/chat', args: null },
          source: 'agent',
        });
      }
    }),
    events.on('notification.push', (n) => notify().pushNotification(n)),
    events.on('admin.message', (m) => notify().pushAdmin(m)),
    events.on('admin.remoteControl', (e) => {
      notify().setRemoteControl(e);
      if (e.state === 'stopped') {
        notify().push({ title: t('admin.remoteControlEnded'), level: 'info', ttlSec: 4, source: 'system' });
      }
    }),

    // ----- games -------------------------------------------------------------------------------------------------------
    events.on('game.stateChanged', (e) => {
      const startedAt = games().running.find((r) => r.gameId === e.gameId)?.startedAt;
      games().onStateChanged(e);
      if (e.state === 'failed' && !isLaunchCancelled(e.error)) {
        notify().push({
          title: t('notifications.gameFailed', { title: e.title }),
          body: e.error ? t(`errors.${e.error.code}`) : '',
          level: 'error',
          source: 'system',
        });
      } else if (e.state === 'exited' && gameExitView(startedAt, e.at, e.exitCode).early) {
        // D-117: it quit right after its start — most likely with an error of its own; the desk needs that error.
        const exit = gameExitView(startedAt, e.at, e.exitCode);
        notify().push({
          title: t('notifications.gameExitedEarly', { title: e.title, seconds: exit.ranSec ?? 0 }),
          body: exit.code
            ? t('notifications.gameExitedEarlyCode', { code: exit.code })
            : t('notifications.gameExitedEarlyBody'),
          level: 'warning',
          ttlSec: 20,
          source: 'system',
        });
      } else if (e.state === 'exited') {
        notify().push({
          title: t('notifications.gameExited', { title: e.title }),
          level: 'info',
          ttlSec: 5,
          source: 'system',
        });
      } else if (e.state === 'killed') {
        notify().push({
          title: t('notifications.gameKilled', { title: e.title }),
          level: 'warning',
          ttlSec: 6,
          source: 'system',
        });
      }
    }),

    // ----- system ------------------------------------------------------------------------------------------------------
    events.on('sys.metrics', (m) => settings().setMetrics(m)),
    events.on('sys.connectivity', (c) => {
      const before = notify().serverConnectivity;
      notify().setServerConnectivity(c.state);
      if (before !== c.state) {
        notify().push({
          id: 'connectivity',
          title: c.state === 'online' ? t('notifications.connectivityOnline') : t('notifications.connectivityOffline'),
          level: c.state === 'online' ? 'success' : 'warning',
          ttlSec: c.state === 'online' ? 4 : 8,
          source: 'system',
        });
      }
    }),
    events.on('policy.changed', (p) => {
      settings().setPolicy(p.policy);
      // The Agent answers settings with the policy applied (allowVirtualKeyboard = player's choice && policy).
      void settings().load();
      notify().push({
        id: 'policy',
        title: t('notifications.policyChanged'),
        level: 'info',
        ttlSec: 5,
        source: 'system',
      });
    }),
    events.on('update.available', (u) =>
      notify().push({
        id: 'update-available',
        title: t('update.availableTitle', {
          component: t(`update.component.${u.manifest.component}`),
          version: u.manifest.version,
        }),
        level: 'info',
        ttlSec: 8,
        source: 'system',
      }),
    ),
    events.on('update.progress', (p) => notify().setUpdateProgress(p)),
    events.on('update.ready', (u) => notify().setUpdateReady(u)),
    events.on('auth.expired', (e) => auth().onExpired(e.reason)),
    events.on('shell.command', (c) => {
      switch (c.command) {
        case 'lock':
          session().applyState('locked');
          break;
        case 'unlock':
          session().applyState('active');
          break;
        case 'reboot':
          notify().setScheduledPower({
            kind: 'reboot',
            at: Date.now() + c.args.delaySec * 1000,
            message: c.args.message ?? null,
          });
          notify().push({
            id: 'reboot',
            title: t('admin.rebootScheduled'),
            body: c.args.message ?? t('admin.rebootIn', { seconds: c.args.delaySec }),
            level: 'warning',
            ttlSec: null,
            source: 'system',
          });
          break;
        case 'showMessage':
          notify().push({
            title: c.args.title,
            body: c.args.body,
            level: c.args.level,
            ttlSec: c.args.ttlSec ?? undefined,
            source: 'agent',
          });
          break;
        case 'showAds':
          log.debug('shell.command showAds', { items: c.args.items.length });
          break;
      }
    }),

    // ----- kiosk (local Rust layer) ------------------------------------------------------------------------------------
    events.onKiosk('connectivity', (c) => {
      // D-118: a drop of the pipe is shown only once it lasted the grace (agentLink); a reconnect within it is silent,
      // but what an Agent restart lost is reloaded on every real reconnect.
      const { reconnected } = agentLink.update(c.connected);
      if (!agentLink.isShownUp) {
        notify().setAgentConnectivity(false, c.attempts);
      }
      if (reconnected) {
        // A Shell that restarted (or an Agent that did) while a game runs learns it here: the in-game screens, the
        // HUD and the idle prompt follow the Agent's own list, not the empty one this Shell started with (D-99).
        void games().refreshRunning();
        void auth().refresh();
        // The Shell starts at logon, usually before the Agent link is up: the settings read at boot failed and the
        // defaults stayed (the on-screen keyboard on the lock screen although the club policy forbids it).
        void settings().load();
      }
    }),
    () => agentLink.dispose(),
    events.onKiosk('themeChanged', (p) => {
      if (p.theme) {
        theme().apply(p.theme);
      } else {
        void theme().load(p.name);
      }
    }),
    events.onKiosk('localeChanged', (p) => void settings().applyLocale(p.locale)),
    events.onKiosk('monitorChanged', () => void settings().refreshKiosk()),
    events.onKiosk('hotkey', (h) => {
      const { volume } = settings().settings;
      switch (h.name) {
        case 'lock':
          // A guest has no PIN or password to come back with (the Agent refuses with `guestLock` anyway).
          if (session().state === 'active' && auth().user?.role !== 'guest') {
            void session()
              .lock('hotkey')
              .catch((e: unknown) => notify().pushError(e));
          }
          break;
        case 'callAdmin':
          api.system
            .callAdmin('help')
            .then(() =>
              notify().push({
                id: 'call-admin',
                title: t('notifications.callAdminSent'),
                body: t('admin.adminOnWay'),
                level: 'success',
                source: 'system',
              }),
            )
            .catch((e: unknown) => notify().pushError(e, t('admin.callAdminTitle')));
          break;
        case 'volumeUp':
        case 'volumeDown': {
          const level = Math.min(100, Math.max(0, volume + (h.name === 'volumeUp' ? 10 : -10)));
          void settings()
            .setVolume(level, false)
            .then(() =>
              notify().push({
                id: 'volume',
                title: t('kiosk.volumeChanged', { level }),
                level: 'info',
                ttlSec: 2,
                source: 'system',
              }),
            )
            .catch((e: unknown) => notify().pushError(e));
          break;
        }
        case 'mute':
          void settings()
            .toggleMute()
            .then(() =>
              notify().push({
                id: 'volume',
                title: settings().settings.muted ? t('kiosk.muted') : t('kiosk.unmuted'),
                level: 'info',
                ttlSec: 2,
                source: 'system',
              }),
            )
            .catch((e: unknown) => notify().pushError(e));
          break;
        case 'blocked':
          notify().push({
            id: 'hotkey-blocked',
            title: t('kiosk.hotkeyBlocked'),
            body: h.combo ?? '',
            level: 'warning',
            ttlSec: 3,
            source: 'system',
          });
          break;
        default:
          break;
      }
    }),
  ];
}

/**
 * One-time boot: settings → theme + i18n + system → listeners + ticker → auth status → user data + catalogue.
 * Idempotent; a failed boot clears the guard so it can be retried.
 */
export function bootstrapStores(): Promise<void> {
  if (bootPromise) {
    return bootPromise;
  }
  bootPromise = (async () => {
    const settings = useSettingsStore.getState();
    await settings.load();
    const { locale, theme } = useSettingsStore.getState().settings;
    await Promise.all([initI18n(locale), useThemeStore.getState().load(theme), settings.loadSystem()]);
    wireListeners();
    startSessionTicker();
    await useAuthStore.getState().refresh();
    void useGamesStore.getState().load();
    if (useSettingsStore.getState().features.shop) {
      void useShopStore.getState().load();
    }
    void useThemeStore.getState().loadList();
    if (useAuthStore.getState().user) {
      startBalancePoll();
      await loadUserData();
    }
    log.info(`stores ready (${isTauri() ? 'tauri' : 'mock'})`);
  })().catch((e: unknown) => {
    bootPromise = null;
    throw e;
  });
  return bootPromise;
}

/** `true` once {@link bootstrapStores} has completed (or is in flight). */
export function isBootstrapped(): boolean {
  return bootPromise !== null;
}

/**
 * Clears every user-scoped slice (logout / `auth.expired`). Settings and theme are device-level and stay, except the
 * last metrics sample: it may show the previous player's game.
 */
export function resetStores(): void {
  useSessionStore.getState().reset();
  useSettingsStore.getState().clearMetrics();
  useGamesStore.getState().reset();
  useWalletStore.getState().reset();
  useShopStore.getState().reset();
  useChatStore.getState().reset();
  useNotificationsStore.getState().reset();
  if (useAuthStore.getState().user) {
    useAuthStore.getState().reset();
  }
}

/** Removes listeners and timers; the next {@link bootstrapStores} starts from scratch. */
export function teardownStores(): void {
  for (const off of unsubscribes) {
    off();
  }
  unsubscribes = [];
  stopSessionTicker();
  stopBalancePoll();
  if (lockReadTimer !== null) {
    clearTimeout(lockReadTimer);
    lockReadTimer = null;
  }
  stopToastTimer();
  bootPromise = null;
}

if (import.meta.hot) {
  import.meta.hot.dispose(teardownStores);
}
