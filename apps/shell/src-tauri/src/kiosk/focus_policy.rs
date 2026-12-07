//! One focus policy while a game runs (D-123): who owns the foreground, when the Shell's window getting it means the
//! player came to the Shell, and how often the Shell may put the game back in front by itself. Pure: the kiosk feeds
//! it what it saw (the foreground window, the mouse and Alt at that moment, the player's explicit choices, the clock)
//! and does what it answers; [`super::front`] and [`super::window_guard`] hold the Windows side.
//!
//! The rules:
//! - **The game** is the process the Agent reported, every process it started (its family, D-120), every process
//!   running from the game's own folder (GenTool's `GenToolUpdater.exe` next to `generals.exe`), and the launchers'
//!   known helpers by image name ([`LAUNCHER_HELPERS`]: `steamwebhelper.exe`, Battle.net, EA, Epic, Riot, Ubisoft,
//!   GOG, Easy Anti-Cheat; anything named iCCup, [`LAUNCHER_HELPER_FRAGMENTS`]), which a running launcher starts
//!   long before the game and never as its child. The foreground moving among them is "still in the game": nothing
//!   is done.
//! - **The player came to the Shell** only on an explicit act — Alt+Tab to the Shell, the HUD's "back" (both
//!   [`FocusPolicy::player_chose_shell`]) — or when the Shell's window got the foreground under a mouse button held on
//!   the Shell's own window ([`Evidence::click_on_shell`]), or with Alt held (Windows' own switcher, when the kiosk's
//!   is off). Recent input alone is never that: a mouse moving over a game, an RTS player's clicks, the Alt the Shell
//!   itself injects to win the foreground all reset `GetLastInputInfo` (1.0.33's `input_ms` 0–16 ms). While the game
//!   settles (D-120) only the explicit act counts. A foreground that is nobody's (no window, a window already gone,
//!   pid 0), Windows' own (taskbar, desktop) or another program's is never "the player came to the Shell".
//! - **The Shell gives the game the foreground back by itself** when its window got it with no such act; never when a
//!   window of the game or of a helper is in front; at most [`AUTO_FRONT_MAX`] times per [`AUTO_FRONT_WINDOW`], and not
//!   within [`PLAYER_BACKOFF`] of the player's choice. The game watch (D-120) asks the same budget, and acts on a
//!   nobody's foreground only once it lasted two of its looks (a launcher handing over to the game passes through it).
//! - **A minimized window is never restored by itself** ([`FocusPolicy::may_raise`], 1.0.34 fix): every automatic
//!   bring-to-front (the reclaim, the watch, the wait for the game's window) skips an iconic window. The one exception
//!   is D-120's: within the settle period, a *topmost* window of the game (Direct3D puts an exclusive-fullscreen
//!   game's window in the topmost band, and the style stays while it is iconic) that the player did not minimize —
//!   the display-mode change at launch minimized it. A Steam or launcher window is never topmost.
//! - **Minimizing is the player leaving** ([`FocusPolicy::left_by_minimize`]): when the window of the game or of a
//!   helper that last had the foreground is iconic now (the Shell or nobody got the foreground because of it), the
//!   player left it — the Shell keeps the foreground (as after Alt+Tab to the Shell) and that window is never
//!   brought back until it is in front again (the dock, the taskbar, Alt+Tab). Not within the settle period for a
//!   topmost window (the D-120 exception above).
//! - **A launcher's client is never raised by itself** (`steam.exe`, `steamwebhelper.exe`, Battle.net, Epic, EA,
//!   Riot, …: an image of [`LAUNCHER_HELPERS`]): only the game's own windows are — unless the process the Agent
//!   reported is itself a launcher (a "Steam" tile: Steam's windows are the game the player launched; the D-123 CEF
//!   popup case keeps working for it, minimized windows still excepted). The reported process's own windows are
//!   always the game ([`counts_as_game`]): an iCCup tile's exe *is* `iCCup Launcher.exe`, and its window is what the
//!   player must click «Play» in. The tile is told a launcher by the image name from a process snapshot too
//!   ([`is_launcher_tile`]): a launcher run «с правами администратора» as LocalSystem cannot be opened by the
//!   player's Shell, so its path is unknown.
//! - **The Shell steps back** ([`should_step_back`]): when the window of the game the Shell waits for at launch
//!   belongs to a process running above the Shell (elevated, LocalSystem — UIPI may refuse the bring-to-front) and
//!   [`STEP_BACK_AFTER`] bring-to-fronts failed, the Shell minimizes its own main window once: Windows activates the
//!   next window itself, which no foreground lock or integrity level refuses. Never after the player chose the Shell.

use std::collections::{HashSet, VecDeque};
use std::time::{Duration, Instant};

use super::open_windows::is_hidden_exe;
use super::window_guard::{normalize_path, SKIP_CLASSES};

/// Automatic bring-to-front attempts (the focus handler's and the watch's together) allowed per [`AUTO_FRONT_WINDOW`].
pub const AUTO_FRONT_MAX: usize = 6;
/// The sliding window of [`AUTO_FRONT_MAX`].
pub const AUTO_FRONT_WINDOW: Duration = Duration::from_secs(60);
/// After the player chose the Shell, no automatic bring-to-front for this long (equal to D-120's choice grace).
pub const PLAYER_BACKOFF: Duration = Duration::from_secs(5);
/// Characters of a window title kept in the log.
pub const TITLE_LOG_CHARS: usize = 60;

/// Image names (lower case) of launcher clients and helpers that open windows of their own and take the foreground
/// during a game. The Agent's `AccountInjector.LauncherProcessNames` lists the same clients.
pub const LAUNCHER_HELPERS: &[&str] = &[
    // Steam
    "steam.exe",
    "steamwebhelper.exe",
    "gameoverlayui.exe",
    // GenTool (C&C Generals / Zero Hour)
    "gentoolupdater.exe",
    // Battle.net
    "battle.net.exe",
    "battle.net launcher.exe",
    "battle.net helper.exe",
    // EA app / Origin
    "eadesktop.exe",
    "eacefsubprocess.exe",
    "ealauncher.exe",
    "origin.exe",
    "originwebhelperservice.exe",
    // Epic
    "epicgameslauncher.exe",
    "epicwebhelper.exe",
    // Riot
    "riotclientservices.exe",
    "riotclientux.exe",
    "riotclientuxrender.exe",
    "riot client.exe",
    "riotclientcrashhandler.exe",
    // Ubisoft
    "ubisoftconnect.exe",
    "upc.exe",
    "uplaywebcore.exe",
    "ubisoftgamelauncher.exe",
    // GOG Galaxy
    "galaxyclient.exe",
    "galaxyclient helper.exe",
    // Easy Anti-Cheat's launcher splash
    "easyanticheat.exe",
    "easyanticheat_eos.exe",
    "start_protected_game.exe",
];

/// File name of `exe_path`, lower case (`C:\Steam\steam.exe` → `steam.exe`).
pub fn image_name(exe_path: &str) -> String {
    exe_path
        .rsplit(['\\', '/'])
        .next()
        .unwrap_or_default()
        .trim()
        .to_ascii_lowercase()
}

/// Image-name fragments (lower case) of a launcher whose programs all carry its name (D-126): the iCCup Launcher, its
/// anti-hack and updater (`iCCup Launcher.exe`, …), wherever they are installed and whoever started them.
pub const LAUNCHER_HELPER_FRAGMENTS: &[&str] = &["iccup"];

/// A launcher's client or helper ([`LAUNCHER_HELPERS`], [`LAUNCHER_HELPER_FRAGMENTS`]).
pub fn is_launcher_helper(exe_path: &str) -> bool {
    let name = image_name(exe_path);
    !name.is_empty()
        && (LAUNCHER_HELPERS.contains(&name.as_str())
            || LAUNCHER_HELPER_FRAGMENTS.iter().any(|f| name.contains(f)))
}

/// The game's processes as far as the focus is concerned (see the module docs).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct GameProcesses {
    /// The reported pid and the processes it started.
    pub family: HashSet<u32>,
    /// The game's own folder (normalized, `window_guard::own_folder`), when it has one.
    pub folder: Option<String>,
}

impl GameProcesses {
    /// `pid` (image `exe_path`, empty when unknown) belongs to the game itself: its family or its folder.
    pub fn is_game(&self, pid: u32, exe_path: &str) -> bool {
        pid != 0
            && (self.family.contains(&pid)
                || self.folder.as_deref().is_some_and(|dir| {
                    !exe_path.is_empty()
                        && normalize_path(exe_path)
                            .strip_prefix(dir)
                            .is_some_and(|rest| rest.starts_with('\\'))
                }))
    }

    /// The game or a launcher helper: the foreground there is "still in the game".
    pub fn is_game_side(&self, pid: u32, exe_path: &str) -> bool {
        self.is_game(pid, exe_path) || (pid != 0 && is_launcher_helper(exe_path))
    }
}

/// The foreground window as the kiosk saw it.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Foreground {
    pub hwnd: isize,
    /// 0 when there is no foreground window, it is gone already, or its owner could not be read.
    pub pid: u32,
    /// Full image path of `pid`; empty when it cannot be read.
    pub exe_path: String,
    pub class: String,
    pub title: String,
    pub minimized: bool,
}

/// Who owns the foreground.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Owner {
    /// The Shell's main window.
    Shell,
    /// Another window of the Shell's process (the overlay: HUD, lock, switcher, toast).
    ShellPanel,
    /// A process of the game ([`GameProcesses::is_game`]).
    Game,
    /// A launcher's client or helper ([`LAUNCHER_HELPERS`]).
    Helper,
    /// No window, a window already destroyed, or one whose process could not be read (pid 0).
    Nobody,
    /// Windows' own UI: the taskbar, the desktop, the touch keyboard, Explorer.
    System,
    /// Another program: the player went there.
    Other,
}

impl Owner {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Shell => "shell",
            Self::ShellPanel => "shell panel",
            Self::Game => "game",
            Self::Helper => "launcher helper",
            Self::Nobody => "nobody",
            Self::System => "system",
            Self::Other => "other program",
        }
    }

    /// The game or one of its helpers.
    pub const fn is_game_side(self) -> bool {
        matches!(self, Self::Game | Self::Helper)
    }
}

/// Who owns `fg`; `own_pid` and `shell_hwnd` are the Shell's process and main window.
pub fn classify(fg: &Foreground, own_pid: u32, shell_hwnd: isize, game: &GameProcesses) -> Owner {
    if fg.hwnd == 0 || fg.pid == 0 {
        return Owner::Nobody;
    }
    if fg.pid == own_pid {
        return if fg.hwnd == shell_hwnd {
            Owner::Shell
        } else {
            Owner::ShellPanel
        };
    }
    if game.is_game(fg.pid, &fg.exe_path) {
        return Owner::Game;
    }
    if is_launcher_helper(&fg.exe_path) {
        return Owner::Helper;
    }
    let system_class = SKIP_CLASSES
        .iter()
        .any(|c| c.eq_ignore_ascii_case(&fg.class));
    if system_class || (!fg.exe_path.is_empty() && is_hidden_exe(&fg.exe_path)) {
        return Owner::System;
    }
    Owner::Other
}

/// `title` cut to [`TITLE_LOG_CHARS`] characters for the log.
pub fn log_title(title: &str) -> String {
    let title = title.trim();
    match title.char_indices().nth(TITLE_LOG_CHARS) {
        Some((at, _)) => format!("{}…", &title[..at]),
        None => title.to_owned(),
    }
}

/// What the input looked like the moment the Shell's window got the foreground.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Evidence {
    /// A mouse button is held down.
    pub button_down: bool,
    /// The cursor is over a window of the Shell's process (the root of the window under it).
    pub cursor_on_shell: bool,
    /// Alt is held down (Windows' own Alt+Tab).
    pub alt_down: bool,
}

impl Evidence {
    /// The player clicked the Shell's window: the activating button is still down, over the Shell.
    pub const fn click_on_shell(self) -> bool {
        self.button_down && self.cursor_on_shell
    }
}

/// How the player came to the Shell.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Came {
    /// Alt+Tab to the Shell (the kiosk's switcher), the HUD's "back".
    Choice,
    /// A click on the Shell's window.
    Click,
    /// Alt held: Windows' own switcher.
    AltTab,
    /// The player minimized the game's (or a helper's) window ([`FocusPolicy::left_by_minimize`]).
    Minimize,
}

impl Came {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Choice => "choice",
            Self::Click => "click",
            Self::AltTab => "alt+tab",
            Self::Minimize => "minimize",
        }
    }
}

/// The budget's answer to an automatic bring-to-front.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Gate {
    Go,
    /// Within [`PLAYER_BACKOFF`] of the player's choice.
    Backoff,
    /// [`AUTO_FRONT_MAX`] attempts in the last [`AUTO_FRONT_WINDOW`]; `first`: the first refusal since the budget ran
    /// out (worth one line in the log).
    Limited {
        first: bool,
    },
    /// The watch saw a nobody's foreground for the first time: it looks again before acting.
    Wait,
}

/// What the kiosk does about a foreground change during the game.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Action {
    /// Nothing: the lock, a Shell panel (HUD, switcher) or the watch's own switch owns the foreground (`why`).
    Hold(&'static str),
    /// The player came to the Shell: it stays in front.
    PlayerCame(Came),
    /// The Shell got the foreground by itself: the game's window goes back in front.
    Reclaim,
    /// It would be reclaimed, but the budget says no.
    Throttled(Gate),
    /// The game or a helper owns the foreground: still in the game.
    InGame,
    /// Nobody's or Windows' own: never the player coming to the Shell; the watch looks again.
    Wait,
    /// Another program: the player went there; nothing is pulled forward.
    Elsewhere,
}

/// The budget of automatic bring-to-front attempts.
#[derive(Clone, Debug, Default)]
pub struct AutoFront {
    recent: VecDeque<Instant>,
    backoff_until: Option<Instant>,
    limited: bool,
}

impl AutoFront {
    /// Asks for one attempt at `now`; counted when the answer is [`Gate::Go`].
    pub fn gate(&mut self, now: Instant) -> Gate {
        if self.backoff_until.is_some_and(|until| now < until) {
            return Gate::Backoff;
        }
        while self
            .recent
            .front()
            .is_some_and(|&at| now.saturating_duration_since(at) >= AUTO_FRONT_WINDOW)
        {
            self.recent.pop_front();
        }
        if self.recent.len() >= AUTO_FRONT_MAX {
            let first = !std::mem::replace(&mut self.limited, true);
            return Gate::Limited { first };
        }
        self.limited = false;
        self.recent.push_back(now);
        Gate::Go
    }

    /// The player acted (chose the Shell): no attempt for [`PLAYER_BACKOFF`].
    pub fn player_acted(&mut self, now: Instant) {
        self.backoff_until = Some(now + PLAYER_BACKOFF);
    }
}

/// The focus state of one running game (see the module docs). Owned by `front::GameFront`.
#[derive(Clone, Debug, Default)]
pub struct FocusPolicy {
    /// End of the settle period (D-120).
    settle_until: Option<Instant>,
    /// When the player went to the Shell on purpose; cleared once the game is in front again.
    chose_shell: Option<Instant>,
    auto: AutoFront,
    /// The watch's previous look saw a nobody's foreground.
    nobody_seen: bool,
    /// Windows the player minimized (or that minimized themselves outside D-120's exception): never brought back
    /// automatically until they are in front again.
    player_minimized: HashSet<isize>,
}

/// A window an automatic bring-to-front might raise.
#[derive(Clone, Copy, Debug)]
pub struct Candidate<'a> {
    pub hwnd: isize,
    pub pid: u32,
    /// Image path; empty when unknown.
    pub exe_path: &'a str,
    /// `IsIconic`.
    pub minimized: bool,
    /// `WS_EX_TOPMOST`: an exclusive-fullscreen Direct3D game's window.
    pub topmost: bool,
}

/// Why a window may be raised automatically ([`FocusPolicy::may_raise`]).
pub const RAISE_SHOWN: &str = "shown";
/// D-120: an exclusive-fullscreen game minimized by the display-mode change while it settles.
pub const RAISE_MODE_SWITCH: &str =
    "exclusive-fullscreen game minimized by a display-mode change while settling";
/// Why not: a launcher's client that the player did not launch.
pub const SKIP_LAUNCHER: &str = "launcher client";
/// Why not: the player minimized it.
pub const SKIP_PLAYER_MINIMIZED: &str = "minimized by the player";
/// Why not: it is minimized.
pub const SKIP_MINIMIZED: &str = "minimized";

/// The tile the player launched is a launcher: the reported process's image (`path`, or the `snapshot` name when the
/// Shell cannot open the process — an elevated or LocalSystem launcher) is a launcher's ([`is_launcher_helper`]).
pub fn is_launcher_tile(path: Option<&str>, snapshot: Option<&str>) -> bool {
    path.filter(|p| !p.trim().is_empty())
        .or(snapshot)
        .is_some_and(is_launcher_helper)
}

/// Whether a launcher's client window of `window_pid` counts as the game (the `launcher_tile` argument of
/// [`FocusPolicy::may_raise`]): when the tile is a launcher, and always for the process the Agent reported
/// (`reported_pid`) — the iCCup Launcher a «DotA (iCCup)» tile starts is the game until it hands over to `war3.exe`.
pub fn counts_as_game(window_pid: u32, reported_pid: u32, launcher_tile: bool) -> bool {
    launcher_tile || (window_pid != 0 && window_pid == reported_pid)
}

/// Failed bring-to-fronts of an elevated window before the Shell steps back ([`should_step_back`]).
pub const STEP_BACK_AFTER: u32 = 2;

/// Whether the Shell minimizes its own main window so the game's window it could not raise comes up (see the module
/// docs): `raised` — the last bring-to-front worked; `elevated` — the window's process runs above the Shell (elevated,
/// or LocalSystem / another account the Shell cannot open: UIPI may refuse the raise); `failures` so far; `chose_shell` — the player went to the Shell;
/// `already` — it stepped back for this game once.
pub fn should_step_back(
    raised: bool,
    elevated: bool,
    failures: u32,
    chose_shell: bool,
    already: bool,
) -> bool {
    !raised && elevated && failures >= STEP_BACK_AFTER && !chose_shell && !already
}

/// `exe_path` is a launcher's client and the game the player launched is not a launcher (`launcher_tile`: the
/// process the Agent reported is one): never raised automatically.
pub fn is_foreign_launcher(exe_path: &str, launcher_tile: bool) -> bool {
    !launcher_tile && is_launcher_helper(exe_path)
}

impl FocusPolicy {
    /// A new game, or none: everything forgotten.
    pub fn reset(&mut self) {
        *self = Self::default();
    }

    /// (Re)starts the settle period of `length`.
    pub fn settle(&mut self, now: Instant, length: Duration) {
        self.settle_until = Some(now + length);
    }

    pub fn is_settling(&self, now: Instant) -> bool {
        self.settle_until.is_some_and(|until| now < until)
    }

    /// Alt+Tab to the Shell, the HUD's "back": the Shell stays in front, and nothing is brought forward for a while.
    pub fn player_chose_shell(&mut self, now: Instant) {
        self.chose_shell = Some(now);
        self.auto.player_acted(now);
    }

    /// How long ago the player chose the Shell (`None`: not since the game was last in front).
    pub fn chose_shell_ago(&self, now: Instant) -> Option<Duration> {
        self.chose_shell.map(|at| now.saturating_duration_since(at))
    }

    pub fn has_player_choice(&self) -> bool {
        self.chose_shell.is_some()
    }

    /// The game (or a helper) owns the foreground again: the player's choice is forgotten.
    pub fn game_in_front(&mut self) {
        self.chose_shell = None;
        self.nobody_seen = false;
    }

    /// `hwnd` of the game or a helper is in front, not minimized: whatever minimized it, the player brought it back.
    pub fn window_in_front(&mut self, hwnd: isize) {
        self.player_minimized.remove(&hwnd);
        self.game_in_front();
    }

    /// The window of the game or a helper that last had the foreground (`hwnd`, `topmost`) is iconic now. `true`:
    /// the player left it (minimized it; the Shell or nobody got the foreground because of it) — the Shell keeps the
    /// foreground as after the player's choice, and `hwnd` is never brought back automatically until it is in front
    /// again. `false`: D-120's exception — a topmost (exclusive-fullscreen) window while the game settles, minimized by
    /// the display-mode change.
    pub fn left_by_minimize(&mut self, now: Instant, hwnd: isize, topmost: bool) -> bool {
        if topmost && self.is_settling(now) && !self.player_minimized.contains(&hwnd) {
            return false;
        }
        self.player_minimized.insert(hwnd);
        self.player_chose_shell(now);
        true
    }

    /// The player minimized `hwnd` ([`left_by_minimize`](Self::left_by_minimize)) and it was not in front since.
    pub fn is_player_minimized(&self, hwnd: isize) -> bool {
        self.player_minimized.contains(&hwnd)
    }

    /// Whether an automatic bring-to-front may raise `window` (`launcher_tile`: the process the Agent reported is a
    /// launcher, [`is_foreign_launcher`]): `Ok(why)` or
    /// `Err(why not)`. Never a launcher's client the player did not launch, never a window the player minimized, never
    /// an iconic window — except D-120's: a topmost window of the game within the settle period.
    pub fn may_raise(
        &self,
        now: Instant,
        window: &Candidate<'_>,
        launcher_tile: bool,
    ) -> Result<&'static str, &'static str> {
        if is_foreign_launcher(window.exe_path, launcher_tile) {
            return Err(SKIP_LAUNCHER);
        }
        if self.player_minimized.contains(&window.hwnd) {
            return Err(SKIP_PLAYER_MINIMIZED);
        }
        if !window.minimized {
            return Ok(RAISE_SHOWN);
        }
        if window.topmost && self.is_settling(now) {
            Ok(RAISE_MODE_SWITCH)
        } else {
            Err(SKIP_MINIMIZED)
        }
    }

    /// The foreground changed to `owner` during the game; `evidence` is the input at that moment (it matters only
    /// for the Shell's window), `held` what keeps the Shell in front regardless (the lock, a panel, the watch's own
    /// switch).
    pub fn foreground(
        &mut self,
        now: Instant,
        owner: Owner,
        evidence: Evidence,
        held: Option<&'static str>,
    ) -> Action {
        match owner {
            Owner::Shell => self.shell_focused(now, evidence, held),
            Owner::ShellPanel => Action::Hold("shell panel"),
            Owner::Game | Owner::Helper => {
                self.game_in_front();
                Action::InGame
            }
            Owner::Nobody | Owner::System => Action::Wait,
            Owner::Other => Action::Elsewhere,
        }
    }

    /// The Shell's main window got the foreground during the game.
    pub fn shell_focused(
        &mut self,
        now: Instant,
        evidence: Evidence,
        held: Option<&'static str>,
    ) -> Action {
        self.shell_focused_after(now, evidence, held, None)
    }

    /// [`shell_focused`](Self::shell_focused), `left`: the window of the game or a helper that last had the
    /// foreground, iconic now (`hwnd`, `topmost`) — the player minimized it ([`left_by_minimize`](Self::left_by_minimize)).
    pub fn shell_focused_after(
        &mut self,
        now: Instant,
        evidence: Evidence,
        held: Option<&'static str>,
        left: Option<(isize, bool)>,
    ) -> Action {
        let minimized =
            left.is_some_and(|(hwnd, topmost)| self.left_by_minimize(now, hwnd, topmost));
        if let Some(why) = held {
            return Action::Hold(why);
        }
        if minimized {
            return Action::PlayerCame(Came::Minimize);
        }
        if self.has_player_choice() {
            return Action::PlayerCame(Came::Choice);
        }
        if !self.is_settling(now) {
            let came = if evidence.click_on_shell() {
                Some(Came::Click)
            } else if evidence.alt_down {
                Some(Came::AltTab)
            } else {
                None
            };
            if let Some(came) = came {
                self.player_chose_shell(now);
                return Action::PlayerCame(came);
            }
        }
        match self.auto.gate(now) {
            Gate::Go => Action::Reclaim,
            gate => Action::Throttled(gate),
        }
    }

    /// The watch wants to put the game in front; `nobody`: the foreground it saw is nobody's.
    pub fn watch_attempt(&mut self, now: Instant, nobody: bool) -> Gate {
        if nobody && !std::mem::replace(&mut self.nobody_seen, true) {
            return Gate::Wait;
        }
        self.nobody_seen = nobody;
        self.auto.gate(now)
    }

    /// The watch saw something other than a nobody's foreground.
    pub fn watch_saw_someone(&mut self) {
        self.nobody_seen = false;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const OWN: u32 = 4100;
    const SHELL: isize = 0x10;
    const OVERLAY: isize = 0x11;
    const STEAM: u32 = 6000;
    const STEAMWEBHELPER: u32 = 8952;
    const GENERALS: u32 = 7000;
    const GENTOOL_UPDATER: u32 = 7100;
    const DISCORD: u32 = 9000;

    fn fg(hwnd: isize, pid: u32, exe: &str, class: &str) -> Foreground {
        Foreground {
            hwnd,
            pid,
            exe_path: exe.into(),
            class: class.into(),
            title: String::new(),
            minimized: false,
        }
    }

    fn shell() -> Foreground {
        fg(
            SHELL,
            OWN,
            r"C:\Program Files\ClubShell\Shell\clubshell-shell.exe",
            "Tauri Window",
        )
    }

    fn steam_game() -> GameProcesses {
        // `G:\Steam\steam.exe` launched as the game; steamwebhelper.exe is its child.
        GameProcesses {
            family: HashSet::from([STEAM, STEAMWEBHELPER]),
            folder: Some(r"g:\steam".into()),
        }
    }

    fn generals_game() -> GameProcesses {
        GameProcesses {
            family: HashSet::from([GENERALS]),
            folder: Some(r"h:\games\c&c\zero hour".into()),
        }
    }

    fn steamwebhelper() -> Foreground {
        fg(
            0x200,
            STEAMWEBHELPER,
            r"G:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe",
            "SDL_app",
        )
    }

    fn no_input() -> Evidence {
        Evidence::default()
    }

    fn click_on_shell() -> Evidence {
        Evidence {
            button_down: true,
            cursor_on_shell: true,
            alt_down: false,
        }
    }

    /// Runs `events` (foreground, input at that moment) through `policy`, one every `gap`, from `start`.
    fn run(
        policy: &mut FocusPolicy,
        game: &GameProcesses,
        start: Instant,
        gap: Duration,
        events: &[(Foreground, Evidence)],
    ) -> Vec<Action> {
        events
            .iter()
            .enumerate()
            .map(|(i, (window, evidence))| {
                let owner = classify(window, OWN, SHELL, game);
                policy.foreground(start + gap * i as u32, owner, *evidence, None)
            })
            .collect()
    }

    #[test]
    fn classify_names_every_owner() {
        let steam = steam_game();
        assert_eq!(classify(&shell(), OWN, SHELL, &steam), Owner::Shell);
        let overlay = Foreground {
            hwnd: OVERLAY,
            ..shell()
        };
        assert_eq!(classify(&overlay, OWN, SHELL, &steam), Owner::ShellPanel);
        assert_eq!(classify(&steamwebhelper(), OWN, SHELL, &steam), Owner::Game);
        // pid 0: no window, one already destroyed, or its owner unreadable — never the Shell.
        assert_eq!(
            classify(&Foreground::default(), OWN, SHELL, &steam),
            Owner::Nobody
        );
        assert_eq!(
            classify(&fg(0x300, 0, "", "Chrome_WidgetWin_1"), OWN, SHELL, &steam),
            Owner::Nobody
        );
        assert_eq!(
            classify(
                &fg(0x400, 3000, r"C:\Windows\explorer.exe", "Shell_TrayWnd"),
                OWN,
                SHELL,
                &steam
            ),
            Owner::System
        );
        assert_eq!(
            classify(
                &fg(0x401, 3001, "", "Windows.UI.Core.CoreWindow"),
                OWN,
                SHELL,
                &steam
            ),
            Owner::System
        );
        let discord = fg(
            0x500,
            DISCORD,
            r"C:\Users\kiosk\AppData\Local\Discord\app-1.0\Discord.exe",
            "Chrome_WidgetWin_1",
        );
        assert_eq!(classify(&discord, OWN, SHELL, &steam), Owner::Other);
        // A Steam game with Steam already running: steamwebhelper.exe is no child of the game, still a helper.
        let cs2 = GameProcesses {
            family: HashSet::from([1234]),
            folder: Some(r"d:\games\cs2".into()),
        };
        assert_eq!(classify(&steamwebhelper(), OWN, SHELL, &cs2), Owner::Helper);
        assert!(Owner::Helper.is_game_side() && !Owner::Nobody.is_game_side());
    }

    #[test]
    fn the_games_folder_and_the_known_helpers_are_the_game() {
        let generals = generals_game();
        // GenToolUpdater.exe started by GenTool's d3d8.dll, not reported by the Agent: in the game's folder.
        assert!(generals.is_game(
            GENTOOL_UPDATER,
            r"H:\Games\C&C\Zero Hour\GenToolUpdater.exe"
        ));
        // ... and a known helper anywhere else.
        assert!(generals.is_game_side(GENTOOL_UPDATER, r"C:\Temp\GenToolUpdater.exe"));
        assert!(!generals.is_game(GENTOOL_UPDATER, r"C:\Temp\GenToolUpdater.exe"));
        // A sibling folder sharing the prefix is not the game's.
        assert!(!generals.is_game(42, r"H:\Games\C&C\Zero Hour Maps\tool.exe"));
        assert!(!generals.is_game(0, r"H:\Games\C&C\Zero Hour\generals.exe"));
        for helper in [
            r"C:\Program Files (x86)\Battle.net\Battle.net.exe",
            r"C:\Program Files\Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe",
            r"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicWebHelper.exe",
            r"C:\Riot Games\Riot Client\UX\RiotClientUxRender.exe",
            r"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher\upc.exe",
        ] {
            assert!(is_launcher_helper(helper), "{helper}");
        }
        assert!(!is_launcher_helper(r"C:\Windows\notepad.exe"));
        // D-126: the iCCup Launcher and its helpers, wherever they are.
        assert!(is_launcher_helper(r"G:\Warcraft III\iCCup Launcher.exe"));
        assert!(is_launcher_helper(
            r"C:\ProgramData\iCCup\iccup_antihack.exe"
        ));
        assert!(!is_launcher_helper(r"G:\Warcraft III\war3.exe"));
        assert!(!is_launcher_helper(""));
        assert_eq!(image_name(r"G:\Steam\Steam.EXE"), "steam.exe");
    }

    #[test]
    fn the_steam_loop_from_the_field_report_puts_steam_back_and_never_calls_it_the_player() {
        // PC-12, 1.0.33: steamwebhelper.exe takes the foreground, 0.1–2 s later the Shell's window has it with the
        // mouse moving (input_ms 0–16), and 1.0.33 called that "the player came to the shell". No button on the
        // Shell, no Alt: the Shell gives Steam the foreground back.
        let game = steam_game();
        let mut policy = FocusPolicy::default();
        let start = Instant::now();
        let mut events = Vec::new();
        for _ in 0..4 {
            events.push((steamwebhelper(), no_input()));
            events.push((shell(), no_input()));
        }
        let actions = run(
            &mut policy,
            &game,
            start,
            Duration::from_millis(500),
            &events,
        );
        assert_eq!(
            actions,
            [
                Action::InGame,
                Action::Reclaim,
                Action::InGame,
                Action::Reclaim,
                Action::InGame,
                Action::Reclaim,
                Action::InGame,
                Action::Reclaim,
            ]
        );
        assert!(!actions.iter().any(|a| matches!(a, Action::PlayerCame(_))));
    }

    #[test]
    fn a_ping_pong_is_rate_limited_and_resumes_later() {
        let game = steam_game();
        let mut policy = FocusPolicy::default();
        let start = Instant::now();
        let events: Vec<_> =
            std::iter::repeat([(steamwebhelper(), no_input()), (shell(), no_input())])
                .take(10)
                .flatten()
                .collect();
        let actions = run(
            &mut policy,
            &game,
            start,
            Duration::from_millis(250),
            &events,
        );
        let reclaims = actions.iter().filter(|a| **a == Action::Reclaim).count();
        assert_eq!(reclaims, AUTO_FRONT_MAX, "{actions:?}");
        let limited: Vec<_> = actions
            .iter()
            .filter_map(|a| match a {
                Action::Throttled(Gate::Limited { first }) => Some(*first),
                _ => None,
            })
            .collect();
        assert_eq!(
            limited,
            [true, false, false, false],
            "one log line when it runs out"
        );
        // A minute after the first attempt the budget is back.
        let later = start + AUTO_FRONT_WINDOW + Duration::from_secs(1);
        assert_eq!(
            policy.foreground(later, Owner::Shell, no_input(), None),
            Action::Reclaim
        );
    }

    #[test]
    fn generals_handing_over_to_gentool_is_still_the_game() {
        // generals.exe in front; its window goes (nobody's foreground, pid 0); GenToolUpdater.exe takes it; the
        // updater closes and Windows activates the Shell under it.
        let game = generals_game();
        let mut policy = FocusPolicy::default();
        let updater = fg(
            0x700,
            GENTOOL_UPDATER,
            r"H:\Games\C&C\Zero Hour\GenToolUpdater.exe",
            "#32770",
        );
        let actions = run(
            &mut policy,
            &game,
            Instant::now(),
            Duration::from_millis(300),
            &[
                (
                    fg(
                        0x600,
                        GENERALS,
                        r"H:\Games\C&C\Zero Hour\generals.exe",
                        "Generals",
                    ),
                    no_input(),
                ),
                (Foreground::default(), click_on_shell()),
                (updater, no_input()),
                (shell(), no_input()),
            ],
        );
        assert_eq!(
            actions,
            [
                Action::InGame,
                Action::Wait,
                Action::InGame,
                Action::Reclaim
            ]
        );
    }

    #[test]
    fn pid_zero_and_windows_own_ui_are_never_the_player() {
        let game = steam_game();
        let mut policy = FocusPolicy::default();
        let now = Instant::now();
        for window in [
            Foreground::default(),
            fg(0x300, 0, "", ""),
            fg(0x400, 3000, r"C:\Windows\explorer.exe", "Shell_TrayWnd"),
        ] {
            let owner = classify(&window, OWN, SHELL, &game);
            // Even a click and Alt held at that moment.
            let evidence = Evidence {
                button_down: true,
                cursor_on_shell: true,
                alt_down: true,
            };
            assert_eq!(policy.foreground(now, owner, evidence, None), Action::Wait);
        }
        assert!(!policy.has_player_choice());
    }

    #[test]
    fn the_shells_own_panels_and_the_lock_are_left_alone() {
        let game = steam_game();
        let mut policy = FocusPolicy::default();
        let now = Instant::now();
        let overlay = Foreground {
            hwnd: OVERLAY,
            ..shell()
        };
        assert_eq!(
            policy.foreground(now, classify(&overlay, OWN, SHELL, &game), no_input(), None),
            Action::Hold("shell panel")
        );
        for held in ["lock", "panel", "watch"] {
            assert_eq!(
                policy.foreground(now, Owner::Shell, no_input(), Some(held)),
                Action::Hold(held)
            );
        }
        // None of that used the budget.
        assert_eq!(policy.auto.recent.len(), 0);
    }

    #[test]
    fn a_real_alt_tab_or_click_to_the_shell_keeps_it_in_front() {
        let game = steam_game();
        let start = Instant::now();

        // The kiosk's switcher (or the HUD's "back"): explicit, also while the game settles.
        let mut policy = FocusPolicy::default();
        policy.settle(start, Duration::from_secs(20));
        policy.player_chose_shell(start);
        assert_eq!(
            policy.foreground(start, Owner::Shell, no_input(), None),
            Action::PlayerCame(Came::Choice)
        );
        // Still the player's choice a minute later (the game has not been in front since).
        let later = start + Duration::from_secs(60);
        assert_eq!(
            policy.foreground(later, Owner::Shell, no_input(), None),
            Action::PlayerCame(Came::Choice)
        );
        // The game is in front again: the choice is gone, a bare activation is reclaimed.
        assert_eq!(
            policy.foreground(
                later,
                classify(&steamwebhelper(), OWN, SHELL, &game),
                no_input(),
                None
            ),
            Action::InGame
        );
        assert_eq!(
            policy.foreground(later, Owner::Shell, no_input(), None),
            Action::Reclaim
        );

        // A click on the Shell's window (Steam's window does not cover the screen).
        let mut policy = FocusPolicy::default();
        assert_eq!(
            policy.foreground(start, Owner::Shell, click_on_shell(), None),
            Action::PlayerCame(Came::Click)
        );
        assert!(policy.has_player_choice(), "the watch leaves it alone too");
        // A button held over the game (the cursor is not on the Shell) is not a click on the Shell.
        let mut policy = FocusPolicy::default();
        let over_game = Evidence {
            button_down: true,
            cursor_on_shell: false,
            alt_down: false,
        };
        assert_eq!(
            policy.foreground(start, Owner::Shell, over_game, None),
            Action::Reclaim
        );
        // The cursor over the Shell with no button (a mouse moving over where the game was) neither.
        let hovering = Evidence {
            button_down: false,
            cursor_on_shell: true,
            alt_down: false,
        };
        assert_eq!(
            policy.foreground(start, Owner::Shell, hovering, None),
            Action::Reclaim
        );
        // Windows' own Alt+Tab (the kiosk's switcher off): Alt held.
        let mut policy = FocusPolicy::default();
        let alt = Evidence {
            alt_down: true,
            ..Evidence::default()
        };
        assert_eq!(
            policy.foreground(start, Owner::Shell, alt, None),
            Action::PlayerCame(Came::AltTab)
        );
        // While the game settles a click does not count (D-120): only the explicit choice does.
        let mut policy = FocusPolicy::default();
        policy.settle(start, Duration::from_secs(20));
        assert_eq!(
            policy.foreground(start, Owner::Shell, click_on_shell(), None),
            Action::Reclaim
        );
    }

    #[test]
    fn the_watch_waits_out_a_nobody_foreground_and_backs_off_after_the_player() {
        let start = Instant::now();
        let mut policy = FocusPolicy::default();
        // A launcher handing over passes through nobody's foreground: the first look only waits.
        assert_eq!(policy.watch_attempt(start, true), Gate::Wait);
        assert_eq!(policy.watch_attempt(start, true), Gate::Go);
        // Someone in between starts it over.
        policy.watch_saw_someone();
        assert_eq!(policy.watch_attempt(start, true), Gate::Wait);
        // The Shell's own foreground needs no second look.
        assert_eq!(policy.watch_attempt(start, false), Gate::Go);
        // The player chose the Shell: no attempt within the backoff, then the budget again.
        policy.player_chose_shell(start);
        assert_eq!(
            policy.watch_attempt(start + Duration::from_secs(1), false),
            Gate::Backoff
        );
        assert_eq!(
            policy.watch_attempt(start + PLAYER_BACKOFF, false),
            Gate::Go
        );
        assert_eq!(
            policy.chose_shell_ago(start + PLAYER_BACKOFF),
            Some(PLAYER_BACKOFF)
        );
    }

    #[test]
    fn settle_and_reset() {
        let now = Instant::now();
        let mut policy = FocusPolicy::default();
        assert!(!policy.is_settling(now));
        policy.settle(now, Duration::from_secs(20));
        assert!(policy.is_settling(now + Duration::from_secs(19)));
        assert!(!policy.is_settling(now + Duration::from_secs(20)));
        policy.player_chose_shell(now);
        policy.reset();
        assert!(!policy.is_settling(now) && !policy.has_player_choice());
    }

    const STEAM_MAIN: isize = 0x200;
    const WAR3_WINDOW: isize = 0x300;

    fn candidate(
        hwnd: isize,
        pid: u32,
        exe: &str,
        minimized: bool,
        topmost: bool,
    ) -> Candidate<'_> {
        Candidate {
            hwnd,
            pid,
            exe_path: exe,
            minimized,
            topmost,
        }
    }

    #[test]
    fn steam_minimized_by_the_player_is_never_restored() {
        // 1.0.34-beta.2 on the test PC: the player minimizes Steam (a "Steam" tile), Windows activates the Shell's
        // window, no button on the Shell, no Alt — 1.0.34 called that "the shell got the foreground without the
        // player" and restored Steam at once.
        let exe = r"G:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe";
        let start = Instant::now();
        for settling in [false, true] {
            let mut policy = FocusPolicy::default();
            if settling {
                policy.settle(start, Duration::from_secs(20));
            }
            policy.window_in_front(STEAM_MAIN);
            let now = start + Duration::from_secs(3);
            assert_eq!(
                policy.shell_focused_after(now, no_input(), None, Some((STEAM_MAIN, false))),
                Action::PlayerCame(Came::Minimize)
            );
            let steam = candidate(STEAM_MAIN, STEAMWEBHELPER, exe, true, false);
            assert_eq!(
                policy.may_raise(now, &steam, true),
                Err(SKIP_PLAYER_MINIMIZED)
            );
            // The Shell's next focus events: the player's choice stands, nothing is reclaimed.
            assert_eq!(
                policy.shell_focused(now + Duration::from_secs(30), no_input(), None),
                Action::PlayerCame(Came::Choice)
            );
            // A Steam popup taking the foreground meanwhile forgets the choice, never the minimize.
            policy.game_in_front();
            assert_eq!(
                policy.may_raise(now + Duration::from_secs(60), &steam, true),
                Err(SKIP_PLAYER_MINIMIZED)
            );
            // The player brings Steam back (the dock, Alt+Tab): it is the game again.
            policy.window_in_front(STEAM_MAIN);
            let shown = candidate(STEAM_MAIN, STEAMWEBHELPER, exe, false, false);
            assert_eq!(policy.may_raise(now, &shown, true), Ok(RAISE_SHOWN));
        }
        // Any other iconic window (one that minimized itself, never seen in front) is not restored either.
        let policy = FocusPolicy::default();
        let other = candidate(0x201, STEAM, r"G:\Steam\steam.exe", true, false);
        assert_eq!(policy.may_raise(start, &other, true), Err(SKIP_MINIMIZED));
    }

    #[test]
    fn steam_losing_the_foreground_to_its_cef_popup_is_still_given_it_back() {
        // D-123: steamwebhelper's popup takes the foreground and closes; the Shell's window gets it with no input. The
        // popup is gone (not iconic), Steam's main window is shown: the Shell gives Steam the foreground back.
        let game = steam_game();
        let mut policy = FocusPolicy::default();
        let start = Instant::now();
        let popup = fg(
            0x210,
            STEAMWEBHELPER,
            r"G:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe",
            "SDL_app",
        );
        let owner = classify(&popup, OWN, SHELL, &game);
        assert_eq!(
            policy.foreground(start, owner, no_input(), None),
            Action::InGame
        );
        policy.window_in_front(popup.hwnd);
        assert_eq!(
            policy.shell_focused_after(start + Duration::from_millis(300), no_input(), None, None),
            Action::Reclaim
        );
        let steam = candidate(
            STEAM_MAIN,
            STEAMWEBHELPER,
            r"G:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe",
            false,
            false,
        );
        assert_eq!(policy.may_raise(start, &steam, true), Ok(RAISE_SHOWN));
    }

    #[test]
    fn warcraft_minimized_by_the_display_mode_change_at_launch_is_recovered() {
        // D-120: war3.exe goes to exclusive fullscreen (its window topmost), the display mode changes, Windows
        // minimizes it and activates the Shell — within the settle period that is not the player leaving.
        let war3 = r"G:\Warcraft III\war3.exe";
        let start = Instant::now();
        let mut policy = FocusPolicy::default();
        policy.settle(start, Duration::from_secs(20));
        policy.window_in_front(WAR3_WINDOW);
        let now = start + Duration::from_secs(2);
        assert_eq!(
            policy.shell_focused_after(now, no_input(), None, Some((WAR3_WINDOW, true))),
            Action::Reclaim
        );
        let window = candidate(WAR3_WINDOW, GENERALS, war3, true, true);
        assert_eq!(policy.may_raise(now, &window, false), Ok(RAISE_MODE_SWITCH));
        // After the settle period an iconic game is the player's minimize.
        let later = start + Duration::from_secs(21);
        assert_eq!(policy.may_raise(later, &window, false), Err(SKIP_MINIMIZED));
        assert!(policy.left_by_minimize(later, WAR3_WINDOW, true));
        assert_eq!(
            policy.may_raise(later, &window, false),
            Err(SKIP_PLAYER_MINIMIZED)
        );
        // A windowed (not topmost) game minimized while settling is the player's too.
        let mut policy = FocusPolicy::default();
        policy.settle(start, Duration::from_secs(20));
        let windowed = candidate(0x301, GENERALS, war3, true, false);
        assert_eq!(policy.may_raise(now, &windowed, false), Err(SKIP_MINIMIZED));
        assert!(policy.left_by_minimize(now, 0x301, false));
    }

    #[test]
    fn a_launchers_client_is_never_raised_automatically() {
        let start = Instant::now();
        let mut policy = FocusPolicy::default();
        policy.settle(start, Duration::from_secs(20));
        for exe in [
            r"G:\Steam\steam.exe",
            r"G:\Steam\bin\cef\cef.win7x64\steamwebhelper.exe",
            r"C:\Program Files (x86)\Battle.net\Battle.net.exe",
            r"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe",
            r"C:\Program Files\Electronic Arts\EA Desktop\EA Desktop\EADesktop.exe",
            r"C:\Riot Games\Riot Client\RiotClientServices.exe",
            r"G:\Warcraft III\iCCup Launcher.exe",
        ] {
            for (minimized, topmost) in [(false, false), (true, true)] {
                let window = candidate(0x400, 4242, exe, minimized, topmost);
                assert_eq!(
                    policy.may_raise(start, &window, false),
                    Err(SKIP_LAUNCHER),
                    "{exe}"
                );
            }
            assert!(is_foreign_launcher(exe, false) && !is_foreign_launcher(exe, true));
        }
        // The game itself (CS2 launched through Steam) is.
        let cs2 = candidate(
            0x401,
            1234,
            r"D:\Games\cs2\game\bin\win64\cs2.exe",
            false,
            false,
        );
        assert_eq!(policy.may_raise(start, &cs2, false), Ok(RAISE_SHOWN));
    }

    #[test]
    fn an_iccup_tiles_launcher_window_is_raised_at_launch() {
        // «DotA (iCCup)»: the tile's exe is `iCCup Launcher.exe`, the Agent reports it; the player must click «Play».
        const ICCUP: u32 = 5150;
        let exe = r"G:\Warcraft III\iCCup Launcher.exe";
        let start = Instant::now();
        let mut policy = FocusPolicy::default();
        policy.settle(start, Duration::from_secs(20));
        let window = candidate(0x500, ICCUP, exe, false, false);
        // Elevated / LocalSystem: the Shell cannot open it, the snapshot name tells the tile a launcher.
        assert!(is_launcher_tile(None, Some("iCCup Launcher.exe")));
        assert!(is_launcher_tile(Some(exe), None));
        assert!(!is_launcher_tile(None, None));
        assert!(!is_launcher_tile(Some(r"D:\Games\cs2\cs2.exe"), None));
        // Even when the tile was not recognised, the reported process's own window is the game.
        for tile in [false, true] {
            let as_game = counts_as_game(ICCUP, ICCUP, tile);
            assert!(as_game);
            assert_eq!(policy.may_raise(start, &window, as_game), Ok(RAISE_SHOWN));
        }
        // Its anti-hack in another process: the game when the tile is a launcher.
        let helper = candidate(
            0x501,
            5151,
            r"G:\Warcraft III\iCCup AntiHack.exe",
            false,
            false,
        );
        assert_eq!(
            policy.may_raise(start, &helper, counts_as_game(5151, ICCUP, true)),
            Ok(RAISE_SHOWN)
        );
        // Minimized by the player: still never restored.
        assert!(policy.left_by_minimize(start, 0x500, false));
        let iconic = candidate(0x500, ICCUP, exe, true, false);
        assert_eq!(
            policy.may_raise(start, &iconic, counts_as_game(ICCUP, ICCUP, true)),
            Err(SKIP_PLAYER_MINIMIZED)
        );
        let other_iconic = candidate(0x502, ICCUP, exe, true, false);
        assert_eq!(
            policy.may_raise(start + Duration::from_secs(30), &other_iconic, true),
            Err(SKIP_MINIMIZED)
        );
    }

    #[test]
    fn steam_is_not_raised_for_a_steam_game_tile() {
        // A CS2 tile: the Agent reports cs2.exe (1234); Steam's client is another process, never raised.
        let start = Instant::now();
        let policy = FocusPolicy::default();
        let steam = candidate(STEAM_MAIN, 77, r"G:\Steam\steam.exe", false, false);
        let tile = is_launcher_tile(Some(r"D:\Games\cs2\game\bin\win64\cs2.exe"), None);
        assert!(!tile);
        let as_game = counts_as_game(77, 1234, tile);
        assert!(!as_game);
        assert_eq!(policy.may_raise(start, &steam, as_game), Err(SKIP_LAUNCHER));
    }

    #[test]
    fn the_shell_steps_back_for_an_elevated_window_it_cannot_raise() {
        // Elevated (or LocalSystem), failed twice: the Shell minimizes itself, once.
        assert!(!should_step_back(false, true, 1, false, false));
        assert!(should_step_back(false, true, STEP_BACK_AFTER, false, false));
        assert!(!should_step_back(
            false,
            true,
            STEP_BACK_AFTER + 3,
            false,
            true
        ));
        // Raised, or a process not above the Shell (no UIPI): never.
        assert!(!should_step_back(true, true, 5, false, false));
        assert!(!should_step_back(false, false, 5, false, false));
        // The player chose the Shell: it stays.
        assert!(!should_step_back(false, true, 5, true, false));
    }

    #[test]
    fn titles_are_cut_for_the_log() {
        assert_eq!(log_title("  Steam  "), "Steam");
        let long = "я".repeat(TITLE_LOG_CHARS + 5);
        let cut = log_title(&long);
        assert_eq!(cut.chars().count(), TITLE_LOG_CHARS + 1);
        assert!(cut.ends_with('…'));
        assert!(AUTO_FRONT_MAX >= 3 && AUTO_FRONT_WINDOW >= Duration::from_secs(30));
    }
}
