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
//!
//! D-123 puts the watch and the Shell's own focus handler under one policy ([`super::focus_policy`]): the game is its
//! family, its folder and the launchers' helpers; a window of theirs in front is never taken over (the watch checks
//! again right before it switches); a nobody's foreground must last two looks; every automatic bring-to-front, the
//! watch's and [`GameFront::reclaim`]'s, comes out of one budget; and every foreground change during the game is
//! logged with its window class, title, process and owner ([`log_foreground_change`]).

use std::collections::HashSet;
use std::sync::atomic::{AtomicBool, AtomicIsize, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Weak};
use std::time::{Duration, Instant};

use clubshell_winutil::process::{
    d3d_exclusive_fullscreen, descendants, parents, runs_above_me, snapshot_image_name,
};
use clubshell_winutil::window::{force_foreground, foreground_window, window_info, window_pid};
use clubshell_winutil::Rect;
use parking_lot::Mutex;
use tauri::async_runtime::JoinHandle;

use super::focus_policy::{
    classify, counts_as_game, image_name, is_foreign_launcher, is_launcher_tile, log_title,
    should_step_back, Action, Candidate, Evidence, FocusPolicy, Foreground, GameProcesses, Gate,
    Owner, RAISE_SHOWN,
};
use super::open_windows::{
    all_windows, bring_to_front, is_minimized, program_windows, WindowDescriptor,
};
use super::window_guard::{minimize_window, own_folder, process_path};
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
    /// The game's own folder ([`own_folder`] of the reported pid's image): its processes are the game's (D-123).
    folder: Mutex<Option<String>>,
    /// Settle period, the player's choice, the bring-to-front budget (D-123).
    policy: Mutex<FocusPolicy>,
    /// The watch is putting the game in front: the Shell's own focus event must not start a second attempt.
    recovering: AtomicBool,
    episode: Mutex<Episode>,
    /// The foreground window last logged during the game ([`log_foreground_change`]).
    last_foreground: AtomicIsize,
    /// The window of the game or a helper last seen in front, not minimized: iconic later, the player minimized it
    /// ([`GameFront::minimized_leave`]).
    last_game_side: AtomicIsize,
    /// The process the Agent reported is a launcher (a "Steam" tile): its clients' windows are the game.
    launcher_tile: AtomicBool,
    /// Windows an automatic bring-to-front skipped, with why (logged once each).
    skipped: Mutex<HashSet<(isize, &'static str)>>,
    /// The Shell's main window, minimized when it steps back ([`should_step_back`]).
    shell_hwnd: AtomicIsize,
    /// The Shell minimized its main window for this game's window: restored when game mode ends.
    stepped_back: AtomicBool,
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
    /// The process the Agent reported is a launcher: its clients' windows are the game ([`is_foreign_launcher`]).
    pub launcher_tile: bool,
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
    let shown = |w: &&WindowDescriptor| {
        family.contains(&w.pid)
            && w.visible
            && !w.cloaked
            && !w.empty
            && !w.minimized
            && !w.no_activate
            && !w.tool_window
            && !is_foreign_launcher(&w.exe_path, scene.launcher_tile)
    };
    // D-126: a launcher that stays open (the iCCup Launcher's window above war3.exe) is not the game on the screen: a
    // window of the family that covers the primary monitor wins over the front-most one.
    let game = scene
        .windows
        .iter()
        .enumerate()
        .find(|(_, w)| shown(w) && covers(w.rect, scene.primary))
        .or_else(|| scene.windows.iter().enumerate().find(|(_, w)| shown(w)));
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
    /// Image path of the foreground's process; empty when unknown (or the Shell's own).
    foreground_exe: String,
    windows: Vec<WindowDescriptor>,
}

impl Poll {
    fn take() -> Self {
        let fg = foreground_window();
        let foreground_pid = if fg == 0 {
            0
        } else {
            window_pid(fg).unwrap_or(0)
        };
        let foreground_exe = if foreground_pid == 0 || foreground_pid == std::process::id() {
            String::new()
        } else {
            process_path(foreground_pid).unwrap_or_default()
        };
        Self {
            foreground_pid,
            foreground_exe,
            windows: program_windows(),
        }
    }

    /// The foreground is another program's: the player went there.
    fn elsewhere(&self, target: u32) -> bool {
        self.foreground_pid != 0
            && self.foreground_pid != std::process::id()
            && self.foreground_pid != target
    }

    /// [`elsewhere`](Self::elsewhere) for a game: no process of the game or of a launcher's helper owns the
    /// foreground.
    fn elsewhere_from(&self, game: &GameProcesses) -> bool {
        self.foreground_pid != 0
            && self.foreground_pid != std::process::id()
            && !game.is_game_side(self.foreground_pid, &self.foreground_exe)
    }

    /// A window of the game itself (not a helper's) owns the foreground.
    fn game_in_front(&self, game: &GameProcesses) -> bool {
        game.is_game(self.foreground_pid, &self.foreground_exe)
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
        *self.folder.lock() = None;
        self.launcher_tile.store(false, Ordering::Release);
        self.policy.lock().reset();
        *self.episode.lock() = Episode::default();
        self.last_foreground.store(0, Ordering::Release);
        self.last_game_side.store(0, Ordering::Release);
        self.skipped.lock().clear();
    }

    /// The Shell stepped back for a game's window since the last call ([`should_step_back`]): it must come back.
    pub fn take_stepped_back(&self) -> bool {
        self.stepped_back.swap(false, Ordering::AcqRel)
    }

    /// `running` with `pid` (a successor replaces the target): waits for the game's window and brings it to the front.
    /// `shell_hwnd`: the Shell's main window (it steps back when the game's window cannot be raised).
    pub fn track(self: &Arc<Self>, pid: u32, shell_hwnd: isize) {
        let generation = self.generation.fetch_add(1, Ordering::AcqRel) + 1;
        self.pid.store(pid, Ordering::Release);
        self.shell_hwnd.store(shell_hwnd, Ordering::Release);
        let path = process_path(pid);
        // An elevated / LocalSystem launcher (iCCup «с правами администратора») cannot be opened by the player's
        // Shell: its image name comes from a process snapshot then.
        let snapshot = if path.is_none() {
            snapshot_image_name(pid)
        } else {
            None
        };
        let launcher_tile = is_launcher_tile(path.as_deref(), snapshot.as_deref());
        tracing::info!(
            pid,
            image = %path.as_deref().map(image_name).or(snapshot.clone()).unwrap_or_default(),
            accessible = path.is_some(),
            launcher_tile,
            "game tracked"
        );
        self.launcher_tile.store(launcher_tile, Ordering::Release);
        *self.folder.lock() = path.as_deref().and_then(own_folder);
        self.settle("running");
        let me = Arc::clone(self);
        tauri::async_runtime::spawn(async move { me.wait_game(generation, pid).await });
    }

    /// (Re)starts the settle period ([`SETTLE`]): a game's start, its successor, a display change during it.
    pub fn settle(&self, why: &'static str) {
        self.policy.lock().settle(Instant::now(), SETTLE);
        *self.episode.lock() = Episode::default();
        tracing::debug!(why, "game watch: settle period");
    }

    /// Within the settle period.
    pub fn is_settling(&self) -> bool {
        self.policy.lock().is_settling(Instant::now())
    }

    /// The player went to the Shell on purpose during the game (Alt+Tab to the Shell, the HUD's "back").
    pub fn player_chose_shell(&self) {
        if self.game_pid().is_some() {
            self.policy.lock().player_chose_shell(Instant::now());
            tracing::info!("game watch: the player chose the shell");
        }
    }

    /// The player chose the Shell and the game has not been in front since.
    pub fn has_player_choice(&self) -> bool {
        self.policy.lock().has_player_choice()
    }

    /// The Shell's main window got the foreground during the game (D-123): what the policy makes of it, given the
    /// input at that moment and what holds the Shell in front regardless (`held`: the lock, a panel).
    /// The window of the game or a helper that last had the foreground being minimized now (the player's minimize,
    /// or D-120's display-mode change) counts too. Blocking: `IsIconic`, and the window list when it is.
    pub fn shell_focused(&self, evidence: Evidence, held: Option<&'static str>) -> Action {
        let held = held.or_else(|| self.is_recovering().then_some("watch"));
        let left = self.minimized_leave();
        let action = self
            .policy
            .lock()
            .shell_focused_after(Instant::now(), evidence, held, left);
        if let Some((hwnd, topmost)) = left {
            let by_player = self.policy.lock().is_player_minimized(hwnd);
            log_minimized_leave(hwnd, topmost, by_player);
        }
        action
    }

    /// The window of the game or a helper last seen in front is iconic now: (`hwnd`, topmost), once. Blocking.
    fn minimized_leave(&self) -> Option<(isize, bool)> {
        let hwnd = self.last_game_side.load(Ordering::Acquire);
        if hwnd == 0 || !is_minimized(hwnd) {
            return None;
        }
        if self
            .last_game_side
            .compare_exchange(hwnd, 0, Ordering::AcqRel, Ordering::Acquire)
            .is_err()
        {
            return None;
        }
        let topmost = all_windows()
            .iter()
            .find(|w| w.hwnd == hwnd)
            .is_some_and(|w| w.topmost);
        Some((hwnd, topmost))
    }

    /// The watch's look at a minimize (the foreground may stay on the minimized window: no focus event). Blocking.
    fn note_minimized_leave(&self) {
        if let Some((hwnd, topmost)) = self.minimized_leave() {
            let by_player = self
                .policy
                .lock()
                .left_by_minimize(Instant::now(), hwnd, topmost);
            log_minimized_leave(hwnd, topmost, by_player);
        }
    }

    /// The window an automatic bring-to-front raises for the game `pid`: its own windows first (Z order), then the
    /// game's other processes'; the first the policy allows ([`FocusPolicy::may_raise`]: never a minimized window
    /// unless D-120's, never a launcher's client the player did not launch). Skips are logged once per window.
    fn pick_window<'a>(
        &self,
        windows: &'a [WindowDescriptor],
        pid: u32,
        game: &GameProcesses,
        by: &'static str,
    ) -> Option<&'a WindowDescriptor> {
        let now = Instant::now();
        let launcher_tile = self.launcher_tile.load(Ordering::Acquire);
        let policy = self.policy.lock();
        let ordered = windows.iter().filter(|w| w.pid == pid).chain(
            windows
                .iter()
                .filter(|w| w.pid != pid && game.is_game(w.pid, &w.exe_path)),
        );
        for w in ordered {
            let candidate = Candidate {
                hwnd: w.hwnd,
                pid: w.pid,
                exe_path: &w.exe_path,
                minimized: w.minimized,
                topmost: w.topmost,
            };
            // The reported process's own windows are the game (the iCCup Launcher of an iCCup tile).
            let as_game = counts_as_game(w.pid, pid, launcher_tile);
            match policy.may_raise(now, &candidate, as_game) {
                Ok(why) => {
                    if why != RAISE_SHOWN {
                        tracing::info!(by, pid = w.pid, hwnd = w.hwnd, iconic = w.minimized, topmost = w.topmost, title = %log_title(&w.title), reason = why, "window restored automatically");
                    }
                    return Some(w);
                }
                Err(why) => {
                    if self.skipped.lock().insert((w.hwnd, why)) {
                        tracing::info!(by, pid = w.pid, hwnd = w.hwnd, iconic = w.minimized, topmost = w.topmost, process = %image_name(&w.exe_path), title = %log_title(&w.title), reason = why, "window not raised automatically");
                    }
                }
            }
        }
        None
    }

    /// The game's processes now: the family of `roots` (the reported pid with it) and the game's folder. Blocking.
    pub(crate) fn processes(&self, roots: &HashSet<u32>) -> GameProcesses {
        GameProcesses {
            family: family_of(roots),
            folder: self.folder.lock().clone(),
        }
    }

    /// The watch is putting the game in front right now.
    pub fn is_recovering(&self) -> bool {
        self.recovering.load(Ordering::Acquire)
    }

    /// The game owns the foreground again: the player's choice and the attempts are forgotten.
    fn back_in_front(&self, game: u32) {
        self.policy.lock().game_in_front();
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
        let mut helper_logged = false;
        let mut failures: u32 = 0;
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
            let me = Arc::clone(&self);
            let Ok((poll, game)) = tauri::async_runtime::spawn_blocking(move || {
                (Poll::take(), me.processes(&HashSet::from([pid])))
            })
            .await
            else {
                return;
            };
            log_new_windows(&poll.windows, &game, &mut seen_others);
            if poll.game_in_front(&game) {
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
            if poll.foreground_pid != 0
                && game.is_game_side(poll.foreground_pid, &poll.foreground_exe)
            {
                // A launcher's window (Steam's, Battle.net's) is in front: never taken over (D-123); the game comes
                // up from there, or the Shell gets the foreground back and the wait goes on.
                if !std::mem::replace(&mut helper_logged, true) {
                    tracing::info!(
                        pid,
                        foreground = poll.foreground_pid,
                        process = %image_name(&poll.foreground_exe),
                        "a launcher's window is in front; the game is not pulled over it"
                    );
                }
                tokio::time::sleep(POLL).await;
                continue;
            }
            if poll.elsewhere_from(&game) {
                tracing::info!(
                    pid,
                    foreground = poll.foreground_pid,
                    process = ?super::window_guard::process_name_of(poll.foreground_pid),
                    "the player moved to another program; the game is not pulled forward"
                );
                return;
            }
            // The reported process's own window first, then one of the processes it started (a launcher's game) or
            // of the game's folder.
            let window = self.pick_window(&poll.windows, pid, &game, "wait");
            if let Some(window) = window {
                if !found {
                    found = true;
                    tracing::info!(pid, owner = window.pid, hwnd = window.hwnd, ms = elapsed.as_millis(), title = %window.title, "game window found");
                }
                let (hwnd, target) = (window.hwnd, window.pid);
                let (ok, elevated, image) = tauri::async_runtime::spawn_blocking(move || {
                    let ok = bring_to_front(hwnd, target);
                    let image = process_path(target)
                        .as_deref()
                        .map(image_name)
                        .or_else(|| snapshot_image_name(target))
                        .unwrap_or_default();
                    (ok, runs_above_me(target), image)
                })
                .await
                .unwrap_or((false, false, String::new()));
                if ok {
                    tracing::info!(pid, owner = target, hwnd, ok, process = %image, elevated, "game window brought to front");
                    return;
                }
                failures += 1;
                let chose_shell = self.policy.lock().has_player_choice();
                let already = self.stepped_back.load(Ordering::Acquire);
                let step_back = should_step_back(ok, elevated, failures, chose_shell, already);
                if failures == 1 || step_back {
                    // `elevated`: the process runs above the Shell (elevated, LocalSystem): UIPI may refuse the raise.
                    tracing::info!(pid, owner = target, hwnd, ok, process = %image, elevated, failures, step_back, "game window not brought to front");
                }
                if step_back {
                    let shell = self.shell_hwnd.load(Ordering::Acquire);
                    if shell != 0 {
                        self.stepped_back.store(true, Ordering::Release);
                        let _ =
                            tauri::async_runtime::spawn_blocking(move || minimize_window(shell))
                                .await;
                        tracing::info!(pid, owner = target, hwnd, process = %image, "the shell steps back: its window minimized so the game's window comes up");
                    }
                }
            }
            tokio::time::sleep(POLL).await;
        }
    }

    /// The Shell's own window got the foreground during a game without the player coming to it (a game re-creating
    /// its window on a display-mode change, a launcher's window closing): the game's window goes back in front
    /// (SHELL_CHANGES 81) — unless, by the time the window is found, the foreground is no longer the Shell's or
    /// nobody's (a window of the game or of a helper took it: never taken over, D-123). The caller asked the budget
    /// ([`FocusPolicy::shell_focused`]).
    pub fn reclaim(self: &Arc<Self>, shell_hwnd: isize) {
        let Some(pid) = self.game_pid() else {
            return;
        };
        if self.is_recovering() {
            return; // the watch's own Alt+Tab-twice put the Shell in front for a moment
        }
        let me = Arc::clone(self);
        tauri::async_runtime::spawn(async move {
            let worker = Arc::clone(&me);
            let outcome = tauri::async_runtime::spawn_blocking(move || {
                let game = worker.processes(&HashSet::from([pid]));
                let (_, owner) = current_foreground(shell_hwnd, &game);
                if !matches!(owner, Owner::Shell | Owner::Nobody | Owner::System) {
                    return Err(owner);
                }
                let poll = Poll::take();
                Ok(worker
                    .pick_window(&poll.windows, pid, &game, "reclaim")
                    .map(|w| (w.hwnd, w.pid, bring_to_front(w.hwnd, w.pid))))
            })
            .await;
            if me.game_pid() != Some(pid) {
                return;
            }
            match outcome {
                Ok(Ok(Some((hwnd, owner, ok)))) => tracing::info!(pid, owner, hwnd, ok, "shell got the foreground during the game; game window brought back"),
                Ok(Ok(None)) => tracing::info!(pid, "shell got the foreground during the game; the game has no window to bring back (none, minimized or a launcher's)"),
                Ok(Err(owner)) => tracing::info!(pid, owner = owner.as_str(), "shell got the foreground during the game; the foreground moved on, nothing brought back"),
                Err(_) => {}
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
    // D-123: every foreground change during the game, whoever owns it, goes to the log.
    {
        let front = Arc::clone(&front);
        let shell_hwnd = kiosk.window.hwnd();
        let _ = tauri::async_runtime::spawn_blocking(move || {
            log_foreground_change(&front, game, shell_hwnd);
            front.note_minimized_leave();
        })
        .await;
    }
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
    let launcher_tile = front.launcher_tile.load(Ordering::Acquire);
    let worker = Arc::clone(&front);
    let Ok(look) = tauri::async_runtime::spawn_blocking(move || {
        let processes = worker.processes(&roots);
        observe(&roots, launcher_tile, &processes, shell_hwnd, fallback)
    })
    .await
    else {
        return;
    };
    let Look {
        verdict,
        member,
        nobody,
    } = look;
    if let Some(pid) = member {
        // A process of the game the Agent has not reported (a launcher's child): allowed like the game itself.
        kiosk.allow_game_pid(pid);
    }
    let Verdict::Behind { hwnd, pid, covers } = verdict else {
        if verdict == Verdict::InFront {
            front.back_in_front(game);
        }
        front.policy.lock().watch_saw_someone();
        return;
    };
    let settling = front.is_settling();
    let chose = front.policy.lock().chose_shell_ago(Instant::now());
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
        // D-123: one budget with the focus handler's reclaim, a backoff after the player's choice, and a second look
        // at a nobody's foreground (a launcher handing over to the game, a window being re-created).
        match front.policy.lock().watch_attempt(Instant::now(), nobody) {
            Gate::Go => {}
            Gate::Limited { first: true } => {
                tracing::warn!(
                    game,
                    owner = pid,
                    "game watch: too many automatic switches this minute; paused"
                );
                return;
            }
            _ => return,
        }
        episode.attempts += 1;
        episode.last = Some(Instant::now());
        episode.attempts
    };
    front.recovering.store(true, Ordering::Release);
    let worker = Arc::clone(&front);
    let ok = tauri::async_runtime::spawn_blocking(move || {
        let processes = worker.processes(&HashSet::from([game, pid]));
        recover(shell_hwnd, hwnd, pid, covers, &processes)
    })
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

/// The watch's look: the verdict, a process of the game outside `roots` that is in front or has the game's window,
/// and whether the foreground was nobody's.
struct Look {
    verdict: Verdict,
    member: Option<u32>,
    nobody: bool,
}

/// The watch's look (blocking). Enumerates the windows only when the foreground is the Shell's, nobody's or
/// minimized. A launcher helper's window in front counts as the game in front (D-123): it is never taken over.
fn observe(
    roots: &HashSet<u32>,
    launcher_tile: bool,
    game: &GameProcesses,
    shell_hwnd: isize,
    fallback: Rect,
) -> Look {
    let own_pid = std::process::id();
    let foreground = foreground_window();
    let foreground_pid = if foreground == 0 {
        0
    } else {
        window_pid(foreground).unwrap_or(0)
    };
    let look = |verdict, member| Look {
        verdict,
        member,
        nobody: foreground == 0 || foreground_pid == 0,
    };
    if foreground != 0 && roots.contains(&foreground_pid) {
        return look(Verdict::InFront, None);
    }
    let new_member = |pid: u32| (!roots.contains(&pid)).then_some(pid);
    if foreground != 0
        && foreground_pid != 0
        && foreground_pid != own_pid
        && !is_minimized(foreground)
    {
        let exe = process_path(foreground_pid).unwrap_or_default();
        return if game.is_game(foreground_pid, &exe) {
            look(Verdict::InFront, new_member(foreground_pid))
        } else if game.is_game_side(foreground_pid, &exe) {
            look(Verdict::InFront, None)
        } else {
            look(Verdict::Elsewhere, None)
        };
    }
    let windows = all_windows();
    // The family, and the processes of the game's folder that show a window.
    let mut family = game.family.clone();
    family.extend(
        windows
            .iter()
            .filter(|w| game.is_game(w.pid, &w.exe_path))
            .map(|w| w.pid),
    );
    let primary = clubshell_winutil::monitor::primary().map_or(fallback, |m| m.rect);
    let verdict = judge(
        &Scene {
            windows: &windows,
            foreground,
            foreground_pid,
            own_pid,
            shell_hwnd,
            primary,
            launcher_tile,
        },
        &family,
    );
    let member = match verdict {
        Verdict::InFront => new_member(foreground_pid),
        Verdict::Behind { pid, .. } => new_member(pid),
        _ => None,
    };
    look(verdict, member)
}

/// The foreground window now, described, and who owns it (D-123). Blocking.
pub(crate) fn current_foreground(shell_hwnd: isize, game: &GameProcesses) -> (Foreground, Owner) {
    let fg = describe_foreground(foreground_window());
    let owner = classify(&fg, std::process::id(), shell_hwnd, game);
    (fg, owner)
}

/// `hwnd` (the foreground) as the focus policy sees it; pid 0 when it is gone. Blocking.
pub(crate) fn describe_foreground(hwnd: isize) -> Foreground {
    let info = window_info(hwnd);
    let pid = info.as_ref().map_or(0, |i| i.pid);
    let exe_path = if pid == 0 {
        String::new()
    } else {
        process_path(pid).unwrap_or_default()
    };
    let (class, title) = info.map(|i| (i.class, i.title)).unwrap_or_default();
    Foreground {
        hwnd,
        pid,
        exe_path,
        class,
        title,
        minimized: hwnd != 0 && is_minimized(hwnd),
    }
}

/// Logs the foreground when it changed since the last look during `game` (D-123): window class, title, process and
/// owner, so a "pid 0" foreground is identifiable. Blocking.
fn log_foreground_change(front: &GameFront, game: u32, shell_hwnd: isize) {
    let hwnd = foreground_window();
    if front.last_foreground.swap(hwnd, Ordering::AcqRel) == hwnd {
        return;
    }
    let processes = front.processes(&HashSet::from([game]));
    let (fg, owner) = current_foreground(shell_hwnd, &processes);
    if owner.is_game_side() && !fg.minimized {
        front.policy.lock().window_in_front(hwnd);
        front.last_game_side.store(hwnd, Ordering::Release);
    }
    tracing::info!(
        game,
        hwnd,
        pid = fg.pid,
        process = %image_name(&fg.exe_path),
        class = %fg.class,
        title = %log_title(&fg.title),
        minimized = fg.minimized,
        owner = owner.as_str(),
        "foreground during the game"
    );
}

/// What Alt+Tab twice did for the player (D-120). Blocking. A window that does not cover the screen is first just
/// brought to the front. One that does — a Direct3D game in exclusive fullscreen whose device was lost — goes the way
/// the player's two Alt+Tabs went: the Shell takes the foreground (the game sees itself deactivated and minimizes
/// itself), then the game is restored and activated, resets its device and draws. Right before, the foreground is
/// looked at again: a window of the game or of a helper that took it meanwhile is never taken over (D-123).
pub(crate) fn recover(
    shell_hwnd: isize,
    hwnd: isize,
    pid: u32,
    covers: bool,
    game: &GameProcesses,
) -> bool {
    let (fg, owner) = current_foreground(shell_hwnd, game);
    if owner.is_game_side() && !fg.minimized {
        tracing::info!(
            pid = fg.pid,
            owner = owner.as_str(),
            "game watch: a window of the game is in front already; nothing switched"
        );
        return true;
    }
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

/// Logs a minimize of the game's or a helper's window that took it out of the front.
fn log_minimized_leave(hwnd: isize, topmost: bool, by_player: bool) {
    if by_player {
        tracing::info!(hwnd, iconic = true, topmost, reason = "minimized by the player", "the game's window was minimized; the shell keeps the foreground and does not restore it automatically");
    } else {
        tracing::info!(
            hwnd,
            iconic = true,
            topmost,
            reason = "display-mode change while settling (D-120)",
            "an exclusive-fullscreen game's window minimized while it settles; it may be restored"
        );
    }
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

fn log_new_windows(windows: &[WindowDescriptor], game: &GameProcesses, seen: &mut HashSet<u32>) {
    for w in windows.iter().filter(|w| !game.is_game(w.pid, &w.exe_path)) {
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
            launcher_tile: false,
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
        // D-126: the launcher's window above the full-screen game (the iCCup Launcher stays open): the game wins.
        let launcher_on_top = [
            window(21, LAUNCHER, Rect::new(200, 200, 400, 300)),
            shell(),
            WindowDescriptor {
                topmost: true,
                ..window(20, WAR3, SCREEN)
            },
        ];
        assert_eq!(
            judge(&scene(&launcher_on_top, SHELL, OWN), &family()),
            Verdict::Behind {
                hwnd: 20,
                pid: WAR3,
                covers: false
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
    fn a_launchers_client_is_not_the_game_on_the_screen() {
        // Battle.net started war3's launcher; its window is up, war3 shows none: nothing to bring forward.
        let battle = WindowDescriptor {
            exe_path: r"C:\Program Files (x86)\Battle.net\Battle.net.exe".into(),
            ..window(40, LAUNCHER, Rect::new(100, 100, 900, 700))
        };
        let windows = [shell(), battle.clone()];
        assert_eq!(
            judge(&scene(&windows, SHELL, OWN), &family()),
            Verdict::NoWindow
        );
        // ... unless the player launched the launcher itself (a "Steam" tile).
        let tile = Scene {
            launcher_tile: true,
            ..scene(&windows, SHELL, OWN)
        };
        assert!(matches!(
            judge(&tile, &family()),
            Verdict::Behind { hwnd: 40, .. }
        ));
        // A minimized game window is never the game on the screen.
        let windows = [
            shell(),
            WindowDescriptor {
                minimized: true,
                topmost: true,
                ..window(20, WAR3, SCREEN)
            },
        ];
        assert_eq!(
            judge(&scene(&windows, SHELL, OWN), &family()),
            Verdict::NoWindow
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
    fn the_launch_wait_picks_the_iccup_launchers_window_but_never_steams() {
        const ICCUP: u32 = 5150;
        const STEAM: u32 = 77;
        let window = |hwnd: isize, pid: u32, exe: &str, minimized: bool| WindowDescriptor {
            hwnd,
            pid,
            title: "w".into(),
            exe_path: exe.into(),
            visible: true,
            minimized,
            ..WindowDescriptor::default()
        };
        let front = GameFront::new();
        // An elevated launcher: its path unknown to the Shell (empty), the tile not recognised — still the game.
        for exe in ["", r"G:\Warcraft III\iCCup Launcher.exe"] {
            let windows = [
                window(0x200, STEAM, r"G:\Steam\steam.exe", false),
                window(0x500, ICCUP, exe, false),
            ];
            let game = GameProcesses {
                family: HashSet::from([ICCUP]),
                folder: None,
            };
            let picked = front.pick_window(&windows, ICCUP, &game, "test");
            assert_eq!(picked.map(|w| w.hwnd), Some(0x500), "{exe:?}");
        }
        // A Steam game tile (cs2, 1234): Steam's window is in the family's view (a helper) but never picked.
        let windows = [window(0x200, STEAM, r"G:\Steam\steam.exe", false)];
        let game = GameProcesses {
            family: HashSet::from([1234, STEAM]),
            folder: None,
        };
        assert!(front.pick_window(&windows, 1234, &game, "test").is_none());
        // Minimized by the player: never restored.
        front
            .policy
            .lock()
            .left_by_minimize(Instant::now(), 0x500, false);
        let windows = [window(
            0x500,
            ICCUP,
            r"G:\Warcraft III\iCCup Launcher.exe",
            true,
        )];
        let game = GameProcesses {
            family: HashSet::from([ICCUP]),
            folder: None,
        };
        assert!(front.pick_window(&windows, ICCUP, &game, "test").is_none());
        assert!(!front.take_stepped_back());
    }

    #[test]
    fn settle_choice_and_clear() {
        let front = GameFront::new();
        assert!(!front.is_settling());
        front.pid.store(WAR3, Ordering::Release);
        front.settle("test");
        assert!(front.is_settling());
        front.player_chose_shell();
        assert!(front.has_player_choice());
        front.back_in_front(WAR3);
        assert!(!front.has_player_choice());
        front.player_chose_shell();
        front.clear();
        assert!(!front.is_settling() && !front.has_player_choice());
        assert_eq!(front.game_pid(), None);
        // No game: the choice is not remembered.
        front.player_chose_shell();
        assert!(!front.has_player_choice());
    }
}
