//! Windows the Shell puts in front of itself (SHELL_CHANGES 81, 87; D-120).
//!
//! A game or a program started for the player is created by the Agent's service (session 0) or by a launcher, and
//! neither owns the foreground: its window opens under the Shell's full-screen window. The leave the Shell gives with
//! `AllowSetForegroundWindow` before the launch is gone at the player's next input to the Shell (a mouse move over the
//! launch HUD will do). So the Shell itself, while it still owns the foreground, waits for the new window and brings it
//! to the front:
//! - a game: after its `running` event (launched from the Shell or from the cash desk), up to [`GAME_WAIT`];
//! - a program from the "Apps" screen: after `apps.launch`, up to [`APP_WAIT`], handed off like the dock does it so the
//!   foreground guard and the stray-window sweep leave it alone; its window may belong to a child process or to an
//!   instance that was already running, so the app's other processes (the Agent's pids) and a program window that was
//!   not there before the launch count too;
//! - an app that runs already: its front-most window at once ([`front_running_app`]), instead of a second copy.
//!
//! Waiting stops once the target owns the foreground, when the game ends, or when the player went to another program
//! themselves (the foreground is neither the Shell's nor the target's).
//!
//! A game's window is the window of any process of its *family* (D-120): the pid the Agent reports and the processes
//! it started. A launcher (`Frozen Throne.exe`, `Warcraft III.exe`, an iCCup-style loader) starts `war3.exe` as its
//! child; the Agent reports the child only once the launcher has exited, and a loader that stays never does.
//!
//! The game watch (D-120, [`spawn_watch`]) covers what the one-shot wait cannot. A Direct3D 8/9 game that goes to
//! exclusive fullscreen (Warcraft III, Counter-Strike 1.6, GTA San Andreas) without the foreground — its leave was
//! gone at the player's next input, or the Shell got the foreground while the game re-created its window or changed
//! the display mode — covers the screen from the topmost band with a light-gray, never-drawn window: its device stays
//! lost until the game is activated. Alt+Tab twice (to the Shell, back to the game) brought it back. While a game runs
//! the watch looks at the foreground every [`WATCH_POLL`]; when it is the Shell's (or nobody's) and a window of the
//! game's family is up ([`judge`]), the watch does what Alt+Tab twice did ([`recover`]):
//! - within [`SETTLE`] after the game's `running` event (its successor's too) or a display change during the game,
//!   whatever window of the game is up, unless the player went to the Shell themselves (Alt+Tab, the HUD's "back");
//! - at any time when that window covers the primary monitor above the Shell: the player sees the game and cannot use
//!   it, which is never what they chose ([`CHOICE_GRACE`] after they chose the Shell, for the game to minimize itself).
//!
//! At most [`MAX_RECOVERIES`] attempts, [`RECOVER_GAP`] apart, until the game is in front again; `kiosk.gameFrontWatch:
//! false` in shell.json turns the watch off. What it sees is logged ([`log_scene`]): the Shell's and the game's
//! windows, visible, topmost, minimized, where, and whether a Direct3D game owns the display.

use std::collections::HashSet;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Weak};
use std::time::{Duration, Instant};

use clubshell_winutil::process::{d3d_exclusive_fullscreen, descendants, parents};
use clubshell_winutil::window::{force_foreground, foreground_window, window_pid};
use clubshell_winutil::Rect;
use parking_lot::Mutex;
use tauri::async_runtime::JoinHandle;

use super::open_windows::{
    all_windows, bring_to_front, is_minimized, program_windows, WindowDescriptor,
};
use super::{Kiosk, OverlayKind};
use crate::state::KioskControl;

/// How long a game's window is waited for after its `running` event.
pub const GAME_WAIT: Duration = Duration::from_secs(30);

/// How long a program's window is waited for after `apps.launch`. Steam or Discord checking for updates first show
/// their window well after 15 s; once the wait gave up, the window came up under the Shell and the sweep minimized it.
pub const APP_WAIT: Duration = Duration::from_secs(60);

/// Polling interval of both waits.
pub const POLL: Duration = Duration::from_millis(250);

/// When the foreground owner is logged once after a game's `running` event (SHELL_CHANGES 83).
const FOREGROUND_REPORT_AFTER: Duration = Duration::from_secs(5);

/// How long after a game's `running` event, or a display change during the game, the watch puts any window of the
/// game back in front of the Shell (D-120).
pub const SETTLE: Duration = Duration::from_secs(20);
/// Polling interval of the game watch.
pub const WATCH_POLL: Duration = Duration::from_millis(500);
/// Least time between two attempts of the watch.
pub const RECOVER_GAP: Duration = Duration::from_secs(2);
/// Attempts of the watch until the game is in front again.
pub const MAX_RECOVERIES: u32 = 5;
/// After the player chose the Shell (Alt+Tab, the HUD's "back"), how long a game still covering the screen is left
/// alone: an exclusive-fullscreen game minimizes itself when it loses the foreground.
pub const CHOICE_GRACE: Duration = Duration::from_secs(5);
/// Between the two halves of the Alt+Tab-twice recovery: the game sees itself deactivated (and minimizes itself) first.
const SWITCH_PAUSE: Duration = Duration::from_millis(350);
/// Generations of child processes that count as the game's family.
const FAMILY_DEPTH: usize = 4;

/// The running game the Shell keeps in front of itself, and the wait for its window.
#[derive(Default)]
pub struct GameFront {
    /// Bumped by every new target and by the game's end: a wait whose generation is stale stops.
    generation: AtomicU64,
    pid: AtomicU32,
    /// End of the settle period ([`SETTLE`]).
    settle_until: Mutex<Option<Instant>>,
    /// When the player went to the Shell on purpose; cleared once the game is in front again.
    chose_shell: Mutex<Option<Instant>>,
    /// The watch is putting the game in front: the Shell's own focus event must not start a second attempt.
    recovering: AtomicBool,
    episode: Mutex<Episode>,
}

/// One stretch of the game not being in front (D-120).
#[derive(Default, Debug)]
struct Episode {
    attempts: u32,
    last: Option<Instant>,
    reported: bool,
    gave_up: bool,
}

/// Where the game stands with respect to the foreground (D-120, [`judge`]).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Verdict {
    /// A window of the game's family owns the foreground.
    InFront,
    /// Another program owns it: the player went there.
    Elsewhere,
    /// The foreground is the Shell's or nobody's, and the game shows no window.
    NoWindow,
    /// The foreground is the Shell's or nobody's while the game shows `hwnd` (of `pid`); `covers`: it covers the
    /// primary monitor above the Shell's window — the player sees the game, without the keyboard and the mouse.
    Behind { hwnd: isize, pid: u32, covers: bool },
}

/// What the watch saw: the foreground, every top-level window (Z order, front-most first) and the primary monitor.
pub(crate) struct Scene<'a> {
    pub windows: &'a [WindowDescriptor],
    pub foreground: isize,
    pub foreground_pid: u32,
    pub own_pid: u32,
    pub shell_hwnd: isize,
    pub primary: Rect,
}

/// `outer` covers all of `inner`.
fn covers(outer: Rect, inner: Rect) -> bool {
    !inner.is_empty()
        && outer.left <= inner.left
        && outer.top <= inner.top
        && outer.right >= inner.right
        && outer.bottom >= inner.bottom
}

/// Where the game (the processes of `family`) stands in `scene`.
pub(crate) fn judge(scene: &Scene<'_>, family: &HashSet<u32>) -> Verdict {
    if scene.foreground != 0 && family.contains(&scene.foreground_pid) {
        return Verdict::InFront;
    }
    let foreground_minimized = scene
        .windows
        .iter()
        .find(|w| w.hwnd == scene.foreground)
        .is_some_and(|w| w.minimized);
    let ours_or_nobody =
        scene.foreground == 0 || scene.foreground_pid == scene.own_pid || foreground_minimized;
    if !ours_or_nobody {
        return Verdict::Elsewhere;
    }
    let shell_z = scene
        .windows
        .iter()
        .position(|w| w.hwnd == scene.shell_hwnd);
    let game = scene.windows.iter().enumerate().find(|(_, w)| {
        family.contains(&w.pid)
            && w.visible
            && !w.cloaked
            && !w.empty
            && !w.minimized
            && !w.no_activate
            && !w.tool_window
    });
    match game {
        None => Verdict::NoWindow,
        Some((z, w)) => Verdict::Behind {
            hwnd: w.hwnd,
            pid: w.pid,
            covers: covers(w.rect, scene.primary) && shell_z.map_or(true, |s| z < s),
        },
    }
}

/// Whether the watch puts the game in front for `verdict`: `settling` within [`SETTLE`], `chose_shell` how long ago
/// the player went to the Shell on purpose (`None`: not since the game was last in front).
pub(crate) fn should_recover(
    verdict: Verdict,
    settling: bool,
    chose_shell: Option<Duration>,
) -> bool {
    match verdict {
        Verdict::Behind { covers: true, .. } => chose_shell.map_or(true, |ago| ago >= CHOICE_GRACE),
        Verdict::Behind { covers: false, .. } => settling && chose_shell.is_none(),
        _ => false,
    }
}

/// `roots` and every process they started ([`FAMILY_DEPTH`] generations); `roots` alone when the processes cannot be
/// listed. Blocking.
pub(crate) fn family_of(roots: &HashSet<u32>) -> HashSet<u32> {
    let mut family = roots.clone();
    match parents() {
        Ok(pairs) => family.extend(descendants(&pairs, roots, FAMILY_DEPTH)),
        Err(e) => tracing::debug!(error = %e, "process parents not listed"),
    }
    family
}

/// One poll of the foreground and the program windows.
struct Poll {
    foreground_pid: u32,
    windows: Vec<WindowDescriptor>,
}

impl Poll {
    fn take() -> Self {
        let fg = foreground_window();
        Self {
            foreground_pid: if fg == 0 {
                0
            } else {
                window_pid(fg).unwrap_or(0)
            },
            windows: program_windows(),
        }
    }

    /// The foreground is another program's: the player went there.
    fn elsewhere(&self, target: u32) -> bool {
        self.foreground_pid != 0
            && self.foreground_pid != std::process::id()
            && self.foreground_pid != target
    }

    /// [`elsewhere`](Self::elsewhere) for a game: no process of its `family` owns the foreground.
    fn elsewhere_from(&self, family: &HashSet<u32>) -> bool {
        self.foreground_pid != 0
            && self.foreground_pid != std::process::id()
            && !family.contains(&self.foreground_pid)
    }
}

impl GameFront {
    pub fn new() -> Arc<Self> {
        Arc::new(Self::default())
    }

    /// The game being kept in front, if any.
    pub fn game_pid(&self) -> Option<u32> {
        match self.pid.load(Ordering::Acquire) {
            0 => None,
            pid => Some(pid),
        }
    }

    /// The game ended (exited, failed, killed): no more waiting or re-raising.
    pub fn clear(&self) {
        self.generation.fetch_add(1, Ordering::AcqRel);
        self.pid.store(0, Ordering::Release);
        *self.settle_until.lock() = None;
        *self.chose_shell.lock() = None;
        *self.episode.lock() = Episode::default();
    }

    /// `running` with `pid` (a successor replaces the target): waits for the game's window and brings it to the front.
    pub fn track(self: &Arc<Self>, pid: u32) {
        let generation = self.generation.fetch_add(1, Ordering::AcqRel) + 1;
        self.pid.store(pid, Ordering::Release);
        self.settle("running");
        let me = Arc::clone(self);
        tauri::async_runtime::spawn(async move { me.wait_game(generation, pid).await });
    }

    /// (Re)starts the settle period ([`SETTLE`]): a game's start, its successor, a display change during it.
    pub fn settle(&self, why: &'static str) {
        *self.settle_until.lock() = Some(Instant::now() + SETTLE);
        *self.episode.lock() = Episode::default();
        tracing::debug!(why, "game watch: settle period");
    }

    /// Within the settle period.
    pub fn is_settling(&self) -> bool {
        self.settle_until
            .lock()
            .is_some_and(|until| Instant::now() < until)
    }

    /// The player went to the Shell on purpose during the game (Alt+Tab to the Shell, the HUD's "back").
    pub fn player_chose_shell(&self) {
        if self.game_pid().is_some() {
            *self.chose_shell.lock() = Some(Instant::now());
            tracing::info!("game watch: the player chose the shell");
        }
    }

    /// The player chose the Shell and the game has not been in front since.
    pub fn has_player_choice(&self) -> bool {
        self.chose_shell.lock().is_some()
    }

    /// The watch is putting the game in front right now.
    pub fn is_recovering(&self) -> bool {
        self.recovering.load(Ordering::Acquire)
    }

    /// The game owns the foreground again: the player's choice and the attempts are forgotten.
    fn back_in_front(&self, game: u32) {
        *self.chose_shell.lock() = None;
        let episode = std::mem::take(&mut *self.episode.lock());
        if episode.attempts > 0 {
            tracing::info!(
                game,
                attempts = episode.attempts,
                "game watch: the game is in front again"
            );
        }
    }

    fn current(&self, generation: u64) -> bool {
        self.generation.load(Ordering::Acquire) == generation
    }

    async fn wait_game(self: Arc<Self>, generation: u64, pid: u32) {
        let started = Instant::now();
        let mut seen_others: HashSet<u32> = HashSet::new();
        let mut found = false;
        let mut reported = false;
        loop {
            if !self.current(generation) {
                return;
            }
            let elapsed = started.elapsed();
            if !reported && elapsed >= FOREGROUND_REPORT_AFTER {
                reported = true;
                log_scene_async("5 s after running", pid);
            }
            if elapsed > GAME_WAIT {
                if !found {
                    tracing::info!(
                        pid,
                        "game window not found within {} s",
                        GAME_WAIT.as_secs()
                    );
                }
                return;
            }
            let Ok((poll, family)) = tauri::async_runtime::spawn_blocking(move || {
                (Poll::take(), family_of(&HashSet::from([pid])))
            })
            .await
            else {
                return;
            };
            log_new_windows(&poll.windows, &family, &mut seen_others);
            if family.contains(&poll.foreground_pid) {
                tracing::info!(
                    pid,
                    foreground = poll.foreground_pid,
                    ms = elapsed.as_millis(),
                    "game window in front"
                );
                if !reported {
                    log_scene_async("game in front", pid);
                }
                return;
            }
            if poll.elsewhere_from(&family) {
                tracing::info!(
                    pid,
                    foreground = poll.foreground_pid,
                    process = ?super::window_guard::process_name_of(poll.foreground_pid),
                    "the player moved to another program; the game is not pulled forward"
                );
                return;
            }
            // The reported process's own window first, then one of the processes it started (a launcher's game).
            let window = poll
                .windows
                .iter()
                .find(|w| w.pid == pid)
                .or_else(|| poll.windows.iter().find(|w| family.contains(&w.pid)));
            if let Some(window) = window {
                if !found {
                    found = true;
                    tracing::info!(pid, owner = window.pid, hwnd = window.hwnd, ms = elapsed.as_millis(), title = %window.title, "game window found");
                }
                let (hwnd, target) = (window.hwnd, window.pid);
                let ok = tauri::async_runtime::spawn_blocking(move || bring_to_front(hwnd, target))
                    .await
                    .unwrap_or(false);
                tracing::info!(
                    pid,
                    owner = target,
                    hwnd,
                    ok,
                    "game window brought to front"
                );
                if ok {
                    return;
                }
            }
            tokio::time::sleep(POLL).await;
        }
    }

    /// The Shell's own window got the foreground during a game, with no input from the player (a game re-creating
    /// its window on a display-mode change, say): the game's window goes back in front (SHELL_CHANGES 81).
    pub fn reclaim(self: &Arc<Self>) {
        let Some(pid) = self.game_pid() else {
            return;
        };
        if self.is_recovering() {
            return; // the watch's own Alt+Tab-twice put the Shell in front for a moment
        }
        let me = Arc::clone(self);
        tauri::async_runtime::spawn(async move {
            let raised = tauri::async_runtime::spawn_blocking(move || {
                let poll = Poll::take();
                let family = family_of(&HashSet::from([pid]));
                poll.windows
                    .iter()
                    .find(|w| w.pid == pid)
                    .or_else(|| poll.windows.iter().find(|w| family.contains(&w.pid)))
                    .map(|w| (w.hwnd, bring_to_front(w.hwnd, w.pid)))
            })
            .await
            .ok()
            .flatten();
            if me.game_pid() != Some(pid) {
                return;
            }
            match raised {
                Some((hwnd, ok)) => tracing::info!(pid, hwnd, ok, "shell got the foreground during the game; game window brought back"),
                None => tracing::info!(pid, "shell got the foreground during the game; the game has no window to bring back"),
            }
        });
    }
}

// ───────────────────────────── game watch (D-120) ─────────────────────────────

/// Starts the game watch (see the module docs); it ends with the kiosk.
pub fn spawn_watch(kiosk: Weak<Kiosk>) -> JoinHandle<()> {
    tauri::async_runtime::spawn(async move {
        let mut tick = tokio::time::interval(WATCH_POLL);
        tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        loop {
            tick.tick().await;
            let Some(kiosk) = kiosk.upgrade() else { break };
            if kiosk.shut.load(Ordering::Acquire) {
                break;
            }
            watch_once(&kiosk).await;
        }
    })
}

/// One look of the watch, and an attempt when it is called for.
async fn watch_once(kiosk: &Arc<Kiosk>) {
    let front = Arc::clone(&kiosk.front);
    let Some(game) = front.game_pid() else {
        return;
    };
    if !kiosk.config.kiosk.game_front_watch
        || !kiosk.is_game_mode()
        || kiosk.is_locked()
        || front.is_recovering()
        || kiosk.switch.lock().is_some()
        || matches!(
            kiosk.overlay.kind(),
            OverlayKind::Lock | OverlayKind::Hud | OverlayKind::Switcher
        )
    {
        return; // the lock, the HUD or an Alt+Tab in progress own the foreground
    }
    let mut roots: HashSet<u32> = kiosk.window.allowed_pids().into_iter().collect();
    roots.insert(game);
    let shell_hwnd = kiosk.window.hwnd();
    let fallback = kiosk.monitors.primary_rect();
    let Ok((verdict, member)) =
        tauri::async_runtime::spawn_blocking(move || observe(&roots, shell_hwnd, fallback)).await
    else {
        return;
    };
    if let Some(pid) = member {
        // A process of the game the Agent has not reported (a launcher's child): allowed like the game itself.
        kiosk.allow_game_pid(pid);
    }
    let Verdict::Behind { hwnd, pid, covers } = verdict else {
        if verdict == Verdict::InFront {
            front.back_in_front(game);
        }
        return;
    };
    let settling = front.is_settling();
    let chose = front.chose_shell.lock().map(|at| at.elapsed());
    let first = !std::mem::replace(&mut front.episode.lock().reported, true);
    if first {
        tracing::info!(
            game,
            owner = pid,
            hwnd,
            covers,
            settling,
            chose_shell_ms = chose.map(|d| d.as_millis() as u64),
            "game watch: a window of the game is up without the foreground"
        );
        log_scene_async("game not in front", game);
    }
    if !should_recover(verdict, settling, chose) {
        return;
    }
    let attempt = {
        let mut episode = front.episode.lock();
        if episode.attempts >= MAX_RECOVERIES {
            if !std::mem::replace(&mut episode.gave_up, true) {
                tracing::warn!(
                    game,
                    owner = pid,
                    attempts = episode.attempts,
                    "game watch: the game did not come to the front; giving up until it does"
                );
            }
            return;
        }
        if episode.last.is_some_and(|at| at.elapsed() < RECOVER_GAP) {
            return;
        }
        episode.attempts += 1;
        episode.last = Some(Instant::now());
        episode.attempts
    };
    front.recovering.store(true, Ordering::Release);
    let ok = tauri::async_runtime::spawn_blocking(move || recover(shell_hwnd, hwnd, pid, covers))
        .await
        .unwrap_or(false);
    front.recovering.store(false, Ordering::Release);
    tracing::info!(
        game,
        owner = pid,
        hwnd,
        covers,
        attempt,
        ok,
        "game watch: alt+tab twice done for the player"
    );
    log_scene_async("after the game watch's attempt", game);
}

/// The watch's look (blocking): the verdict, and a process of the game's family outside `roots` that is in front or
/// has the game's window. Enumerates the windows only when the foreground is the Shell's, nobody's or minimized.
fn observe(roots: &HashSet<u32>, shell_hwnd: isize, fallback: Rect) -> (Verdict, Option<u32>) {
    let own_pid = std::process::id();
    let foreground = foreground_window();
    let foreground_pid = if foreground == 0 {
        0
    } else {
        window_pid(foreground).unwrap_or(0)
    };
    if foreground != 0 && roots.contains(&foreground_pid) {
        return (Verdict::InFront, None);
    }
    let family = family_of(roots);
    let new_member = |pid: u32| (!roots.contains(&pid)).then_some(pid);
    if foreground != 0 && foreground_pid != own_pid && !is_minimized(foreground) {
        return if family.contains(&foreground_pid) {
            (Verdict::InFront, new_member(foreground_pid))
        } else {
            (Verdict::Elsewhere, None)
        };
    }
    let windows = all_windows();
    let primary = clubshell_winutil::monitor::primary().map_or(fallback, |m| m.rect);
    let verdict = judge(
        &Scene {
            windows: &windows,
            foreground,
            foreground_pid,
            own_pid,
            shell_hwnd,
            primary,
        },
        &family,
    );
    let member = match verdict {
        Verdict::InFront => new_member(foreground_pid),
        Verdict::Behind { pid, .. } => new_member(pid),
        _ => None,
    };
    (verdict, member)
}

/// What Alt+Tab twice did for the player (D-120). Blocking. A window that does not cover the screen is first just
/// brought to the front. One that does — a Direct3D game in exclusive fullscreen whose device was lost — goes the way
/// the player's two Alt+Tabs went: the Shell takes the foreground (the game sees itself deactivated and minimizes
/// itself), then the game is restored and activated, resets its device and draws.
pub(crate) fn recover(shell_hwnd: isize, hwnd: isize, pid: u32, covers: bool) -> bool {
    if !covers && bring_to_front(hwnd, pid) {
        return true;
    }
    if shell_hwnd != 0 {
        if let Err(e) = force_foreground(shell_hwnd) {
            tracing::debug!(error = %e, "game watch: the shell did not take the foreground");
        }
        std::thread::sleep(SWITCH_PAUSE);
    }
    bring_to_front(hwnd, pid)
}

/// Logs what is on the screen during a game (D-120): the foreground, whether a Direct3D game owns the display, the
/// primary monitor, and every visible window of the Shell and of the game's family in Z order. Blocking.
pub(crate) fn log_scene(when: &str, game: u32) {
    let own = std::process::id();
    let fg = foreground_window();
    let fg_pid = if fg == 0 {
        0
    } else {
        window_pid(fg).unwrap_or(0)
    };
    let family = if game == 0 {
        HashSet::new()
    } else {
        family_of(&HashSet::from([game]))
    };
    let windows = all_windows();
    let primary = clubshell_winutil::monitor::primary().ok().map(|m| m.rect);
    tracing::info!(
        when,
        game,
        foreground = fg_pid,
        foreground_hwnd = fg,
        process = ?super::window_guard::process_name_of(fg_pid),
        d3d_exclusive_fullscreen = d3d_exclusive_fullscreen(),
        ?primary,
        "screen during the game"
    );
    for (z, w) in windows
        .iter()
        .enumerate()
        .filter(|(_, w)| w.visible && (w.pid == own || family.contains(&w.pid)))
    {
        tracing::info!(
            when,
            z,
            pid = w.pid,
            hwnd = w.hwnd,
            shell = w.pid == own,
            title = %w.title,
            class = %w.class,
            rect = ?w.rect,
            topmost = w.topmost,
            minimized = w.minimized,
            cloaked = w.cloaked,
            no_activate = w.no_activate,
            "window on the screen"
        );
    }
}

/// [`log_scene`] on the blocking pool.
pub(crate) fn log_scene_async(when: &'static str, game: u32) {
    drop(tauri::async_runtime::spawn_blocking(move || {
        log_scene(when, game)
    }));
}

/// Bumped by every `bring_app`: a wait for an earlier launch stops once the player launched something else.
static APP_GENERATION: AtomicU64 = AtomicU64::new(0);

/// `apps.launch` answered with `pid` (SHELL_CHANGES 87): hands the foreground off to it and, in the background, waits
/// for its window — one of `family` (every process of the app the Agent knows of), or a new program window — and
/// brings it to the front. `before` are the program windows open before the launch.
pub fn bring_app(kiosk: Arc<Kiosk>, pid: u32, family: Vec<u32>, before: HashSet<isize>) {
    let generation = APP_GENERATION.fetch_add(1, Ordering::AcqRel) + 1;
    kiosk.hand_off_app(pid, &family);
    tauri::async_runtime::spawn(async move {
        let started = Instant::now();
        let mut target = pid;
        loop {
            if kiosk.is_locked() || APP_GENERATION.load(Ordering::Acquire) != generation {
                return;
            }
            let elapsed = started.elapsed();
            if elapsed > APP_WAIT {
                tracing::info!(
                    pid,
                    "program window not found within {} s; the shell takes the screen back",
                    APP_WAIT.as_secs()
                );
                kiosk.end_hand_off();
                return;
            }
            let Ok(poll) = tauri::async_runtime::spawn_blocking(Poll::take).await else {
                return;
            };
            if poll.foreground_pid == target {
                tracing::info!(
                    pid = target,
                    ms = elapsed.as_millis(),
                    "program window in front"
                );
                return;
            }
            if poll.elsewhere(target) && !family.contains(&poll.foreground_pid) {
                tracing::info!(
                    pid = target,
                    foreground = poll.foreground_pid,
                    "the player moved to another program; the program is not pulled forward"
                );
                return;
            }
            // Its own window first, then one of its other processes'; else one that was not there before the launch
            // (a stub launcher's child, or the instance that was already running and took the work over).
            let window = poll
                .windows
                .iter()
                .find(|w| w.pid == target)
                .or_else(|| poll.windows.iter().find(|w| family.contains(&w.pid)))
                .or_else(|| poll.windows.iter().find(|w| !before.contains(&w.hwnd)));
            if let Some(window) = window {
                let (hwnd, owner) = (window.hwnd, window.pid);
                if owner != target {
                    tracing::info!(pid, owner, hwnd, title = %window.title, "program window belongs to another process");
                    target = owner;
                    kiosk.hand_off_app(owner, &family);
                }
                let ok = tauri::async_runtime::spawn_blocking(move || bring_to_front(hwnd, owner))
                    .await
                    .unwrap_or(false);
                tracing::info!(
                    pid = owner,
                    hwnd,
                    ms = elapsed.as_millis(),
                    ok,
                    "program window brought to front"
                );
                if ok {
                    return;
                }
            }
            tokio::time::sleep(POLL).await;
        }
    });
}

/// An app that runs already (`apps.launch` answered `alreadyRunning`): brings a window of one of `family` to the front
/// at once, handed off like the dock does it. `false` when none of its processes has a program window (it lives in the
/// tray): the caller starts it again, which makes such an app show its window.
pub async fn front_running_app(kiosk: Arc<Kiosk>, family: Vec<u32>) -> bool {
    let windows = tauri::async_runtime::spawn_blocking(program_windows)
        .await
        .unwrap_or_default();
    // Front-most first: the window the player saw last.
    let Some(window) = windows.iter().find(|w| family.contains(&w.pid)) else {
        return false;
    };
    let (hwnd, owner) = (window.hwnd, window.pid);
    APP_GENERATION.fetch_add(1, Ordering::AcqRel);
    kiosk.hand_off_app(owner, &family);
    let ok = tauri::async_runtime::spawn_blocking(move || bring_to_front(hwnd, owner))
        .await
        .unwrap_or(false);
    tracing::info!(
        pid = owner,
        hwnd,
        ok,
        "running program brought to front instead of a second copy"
    );
    if !ok {
        kiosk.end_hand_off();
    }
    true
}

/// Program windows open right now (before a launch): `bring_app` tells new ones from these.
pub async fn current_windows() -> HashSet<isize> {
    tauri::async_runtime::spawn_blocking(|| program_windows().into_iter().map(|w| w.hwnd).collect())
        .await
        .unwrap_or_default()
}

fn log_new_windows(windows: &[WindowDescriptor], family: &HashSet<u32>, seen: &mut HashSet<u32>) {
    for w in windows.iter().filter(|w| !family.contains(&w.pid)) {
        if seen.insert(w.pid) {
            tracing::info!(pid = w.pid, exe = %w.exe_path, title = %w.title, "other program window while waiting for the game");
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const OWN: u32 = 100;
    const SHELL: isize = 1;
    const LAUNCHER: u32 = 7;
    const WAR3: u32 = 8;
    const SCREEN: Rect = Rect::new(0, 0, 800, 600);

    fn window(hwnd: isize, pid: u32, rect: Rect) -> WindowDescriptor {
        WindowDescriptor {
            hwnd,
            pid,
            title: "Warcraft III".into(),
            class: "Warcraft III".into(),
            visible: true,
            rect,
            ..WindowDescriptor::default()
        }
    }

    fn shell() -> WindowDescriptor {
        WindowDescriptor {
            title: "ClubShell".into(),
            ..window(SHELL, OWN, Rect::new(0, 0, 1920, 1080))
        }
    }

    fn scene(windows: &[WindowDescriptor], foreground: isize, foreground_pid: u32) -> Scene<'_> {
        Scene {
            windows,
            foreground,
            foreground_pid,
            own_pid: OWN,
            shell_hwnd: SHELL,
            primary: SCREEN,
        }
    }

    fn family() -> HashSet<u32> {
        HashSet::from([LAUNCHER, WAR3])
    }

    #[test]
    fn a_topmost_game_over_the_shell_without_the_foreground_is_the_gray_screen() {
        // war3.exe in exclusive fullscreen (800×600, topmost) over the Shell, which kept the foreground.
        let windows = [
            WindowDescriptor {
                topmost: true,
                ..window(20, WAR3, SCREEN)
            },
            shell(),
        ];
        let verdict = judge(&scene(&windows, SHELL, OWN), &family());
        assert_eq!(
            verdict,
            Verdict::Behind {
                hwnd: 20,
                pid: WAR3,
                covers: true
            }
        );
        // Recovered at any time, unless the player chose the Shell a moment ago.
        assert!(should_recover(verdict, false, None));
        assert!(should_recover(verdict, true, None));
        assert!(!should_recover(
            verdict,
            false,
            Some(Duration::from_secs(1))
        ));
        assert!(should_recover(verdict, false, Some(CHOICE_GRACE)));
        // Nobody in front (the game's first window was destroyed) is the same.
        assert_eq!(judge(&scene(&windows, 0, 0), &family()), verdict);
    }

    #[test]
    fn a_game_window_behind_the_shell_is_pulled_forward_only_while_it_settles() {
        let windows = [shell(), window(20, WAR3, Rect::new(100, 100, 900, 700))];
        let verdict = judge(&scene(&windows, SHELL, OWN), &family());
        assert_eq!(
            verdict,
            Verdict::Behind {
                hwnd: 20,
                pid: WAR3,
                covers: false
            }
        );
        assert!(should_recover(verdict, true, None));
        assert!(!should_recover(verdict, false, None));
        // The player went to the Shell themselves: left alone.
        assert!(!should_recover(
            verdict,
            true,
            Some(Duration::from_secs(60))
        ));
        // Full-screen but under the Shell: the player sees the Shell, so it does not "cover".
        let windows = [shell(), window(20, WAR3, SCREEN)];
        assert!(matches!(
            judge(&scene(&windows, SHELL, OWN), &family()),
            Verdict::Behind { covers: false, .. }
        ));
    }

    #[test]
    fn the_game_in_front_or_another_program_in_front_needs_nothing() {
        let windows = [window(20, WAR3, SCREEN), shell()];
        assert_eq!(
            judge(&scene(&windows, 20, WAR3), &family()),
            Verdict::InFront
        );
        let discord = window(30, 50, Rect::new(0, 0, 400, 300));
        let windows = [discord.clone(), window(20, WAR3, SCREEN), shell()];
        let verdict = judge(&scene(&windows, 30, 50), &family());
        assert_eq!(verdict, Verdict::Elsewhere);
        assert!(!should_recover(verdict, true, None));
        // A minimized foreground window is nobody's.
        let windows = [
            WindowDescriptor {
                minimized: true,
                ..discord
            },
            WindowDescriptor {
                topmost: true,
                ..window(20, WAR3, SCREEN)
            },
            shell(),
        ];
        assert!(matches!(
            judge(&scene(&windows, 30, 50), &family()),
            Verdict::Behind { covers: true, .. }
        ));
    }

    #[test]
    fn minimized_hidden_and_tool_windows_are_not_the_game_on_the_screen() {
        let windows = [
            WindowDescriptor {
                minimized: true,
                ..window(20, WAR3, SCREEN)
            },
            WindowDescriptor {
                visible: false,
                ..window(21, LAUNCHER, SCREEN)
            },
            WindowDescriptor {
                tool_window: true,
                ..window(22, LAUNCHER, SCREEN)
            },
            WindowDescriptor {
                empty: true,
                ..window(23, WAR3, Rect::default())
            },
            shell(),
            // Not the game's.
            window(24, 60, SCREEN),
        ];
        let verdict = judge(&scene(&windows, SHELL, OWN), &family());
        assert_eq!(verdict, Verdict::NoWindow);
        assert!(!should_recover(verdict, true, None));
    }

    #[test]
    fn a_launchers_child_is_the_game_and_the_front_most_window_wins() {
        // The launcher's splash under the Shell, its child's full-screen window above it.
        let windows = [
            WindowDescriptor {
                topmost: true,
                ..window(20, WAR3, Rect::new(-1, -1, 801, 601))
            },
            shell(),
            window(21, LAUNCHER, Rect::new(200, 200, 400, 300)),
        ];
        assert_eq!(
            judge(&scene(&windows, SHELL, OWN), &family()),
            Verdict::Behind {
                hwnd: 20,
                pid: WAR3,
                covers: true
            }
        );
        // Without the child in the family only the launcher's window counts.
        assert_eq!(
            judge(&scene(&windows, SHELL, OWN), &HashSet::from([LAUNCHER])),
            Verdict::Behind {
                hwnd: 21,
                pid: LAUNCHER,
                covers: false
            }
        );
    }

    #[test]
    fn the_watch_is_bounded() {
        assert!(WATCH_POLL < RECOVER_GAP);
        assert!(SETTLE >= Duration::from_secs(10) && SETTLE <= GAME_WAIT);
        assert!(CHOICE_GRACE >= Duration::from_secs(2));
        assert!(
            !covers(SCREEN, Rect::default()),
            "an empty monitor rectangle is never covered"
        );
    }

    #[test]
    fn settle_choice_and_clear() {
        let front = GameFront::new();
        assert!(!front.is_settling());
        front.pid.store(WAR3, Ordering::Release);
        front.settle("test");
        assert!(front.is_settling());
        front.player_chose_shell();
        assert!(front.chose_shell.lock().is_some());
        front.back_in_front(WAR3);
        assert!(front.chose_shell.lock().is_none());
        front.player_chose_shell();
        front.clear();
        assert!(!front.is_settling() && front.chose_shell.lock().is_none());
        assert_eq!(front.game_pid(), None);
        // No game: the choice is not remembered.
        front.player_chose_shell();
        assert!(front.chose_shell.lock().is_none());
    }
}
