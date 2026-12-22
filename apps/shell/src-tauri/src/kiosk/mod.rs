//! Kiosk hardening (`ARCHITECTURE.md` §6.2 step 3, §5.2; `TAURI_COMMANDS.md` §2.14 / §3.2).
//!
//! One [`Kiosk`] owns every native guard — keyboard hook, Alt+Tab/topmost guard, taskbar, window
//! guard, overlay, multi-monitor, idle detector, gamepad, tray — implements [`KioskControl`] for the
//! agent event pipeline (`lock`/`unlock`, game mode, shutdown), applies `policy.explorer` /
//! `policy.kiosk` updates, and bridges Agent events that need native handling (game pids, ads /
//! admin toasts over a running game, remote-control indicator).
//!
//! Dev mode (`CLUBSHELL_DEV=1` or a debug build) disables all hardening: the main window becomes a
//! normal window, nothing is blocked, no secondary windows are created; hotkeys still work while the
//! Shell window is focused (F11 toggles fullscreen) and everything is logged.
//!
//! Wiring (`lib.rs`): `let kiosk = kiosk::spawn_all(&handle, &state)?; app.manage(kiosk);` — commands
//! then take `tauri::State<'_, Arc<Kiosk>>` for everything beyond the [`KioskControl`] seam.

pub mod alert;
pub mod alt_tab;
pub mod commands;
pub mod focus_policy;
pub mod front;
pub mod idle_detector;
pub mod keyboard_hook;
pub mod multi_monitor;
pub mod open_windows;
pub mod overlay;
pub mod switcher;
pub mod taskbar;
pub mod webview_watch;
pub mod window_guard;

use std::process::{Child, Command};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Weak};
use std::time::Duration;

use clubshell_protocol::commands::names::events as ev;
use clubshell_protocol::events::{
    GameStateChanged, PolicyChanged, RemoteControlEvent, RemoteControlState, ShellCommand,
    ShellCommandKind, ShowMessageArgs,
};
use clubshell_protocol::games::GameState;
use clubshell_protocol::ipc::IpcEnvelope;
use clubshell_protocol::pc::{ExplorerPolicy, Policy};
use clubshell_winutil::input::clip_cursor;
use parking_lot::Mutex;
use serde::Serialize;
use tauri::async_runtime::JoinHandle;
use tauri::{AppHandle, Emitter};
use tokio::sync::broadcast::error::RecvError;
use tokio::sync::mpsc;

pub use alt_tab::AltTabBlocker;
pub use commands::KioskState;
pub use idle_detector::{ActivityFeed, IdleDetector, IdleStage, IdleStatus, IdleThresholds};
pub use keyboard_hook::{
    HookPolicy, Hotkey, HotkeyKind, HotkeyPayload, KeyboardHook, HOTKEY_EVENT,
};
pub use multi_monitor::{MonitorChangeReason, MonitorChangedEvent, MonitorDto, MultiMonitor};
pub use overlay::{Overlay, OverlayEvent, OverlayKind};
pub use taskbar::Taskbar;
pub use window_guard::{FocusEvent, WindowGuard};

use crate::config::ShellConfig;
use crate::gamepad::GamepadService;
use crate::state::{AppState, CmdResult, KioskControl, ShellError};
use crate::tray::Tray;

/// How often the keyboard hook is checked ([`KeyboardHook::check`]).
const HOOK_CHECK: Duration = Duration::from_secs(1);
/// How often the bridge re-checks the admin unlock to show/hide the tray.
pub const ADMIN_MODE_POLL: Duration = Duration::from_secs(5);
/// Overlay TTL for admin messages shown over a game.
pub const TOAST_TTL: Duration = Duration::from_secs(15);
/// Overlay TTL of a low-time warning over a game (D-109): read at a glance, gone before it is in the way.
pub const WARNING_TTL: Duration = Duration::from_secs(8);
/// Path of the Windows touch keyboard host.
pub const TABTIP_RELATIVE: &str = r"microsoft shared\ink\TabTip.exe";

/// `true` when hardening must stay off (`CLUBSHELL_DEV=1` or a debug build).
pub fn dev_mode(config: &ShellConfig) -> bool {
    config.is_dev() || cfg!(debug_assertions)
}

/// Native part of `kiosk_state` (`TAURI_COMMANDS.md` §2.14); the command adds `agentConnected`,
/// `version` and `devtools`.
#[derive(Serialize, Clone, Debug, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct KioskSnapshot {
    pub fullscreen: bool,
    pub guard_active: bool,
    pub hooks_active: bool,
    pub monitors: Vec<MonitorDto>,
    pub idle: bool,
    pub idle_sec: u64,
    pub gamepad_connected: bool,
    pub locked: bool,
    pub game_mode: bool,
    pub overlay: OverlayKind,
    pub dev: bool,
}

/// Owner of all native kiosk guards; see the module docs.
pub struct Kiosk {
    app: AppHandle,
    config: ShellConfig,
    dev: bool,
    base_policy: HookPolicy,
    keyboard: KeyboardHook,
    alt_tab: AltTabBlocker,
    taskbar: Arc<Taskbar>,
    window: Arc<WindowGuard>,
    overlay: Arc<Overlay>,
    monitors: Arc<MultiMonitor>,
    idle: Arc<IdleDetector>,
    gamepad: Arc<GamepadService>,
    tray: Mutex<Option<Tray>>,
    tabtip: Mutex<Option<Child>>,
    locked: AtomicBool,
    /// The admin PIN dialog is up over the lock ([`Kiosk::set_admin_prompt`]).
    admin_prompt: AtomicBool,
    game_mode: AtomicBool,
    /// A display change happened during a game; applied when it ends (SHELL_CHANGES 80).
    displays_pending: Mutex<bool>,
    /// The running game kept in front of the Shell (SHELL_CHANGES 81).
    front: Arc<front::GameFront>,
    /// `kiosk_set_guard` state, applied whenever no game runs.
    guard_wanted: AtomicBool,
    /// A club-approved window of another process is open (`begin_external_window`): the guard stays down.
    external_window: AtomicBool,
    /// The other processes of the app handed the foreground (`hand_off_app`), dropped from the allowlist with it.
    hand_off_extra: Mutex<Vec<u32>>,
    admin_mode: AtomicBool,
    /// The Alt+Tab in progress (D-113, [`switcher`]).
    switch: Mutex<Option<switcher::SwitchState>>,
    shut: AtomicBool,
    tasks: Mutex<Vec<JoinHandle<()>>>,
}

/// Starts the kiosk, installs it as the [`KioskControl`] of `state`, attaches the tray and the
/// Agent event bridge. Call once from `setup`.
pub fn spawn_all(app: &AppHandle, state: &AppState) -> anyhow::Result<Arc<Kiosk>> {
    let kiosk = Kiosk::start(app, &state.config, Vec::new())?;
    let control: Arc<dyn KioskControl> = kiosk.clone();
    state.set_kiosk(control);
    match Tray::install(app, state.clone()) {
        Ok(tray) => *kiosk.tray.lock() = Some(tray),
        Err(e) => tracing::warn!(error = %e, "tray unavailable"),
    }
    let bridge = spawn_bridge(Arc::clone(&kiosk), state.clone());
    kiosk.tasks.lock().push(bridge);
    Ok(kiosk)
}

impl Kiosk {
    /// Builds every guard from `config`; `policy_combos` are extra blocked chords from a cached policy
    /// (`policy.explorer.blockedKeyCombos`), usually empty until `policy.changed` arrives.
    pub fn start(
        app: &AppHandle,
        config: &ShellConfig,
        policy_combos: Vec<String>,
    ) -> anyhow::Result<Arc<Self>> {
        let dev = dev_mode(config);
        if dev {
            tracing::warn!(
                env_dev = config.is_dev(),
                debug = cfg!(debug_assertions),
                "DEV MODE: kiosk hardening disabled"
            );
        }
        let monitors = MultiMonitor::start(app, config, dev);
        let window = WindowGuard::start(app, config, dev, monitors.primary_rect())?;
        let alt_tab = AltTabBlocker::start(window.hwnd(), config.kiosk.topmost_guard, dev);
        let feed = ActivityFeed::new();
        let (hotkey_tx, hotkey_rx) = mpsc::unbounded_channel();
        let base_policy = HookPolicy::from_config(&config.kiosk, &policy_combos);
        let keyboard = KeyboardHook::install(
            base_policy.clone(),
            keyboard_hook::default_hotkeys(&config.kiosk, dev),
            Arc::clone(&feed),
            hotkey_tx,
            dev,
            window.hwnd(),
        );
        let taskbar = Taskbar::start(config.kiosk.hide_taskbar && !dev);
        let overlay = Overlay::new(app, monitors.virtual_rect());
        let idle = IdleDetector::start(app, &config.idle, feed);
        let gamepad = GamepadService::start(app, &config.gamepad);

        let kiosk = Arc::new(Self {
            app: app.clone(),
            config: config.clone(),
            dev,
            base_policy,
            keyboard,
            alt_tab,
            taskbar,
            window,
            overlay,
            monitors,
            idle,
            gamepad,
            tray: Mutex::new(None),
            tabtip: Mutex::new(None),
            locked: AtomicBool::new(false),
            admin_prompt: AtomicBool::new(false),
            game_mode: AtomicBool::new(false),
            displays_pending: Mutex::new(false),
            front: front::GameFront::new(),
            guard_wanted: AtomicBool::new(!dev),
            external_window: AtomicBool::new(false),
            hand_off_extra: Mutex::new(Vec::new()),
            admin_mode: AtomicBool::new(dev),
            switch: Mutex::new(None),
            shut: AtomicBool::new(false),
            tasks: Mutex::new(Vec::new()),
        });

        // Display changes: see `on_displays_changed`.
        {
            let weak = Arc::downgrade(&kiosk);
            kiosk.monitors.on_change(move |list| {
                if let Some(kiosk) = weak.upgrade() {
                    kiosk.on_displays_changed(list.len());
                }
            });
        }
        let consumer = spawn_hotkey_consumer(
            app.clone(),
            Arc::downgrade(&kiosk),
            Arc::clone(&kiosk.window),
            Arc::clone(&kiosk.overlay),
            hotkey_rx,
        );
        kiosk.tasks.lock().push(consumer);
        // The Shell's window took the foreground during a game. A game re-creating its window (a display-mode change,
        // "Apply" in its video settings), a launcher's window closing (Steam's, GenTool's updater) leave the Shell in
        // front: Windows activates the next window down, the Shell's. The foreground goes back to the game unless the
        // player came to the Shell (D-123, `focus_policy`): Alt+Tab to the Shell or the HUD's "back", a click on the
        // Shell's own window, Alt held (Windows' own switcher). Recent input alone never counts — 1.0.33 took any
        // input in the last second (a mouse moving over the game, the Alt `force_foreground` injects) for the player
        // and left Steam and Zero Hour behind the Shell over and over. Within a budget (`focus_policy::AUTO_FRONT_MAX`
        // a minute, shared with the game watch).
        {
            let weak = Arc::downgrade(&kiosk);
            kiosk.window.on_game_focus(move |mut evidence| {
                let Some(kiosk) = weak.upgrade() else {
                    return;
                };
                if kiosk.keyboard.is_switcher() {
                    // The kiosk's switcher owns Alt+Tab: Alt held is a game's key, not Windows' switcher.
                    evidence.alt_down = false;
                }
                let held = if kiosk.is_locked() {
                    Some("lock")
                } else if kiosk.overlay.is_visible() {
                    Some("panel")
                } else {
                    None
                };
                let input_ms = clubshell_winutil::input::idle_duration()
                    .map_or(u64::MAX, |d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX));
                match kiosk.front.shell_focused(evidence, held) {
                    focus_policy::Action::PlayerCame(came) => {
                        // A click or Alt+Tab is remembered as the player's choice (the watch leaves the Shell too).
                        tracing::info!(
                            how = came.as_str(),
                            input_ms,
                            ?evidence,
                            "the player came to the shell during the game"
                        );
                    }
                    focus_policy::Action::Reclaim => {
                        tracing::info!(
                            input_ms,
                            ?evidence,
                            "the shell got the foreground during the game without the player; the game gets it back"
                        );
                        kiosk.front.reclaim(kiosk.window.hwnd());
                    }
                    focus_policy::Action::Throttled(focus_policy::Gate::Limited { first: true }) => {
                        tracing::warn!(
                            input_ms,
                            "the shell got the foreground during the game again; automatic switches paused for this minute"
                        );
                    }
                    action => tracing::debug!(?action, input_ms, "shell focus during the game"),
                }
            });
        }
        // D-120: the game watch (a game that covers the screen without the foreground gets it back).
        if !dev {
            let watch = front::spawn_watch(Arc::downgrade(&kiosk));
            kiosk.tasks.lock().push(watch);
            let weak = Arc::downgrade(&kiosk);
            let check = tauri::async_runtime::spawn(async move {
                loop {
                    tokio::time::sleep(HOOK_CHECK).await;
                    let Some(kiosk) = weak.upgrade() else { break };
                    kiosk.keyboard.check();
                }
            });
            kiosk.tasks.lock().push(check);
        }
        // The player is back in the Shell after the dock put a program in front of it.
        {
            let weak = Arc::downgrade(&kiosk);
            kiosk.window.on_return(move || {
                if let Some(kiosk) = weak.upgrade() {
                    kiosk.end_hand_off();
                }
            });
        }
        tracing::info!(
            dev,
            hooks = kiosk.keyboard.is_installed(),
            guard = kiosk.alt_tab.is_enabled(),
            taskbar_hidden = kiosk.taskbar.is_hidden(),
            monitors = kiosk.monitors.count(),
            "kiosk started"
        );
        Ok(kiosk)
    }

    // ───────────────────────────── accessors ─────────────────────────────

    pub fn app(&self) -> &AppHandle {
        &self.app
    }

    pub fn config(&self) -> &ShellConfig {
        &self.config
    }

    pub fn is_dev(&self) -> bool {
        self.dev
    }

    pub fn keyboard(&self) -> &KeyboardHook {
        &self.keyboard
    }

    pub fn alt_tab(&self) -> &AltTabBlocker {
        &self.alt_tab
    }

    pub fn taskbar(&self) -> &Arc<Taskbar> {
        &self.taskbar
    }

    pub fn window(&self) -> &Arc<WindowGuard> {
        &self.window
    }

    pub fn overlay(&self) -> &Arc<Overlay> {
        &self.overlay
    }

    pub fn monitors(&self) -> &Arc<MultiMonitor> {
        &self.monitors
    }

    pub fn idle(&self) -> &Arc<IdleDetector> {
        &self.idle
    }

    pub fn gamepad(&self) -> &Arc<GamepadService> {
        &self.gamepad
    }

    pub fn is_locked(&self) -> bool {
        self.locked.load(Ordering::Acquire)
    }

    pub fn is_game_mode(&self) -> bool {
        self.game_mode.load(Ordering::Acquire)
    }

    /// `kiosk_state.guardActive`.
    pub fn guard_active(&self) -> bool {
        self.alt_tab.is_enabled() && self.window.is_active()
    }

    /// `kiosk_state.hooksActive`.
    pub fn hooks_active(&self) -> bool {
        self.keyboard.is_installed() && !self.dev
    }

    /// Native half of `kiosk_state`.
    pub fn snapshot(&self) -> KioskSnapshot {
        let idle = self.idle.status();
        KioskSnapshot {
            fullscreen: self.window.is_fullscreen(),
            guard_active: self.guard_active(),
            hooks_active: self.hooks_active(),
            monitors: self.monitors.dtos(),
            idle: idle.idle,
            idle_sec: idle.idle_sec,
            gamepad_connected: self.gamepad.any_connected(),
            locked: self.is_locked(),
            game_mode: self.is_game_mode(),
            overlay: self.overlay.kind(),
            dev: self.dev,
        }
    }

    // ───────────────────────────── controls ─────────────────────────────

    /// `kiosk_set_guard`: topmost/foreground guard + stray-window sweep on/off (the caller checks the
    /// admin token / running game). Remembered and re-applied when a game exits.
    pub fn set_guard(&self, active: bool) {
        // Supersedes a dock hand-off; the program stays allowlisted (harmless once re-armed).
        let handed_off = self.window.take_hand_off().is_some();
        self.hand_off_extra.lock().clear();
        self.guard_wanted.store(active, Ordering::Release);
        let effective = active && !self.is_game_mode();
        if handed_off && effective {
            self.window.set_topmost_flag(true);
        }
        self.alt_tab.set_enabled(effective);
        self.window.set_active(effective);
    }

    /// A display change: the main window back on the primary monitor, the overlay over the new
    /// virtual screen, the taskbar re-hidden (Explorer re-shows it on `WM_DISPLAYCHANGE`). During a
    /// game it waits for the game's end (SHELL_CHANGES 80): a game switching its display mode fires
    /// these, and the Shell must not move under it.
    fn on_displays_changed(&self, count: usize) {
        let mut pending = self.displays_pending.lock();
        // Read under the lock: `set_game_mode(false)` clears the flag before taking `pending`.
        if self.is_game_mode() {
            tracing::info!(
                monitors = count,
                "display change during a game; the Shell is re-placed when it ends"
            );
            *pending = true;
            drop(pending);
            // D-120: a game switching its display mode (800×600 exclusive fullscreen) may come up without the
            // foreground; the watch keeps it in front for a while, and the screen is logged.
            if let Some(game) = self.front.game_pid() {
                self.front.settle("display change");
                front::log_scene_async("display change during the game", game);
            }
            return;
        }
        drop(pending);
        self.apply_displays();
    }

    fn apply_displays(&self) {
        let list = self.monitors.monitors();
        if let Some(primary) = multi_monitor::primary_of(&list, self.config.monitors.primary_index)
        {
            if let Err(e) = self.window.move_to_monitor(primary.rect) {
                tracing::warn!(error = %e, "cannot re-place the main window after a display change");
            }
        }
        if let Some(rect) = multi_monitor::union_rect(&list) {
            self.overlay.set_bounds(rect);
        }
        self.taskbar.rehide();
    }

    /// Dock, `apps_launch`: lets `pid` own the foreground, in front of the Shell, until the Shell is
    /// focused again (HUD "back", the program closing or being minimized) or locked. Outside game
    /// mode that means pausing the topmost guard, which re-asserts the Shell regardless of the
    /// allowlist, and dropping tao's always-on-top flag too: with only `WS_EX_TOPMOST` cleared, tao
    /// put it back on its next style change and the program sat in front of the player, invisible
    /// under the Shell. The window guard keeps minimizing every other stray window and re-focuses
    /// the Shell should anything else take over.
    pub fn hand_off_foreground(&self, pid: u32) {
        self.window.allow_foreground_pid(pid);
        if self.dev || self.is_game_mode() || !self.guard_wanted.load(Ordering::Acquire) {
            return; // the guard is already out of the way
        }
        match self.window.begin_hand_off(pid) {
            None => {
                self.alt_tab.set_enabled(false);
                self.window.set_topmost_flag(false);
            }
            Some(previous) if previous != pid => self.window.disallow_foreground_pid(previous),
            Some(_) => {}
        }
        tracing::info!(pid, "foreground handed off");
    }

    /// [`hand_off_foreground`](Self::hand_off_foreground) to `main`, with every other process of
    /// the same app (the Agent's `apps.running` / `apps.launch` pids) allowed in front as well.
    pub fn hand_off_app(&self, main: u32, pids: &[u32]) {
        let extra: Vec<u32> = pids
            .iter()
            .copied()
            .filter(|&pid| pid != 0 && pid != main && pid != std::process::id())
            .collect();
        for &pid in &extra {
            self.window.allow_foreground_pid(pid);
        }
        self.hand_off_foreground(main);
        if self.window.is_handed_off() {
            self.hand_off_extra.lock().extend(extra);
        }
    }

    /// Ends a dock hand-off: the program loses its pass and the guard takes the screen back.
    pub fn end_hand_off(&self) {
        if let Some(pid) = self.window.take_hand_off() {
            self.window.disallow_foreground_pid(pid);
            for extra in std::mem::take(&mut *self.hand_off_extra.lock()) {
                self.window.disallow_foreground_pid(extra);
            }
            let guard = self.guard_wanted.load(Ordering::Acquire)
                && !self.is_game_mode()
                && !self.external_window.load(Ordering::Acquire);
            if guard {
                self.window.set_topmost_flag(true);
            }
            self.alt_tab.set_enabled(guard);
            tracing::info!(pid, "foreground back to the shell");
        }
    }

    /// Applies an `ExplorerPolicy` on top of `shell.json` (chords, Alt+Tab / Win flags, taskbar).
    pub fn update_policy(&self, explorer: &ExplorerPolicy) {
        let mut policy = self.base_policy.clone();
        policy.merge_explorer(explorer);
        self.keyboard.set_policy(&policy);
        if !self.dev {
            self.taskbar
                .set_hidden(self.config.kiosk.hide_taskbar || explorer.hide_taskbar);
        }
        tracing::info!(
            alt_tab = policy.block_alt_tab,
            win = policy.block_win_key,
            extra = policy.extra.len(),
            "explorer policy applied"
        );
    }

    /// `policy.changed` / `policy_get`: explorer section + `kiosk.idleTimeoutSec`.
    pub fn apply_policy(&self, policy: &Policy) {
        self.update_policy(&policy.explorer);
        self.idle
            .set_timeout(u32::try_from(policy.kiosk.idle_timeout_sec).unwrap_or(0));
    }

    /// Admin mode (unexpired `sys.unlockAdmin`): shows the tray. Dev mode is always admin mode.
    pub fn set_admin_mode(&self, on: bool) {
        let on = on || self.dev;
        if self.admin_mode.swap(on, Ordering::AcqRel) != on {
            tracing::info!(admin = on, "admin mode");
        }
        if let Some(tray) = self.tray.lock().as_ref() {
            tray.set_visible(on);
        }
    }

    pub fn is_admin_mode(&self) -> bool {
        self.admin_mode.load(Ordering::Acquire)
    }

    /// `kiosk_virtual_keyboard`: starts `TabTip.exe` (allow-listed for the foreground) or kills it.
    pub fn virtual_keyboard(&self, show: bool) -> CmdResult<()> {
        let mut slot = self.tabtip.lock();
        if !show {
            if let Some(mut child) = slot.take() {
                self.window.disallow_foreground_pid(child.id());
                let _ = child.kill();
                let _ = child.wait();
            }
            return Ok(());
        }
        if let Some(child) = slot.as_mut() {
            match child.try_wait() {
                Ok(Some(_)) | Err(_) => {
                    self.window.disallow_foreground_pid(child.id());
                    *slot = None;
                }
                Ok(None) => return Ok(()),
            }
        }
        if !cfg!(windows) {
            return Err(ShellError::unsupported());
        }
        let common = std::env::var("CommonProgramFiles")
            .unwrap_or_else(|_| r"C:\Program Files\Common Files".to_owned());
        let path = std::path::Path::new(&common).join(TABTIP_RELATIVE);
        let child = Command::new(&path)
            .spawn()
            .map_err(|e| ShellError::internal(format!("cannot start {}: {e}", path.display())))?;
        self.window.allow_foreground_pid(child.id());
        tracing::info!(pid = child.id(), "virtual keyboard started");
        *slot = Some(child);
        Ok(())
    }

    /// A club-approved window of another process (the graphics-card panel, `commands::pc`) takes the screen: the
    /// topmost/foreground guard and the stray-window sweep pause as in game mode; the keyboard policy stays.
    pub fn begin_external_window(&self) {
        tracing::info!("external window: foreground guard paused");
        self.external_window.store(true, Ordering::Release);
        self.alt_tab.set_enabled(false);
        self.window.set_active(false);
    }

    /// The external window is gone: the guard comes back as `kiosk_set_guard` / game mode want it and, when armed,
    /// puts the Shell back on top.
    pub fn end_external_window(&self) {
        self.external_window.store(false, Ordering::Release);
        let guard = self.guard_wanted.load(Ordering::Acquire) && !self.is_game_mode();
        self.alt_tab.set_enabled(guard);
        self.window.set_active(guard);
        if guard && !self.window.focus() {
            tracing::debug!("shell window not in the foreground after an external window");
        }
        tracing::info!(guard, "external window closed");
    }

    /// `kiosk_exit`: tears everything down, optionally starts `explorer.exe`, exits the process.
    pub fn exit(&self, start_explorer: bool) {
        tracing::warn!(start_explorer, "kiosk exit");
        self.shutdown();
        if start_explorer {
            match Command::new("explorer.exe").spawn() {
                Ok(child) => tracing::info!(pid = child.id(), "explorer.exe started"),
                Err(e) => tracing::warn!(error = %e, "cannot start explorer.exe"),
            }
        }
        self.app.exit(0);
    }

    /// `kiosk_admin_prompt`: the admin PIN dialog opened (or closed) in the main window. Under the
    /// lock its page is behind the overlay and every key is swallowed, so the exit hotkey led
    /// nowhere: the main window comes up over the overlay and takes plain typing and clicks while it
    /// has the foreground. The lock itself stays: the overlay keeps the other monitors, the cursor
    /// stays clipped, and the dialog makes the rest of the page inert. No-op when not locked.
    pub fn set_admin_prompt(&self, open: bool) {
        let open = open && self.is_locked() && !self.dev;
        if self.admin_prompt.swap(open, Ordering::AcqRel) == open && !open {
            return;
        }
        tracing::info!(open, "admin prompt over the lock");
        if open {
            self.window.raise();
        } else if self.is_game_mode() {
            // As game mode keeps it: not topmost, behind the lock overlay.
            self.window.lower();
        }
        self.keyboard.set_admin_prompt(open);
        if !open && self.is_locked() {
            // The lock screen back in front: the page behind it takes no input.
            let mut result = self.overlay.show(OverlayKind::Lock, None, None);
            if !self.is_locked() {
                // Unlocked meanwhile, and its hide may have come before this show.
                result = self.overlay.unlock();
            }
            if let Err(e) = result {
                tracing::warn!(error = %e, "lock overlay failed");
            }
        }
    }

    // ───────────────────────────── event bridge ─────────────────────────────

    /// Native side effects of Agent events (the webview forwarding is done by `EventForwarder`).
    pub fn on_agent_event(&self, state: &AppState, env: &IpcEnvelope) {
        match env.name.as_str() {
            ev::POLICY_CHANGED => match env.payload_as::<PolicyChanged>() {
                Ok(Some(changed)) => self.apply_policy(&changed.policy),
                Ok(None) => {}
                Err(e) => tracing::warn!(error = %e, "policy.changed payload malformed"),
            },
            ev::GAME_STATE_CHANGED => {
                if let Ok(Some(change)) = env.payload_as::<GameStateChanged>() {
                    match change.state {
                        GameState::Launching | GameState::Running => {
                            if let Some(pid) = change.pid.and_then(|p| u32::try_from(p).ok()) {
                                self.window.allow_foreground_pid(pid);
                                // Windows' own leave too, while the Shell may still own the foreground.
                                let _ = clubshell_winutil::window::allow_set_foreground(Some(pid));
                                if change.state == GameState::Running && !self.dev {
                                    // SHELL_CHANGES 81: the leave is gone at the player's next input; the Shell
                                    // brings the game's window to the front itself (also for a cash-desk launch).
                                    self.front.track(pid);
                                }
                            }
                        }
                        GameState::Exited | GameState::Failed | GameState::Killed => {
                            // Only this game's pid leaves the allowlist: another game may still run
                            // (D-99). The last game's exit leaves game mode, which clears it all.
                            if let Some(pid) = change.pid.and_then(|p| u32::try_from(p).ok()) {
                                if self.front.game_pid() == Some(pid) {
                                    self.front.clear();
                                }
                                self.window.disallow_foreground_pid(pid);
                            }
                        }
                    }
                }
            }
            ev::SHELL_COMMAND => {
                if let Ok(Some(command)) = env.payload_as::<ShellCommand>() {
                    self.on_shell_command(state, command);
                }
            }
            ev::ADMIN_MESSAGE => {
                if state.game_running() && !self.passive_overlay_kept_off("admin message") {
                    self.toast(env.payload.clone(), Some(TOAST_TTL));
                }
            }
            ev::SESSION_WARNING => {
                // D-109: the chime in a game or not (the Shell's own toast shows outside a game), the
                // passive toast over a running game. Minute 0 is the end, which `session.ended` shows.
                if warning_minutes(env.payload.as_ref()).is_some_and(|m| m > 0) && !self.is_locked()
                {
                    alert::play_chime();
                    if state.game_running() && !self.passive_overlay_kept_off("low-time warning") {
                        self.toast(env.payload.clone(), Some(WARNING_TTL));
                    }
                }
            }
            ev::ADMIN_REMOTE_CONTROL => {
                if let Ok(Some(remote)) = env.payload_as::<RemoteControlEvent>() {
                    if remote.show_indicator && state.game_running() {
                        match remote.state {
                            RemoteControlState::Started => self.toast(env.payload.clone(), None),
                            RemoteControlState::Stopped => {
                                self.overlay.hide_unless(OverlayKind::Lock)
                            }
                        }
                    }
                }
            }
            _ => {}
        }
    }

    fn on_shell_command(&self, state: &AppState, command: ShellCommand) {
        if !state.game_running() {
            return; // the React screens handle it
        }
        if matches!(
            command.command,
            ShellCommandKind::ShowAds | ShellCommandKind::ShowMessage
        ) && self.passive_overlay_kept_off("shell command")
        {
            return;
        }
        match command.command {
            ShellCommandKind::ShowAds => {
                let ttl = Duration::from_secs(u64::from(self.config.ads.duration_sec.max(1)));
                self.show_overlay(OverlayKind::Ads, command.args, Some(ttl));
            }
            ShellCommandKind::ShowMessage => {
                let ttl = command
                    .args
                    .clone()
                    .and_then(|a| serde_json::from_value::<ShowMessageArgs>(a).ok())
                    .and_then(|a| a.ttl_sec)
                    .and_then(|s| u64::try_from(s).ok())
                    .map_or(TOAST_TTL, Duration::from_secs);
                self.show_overlay(OverlayKind::Message, command.args, Some(ttl));
            }
            ShellCommandKind::Lock | ShellCommandKind::Unlock | ShellCommandKind::Reboot => {}
        }
    }

    /// D-120: a passive toast (a low-time warning, a staff message, ads) is not shown over a game that owns the display
    /// in Direct3D exclusive fullscreen (Warcraft III, Counter-Strike 1.6, GTA San Andreas): a topmost window there
    /// is not seen, or knocks the game out of its mode (a gray or a minimized game). The chime still plays; the
    /// remote-control indicator is always shown. `kiosk.toastsOverExclusiveFullscreen: true` shows them anyway.
    fn passive_overlay_kept_off(&self, what: &'static str) -> bool {
        if self.config.kiosk.toasts_over_exclusive_fullscreen
            || !clubshell_winutil::process::d3d_exclusive_fullscreen()
        {
            return false;
        }
        tracing::info!(
            what,
            "toast not shown: a game owns the display in Direct3D exclusive fullscreen"
        );
        true
    }

    /// D-120: the player went to the Shell themselves during a game (Alt+Tab, the HUD's "back"): the game watch leaves
    /// the Shell in front.
    pub fn player_chose_shell(&self) {
        if self.is_game_mode() {
            self.front.player_chose_shell();
        }
    }

    fn toast(&self, payload: Option<serde_json::Value>, ttl: Option<Duration>) {
        // The HUD is open (the player is extending their time) or the player is switching windows: a toast would
        // replace it.
        if matches!(
            self.overlay.kind(),
            OverlayKind::Hud | OverlayKind::Switcher
        ) {
            return;
        }
        if self.is_locked() {
            return;
        }
        self.show_overlay(OverlayKind::Message, payload, ttl);
    }

    fn show_overlay(
        &self,
        kind: OverlayKind,
        payload: Option<serde_json::Value>,
        ttl: Option<Duration>,
    ) {
        if let Err(e) = self.overlay.show(kind, payload, ttl) {
            tracing::warn!(?kind, error = %e, "overlay show failed");
        }
    }

    fn refresh_admin_mode(&self, state: &AppState) {
        self.set_admin_mode(state.has_admin_unlock());
    }
}

/// `minutesLeft` of a `session.warning` payload.
fn warning_minutes(payload: Option<&serde_json::Value>) -> Option<i64> {
    payload?.get("minutesLeft")?.as_i64()
}

impl KioskControl for Kiosk {
    fn set_locked(&self, locked: bool) {
        if self.locked.swap(locked, Ordering::AcqRel) == locked {
            return;
        }
        tracing::info!(locked, "kiosk lock");
        self.set_admin_prompt(false);
        if locked {
            // A program the dock put in front must not stay usable over the lock screen.
            self.end_hand_off();
            self.cancel_switch();
        }
        self.window.set_locked(locked);
        if !self.dev {
            self.keyboard.set_lock_all(locked);
            let clip = locked.then(|| self.monitors.primary_rect());
            if let Err(e) = clip_cursor(clip) {
                tracing::debug!(error = %e, "clip_cursor failed");
            }
        }
        let result = if locked {
            self.overlay.show(OverlayKind::Lock, None, None)
        } else {
            self.overlay.unlock()
        };
        if let Err(e) = result {
            tracing::warn!(locked, error = %e, "lock overlay failed");
        }
    }

    fn set_game_mode(&self, on: bool) {
        if self.game_mode.swap(on, Ordering::AcqRel) == on {
            return;
        }
        tracing::info!(on, "game mode");
        if !on {
            self.front.clear();
        }
        if !on && std::mem::take(&mut *self.displays_pending.lock()) {
            self.apply_displays();
        }
        // Game mode supersedes a dock hand-off: the guard is down for the game, and its exit clears
        // the allowlist and re-arms everything.
        let _ = self.window.take_hand_off();
        self.hand_off_extra.lock().clear();
        self.keyboard.set_game_mode(on);
        let guard = !on && self.guard_wanted.load(Ordering::Acquire);
        self.alt_tab.set_enabled(guard);
        self.window.set_active(guard);
        self.window.set_game_mode(on);
        self.idle.set_paused(on);
        if !on {
            self.overlay.hide_unless(OverlayKind::Lock);
            self.window.clear_allowed_pids();
        }
    }

    fn allow_game_pid(&self, pid: u32) {
        if pid != 0 && !self.window.is_allowed_pid(pid) {
            self.window.allow_foreground_pid(pid);
            let _ = clubshell_winutil::window::allow_set_foreground(Some(pid));
        }
    }

    fn shutdown(&self) {
        if self.shut.swap(true, Ordering::AcqRel) {
            return;
        }
        tracing::info!("kiosk shutdown");
        for task in self.tasks.lock().drain(..) {
            task.abort();
        }
        self.keyboard.uninstall();
        let _ = clip_cursor(None);
        self.alt_tab.shutdown();
        self.window.shutdown();
        self.overlay.shutdown();
        self.monitors.shutdown();
        self.taskbar.restore();
        self.idle.stop();
        self.gamepad.stop();
        if let Some(tray) = self.tray.lock().as_ref() {
            tray.remove();
        }
        if let Some(mut child) = self.tabtip.lock().take() {
            let _ = child.kill();
        }
    }
}

/// Hotkey channel → `kiosk://hotkey` (dev fullscreen toggle handled natively; `hud` toggles the overlay
/// natively as well, so the panel comes up even while the main webview is busy).
fn spawn_hotkey_consumer(
    app: AppHandle,
    kiosk: Weak<Kiosk>,
    window: Arc<WindowGuard>,
    overlay: Arc<Overlay>,
    mut rx: mpsc::UnboundedReceiver<keyboard_hook::HotkeyEvent>,
) -> JoinHandle<()> {
    tauri::async_runtime::spawn(async move {
        while let Some(event) = rx.recv().await {
            if event.kind.is_switch() {
                if let Some(kiosk) = kiosk.upgrade() {
                    kiosk.on_switch(event.kind).await;
                }
                continue;
            }
            if event.kind.is_internal() {
                if let Err(e) = window.toggle_fullscreen() {
                    tracing::warn!(error = %e, "fullscreen toggle failed");
                }
                continue;
            }
            match event.kind {
                HotkeyKind::Blocked => tracing::debug!(combo = %event.combo, "blocked chord"),
                kind => tracing::info!(name = kind.wire_name(), combo = %event.combo, "hotkey"),
            }
            if event.kind == HotkeyKind::Hud {
                if let Err(e) = overlay.toggle_hud() {
                    tracing::warn!(error = %e, "hud toggle failed");
                }
            }
            let payload = HotkeyPayload {
                name: event.kind.wire_name(),
                combo: event.combo,
            };
            if let Err(e) = app.emit(HOTKEY_EVENT, payload) {
                tracing::warn!(error = %e, "cannot emit kiosk://hotkey");
            }
        }
    })
}

/// Agent events → native side effects, plus the periodic admin-mode refresh.
fn spawn_bridge(kiosk: Arc<Kiosk>, state: AppState) -> JoinHandle<()> {
    tauri::async_runtime::spawn(async move {
        let mut events = state.agent.events();
        let mut tick = tokio::time::interval(ADMIN_MODE_POLL);
        tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            tokio::select! {
                next = events.recv() => match next {
                    Ok(env) => kiosk.on_agent_event(&state, &env),
                    Err(RecvError::Lagged(n)) => tracing::warn!(skipped = n, "kiosk bridge lagged"),
                    Err(RecvError::Closed) => break,
                },
                _ = tick.tick() => kiosk.refresh_admin_mode(&state),
            }
        }
        tracing::info!("kiosk bridge stopped");
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_session_warning_names_its_minutes_and_the_ttl_is_short() {
        let w = serde_json::json!({ "sessionId": "x", "minutesLeft": 7, "secondsLeft": 420, "endsAt": null });
        assert_eq!(warning_minutes(Some(&w)), Some(7));
        assert_eq!(
            warning_minutes(Some(&serde_json::json!({ "text": "hi" }))),
            None
        );
        assert_eq!(warning_minutes(None), None);
        assert!(WARNING_TTL < TOAST_TTL && WARNING_TTL.as_secs() >= 5);
    }

    #[test]
    fn snapshot_wire_shape() {
        let snapshot = KioskSnapshot {
            fullscreen: true,
            guard_active: true,
            hooks_active: false,
            monitors: vec![],
            idle: false,
            idle_sec: 3,
            gamepad_connected: false,
            locked: false,
            game_mode: false,
            overlay: OverlayKind::Hidden,
            dev: true,
        };
        let json = serde_json::to_value(snapshot).unwrap();
        assert_eq!(json["guardActive"], true);
        assert_eq!(json["idleSec"], 3);
        assert_eq!(json["overlay"], "none");
        assert_eq!(json["gamepadConnected"], false);
    }

    #[test]
    fn dev_mode_follows_env_or_debug_build() {
        let mut cfg = ShellConfig::defaults();
        cfg.runtime.dev = true;
        assert!(dev_mode(&cfg));
        cfg.runtime.dev = false;
        assert_eq!(dev_mode(&cfg), cfg!(debug_assertions));
    }
}
