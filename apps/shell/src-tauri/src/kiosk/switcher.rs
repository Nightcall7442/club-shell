//! The kiosk's own Alt+Tab (D-113).
//!
//! Windows' switcher is never shown: it lists every window of the session (Explorer's, a stray console, Task
//! Manager's), and on a kiosk without Explorer the fallback one does not know the Shell is "home". Instead the single
//! keyboard hook swallows `Alt+Tab` and reports it ([`super::keyboard_hook::switch_key`]), and this module:
//! - on the first `Alt+Tab` lists the Shell and the programs the dock lists ([`switch_list`]: the same filter, so no
//!   Explorer, desktop, taskbar, Task Manager or other system window) in Z order, which is the order the player last
//!   used them, and selects the one after the window in front ([`SwitchState::begin`]);
//! - shows the list on the overlay window while Alt is held (a passive kind: never activated, so a game keeps the
//!   focus until the player lets go), each further `Tab` (`Shift+Tab`, `←`/`→`) moving the selection;
//! - on the Alt release puts the selected window in front: the Shell as the dock's "back to the Shell" does it, a
//!   program as the dock does it (hand-off, restored if minimized, `AllowSetForegroundWindow` + `AttachThreadInput`
//!   in [`super::open_windows::bring_to_front`]). A game in exclusive fullscreen minimizes itself when it loses the
//!   foreground, as with Windows' own Alt+Tab, and is restored when switched back to;
//! - `Esc` closes the list without switching.
//!
//! The Alt key itself passes through the hook (a program saw it go down and must see it go up), so a lone
//! Alt-release would open the menu bar of the program in front; a never-assigned virtual key ([`MASK_KEY`]) is
//! tapped when the switcher opens, as Windows' own switcher does with the Tab it sees.

use std::collections::HashSet;
use std::sync::Arc;
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::{json, Value};
use tauri::Manager;

use clubshell_winutil::window::{foreground_window, window_pid};

use super::keyboard_hook::HotkeyKind;
use super::open_windows::{self, is_program_window, WindowDescriptor};
use super::{Kiosk, OverlayKind};
use crate::state::AppState;

/// Unassigned virtual-key code tapped when the switcher opens (see the module docs).
pub const MASK_KEY: u32 = 0xE8;
/// A switch whose Alt release never came (a lost hook event) is started over after this long; the overlay hides then.
pub const SWITCH_STALE: Duration = Duration::from_secs(10);
/// How long the selected program gets to come to the front.
pub const SWITCH_FOCUS_TIMEOUT: Duration = Duration::from_secs(2);

/// One window the player can switch to.
#[derive(Serialize, Clone, Debug, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct SwitchEntry {
    #[serde(skip)]
    pub hwnd: isize,
    #[serde(skip)]
    pub pid: u32,
    /// Window title; empty for the Shell (the overlay names it).
    pub title: String,
    #[serde(skip)]
    pub exe_path: String,
    /// `data:image/png;base64,…` of the exe icon.
    pub icon: Option<String>,
    /// The Shell's own window: "home".
    pub shell: bool,
}

impl SwitchEntry {
    fn shell(hwnd: isize, pid: u32) -> Self {
        Self {
            hwnd,
            pid,
            title: String::new(),
            exe_path: String::new(),
            icon: None,
            shell: true,
        }
    }

    fn program(w: &WindowDescriptor) -> Self {
        Self {
            hwnd: w.hwnd,
            pid: w.pid,
            title: w.title.trim().to_owned(),
            exe_path: w.exe_path.clone(),
            icon: None,
            shell: false,
        }
    }
}

/// The Shell (`shell_hwnd`) and the programs among `windows` (Z order, front-most first) in that order, one entry per
/// program process (its front-most window), exactly the dock's set ([`is_program_window`]). The Shell is first when
/// its window is not in the list.
pub fn switch_list(
    windows: &[WindowDescriptor],
    own_pid: u32,
    shell_hwnd: isize,
) -> Vec<SwitchEntry> {
    let mut seen = HashSet::new();
    let mut shell = false;
    let mut out = Vec::new();
    for w in windows {
        if shell_hwnd != 0 && w.hwnd == shell_hwnd {
            if !shell {
                shell = true;
                out.push(SwitchEntry::shell(shell_hwnd, own_pid));
            }
            continue;
        }
        if is_program_window(w, own_pid) && seen.insert(w.pid) {
            out.push(SwitchEntry::program(w));
        }
    }
    if !shell {
        out.insert(0, SwitchEntry::shell(shell_hwnd, own_pid));
    }
    out
}

/// The next index after `i` among `n`, or the previous one.
pub const fn step_index(i: usize, n: usize, reverse: bool) -> usize {
    if n == 0 {
        0
    } else if reverse {
        (i + n - 1) % n
    } else {
        (i + 1) % n
    }
}

/// One Alt+Tab in progress.
#[derive(Clone, Debug)]
pub struct SwitchState {
    entries: Vec<SwitchEntry>,
    selected: usize,
    started: Instant,
}

impl SwitchState {
    /// The first `Alt+Tab`: selects the entry after (`reverse`: before) the one `foreground_pid` owns (the Shell when
    /// it is `own_pid`). The front-most entry (the last with `reverse`) when the window in front is not listed.
    /// `None` when there is nothing to switch to (the Shell alone).
    pub fn begin(
        entries: Vec<SwitchEntry>,
        foreground_pid: u32,
        own_pid: u32,
        reverse: bool,
    ) -> Option<Self> {
        let n = entries.len();
        if n < 2 {
            return None;
        }
        let current = entries.iter().position(|e| {
            if foreground_pid == own_pid {
                e.shell
            } else {
                foreground_pid != 0 && !e.shell && e.pid == foreground_pid
            }
        });
        let selected = match current {
            Some(i) => step_index(i, n, reverse),
            None if reverse => n - 1,
            None => 0,
        };
        Some(Self {
            entries,
            selected,
            started: Instant::now(),
        })
    }

    pub fn step(&mut self, reverse: bool) {
        self.selected = step_index(self.selected, self.entries.len(), reverse);
    }

    pub fn selected(&self) -> usize {
        self.selected
    }

    pub fn entries(&self) -> &[SwitchEntry] {
        &self.entries
    }

    pub fn target(&self) -> &SwitchEntry {
        &self.entries[self.selected]
    }

    /// Not started over yet (see [`SWITCH_STALE`]).
    pub fn is_fresh(&self) -> bool {
        self.started.elapsed() < SWITCH_STALE
    }

    /// `kiosk://overlay { kind: "switcher", payload }`.
    pub fn payload(&self) -> Value {
        json!({ "items": self.entries, "selected": self.selected })
    }
}

fn foreground_pid() -> u32 {
    let fg = foreground_window();
    if fg == 0 {
        0
    } else {
        window_pid(fg).unwrap_or(0)
    }
}

/// The list as it is now, with the program icons (blocking: enumerates windows, reads exe icons).
fn snapshot(shell_hwnd: isize, reverse: bool) -> Option<SwitchState> {
    let own = std::process::id();
    let mut entries = switch_list(&open_windows::all_windows(), own, shell_hwnd);
    for e in entries.iter_mut().filter(|e| !e.shell) {
        e.icon = open_windows::icon_for(&e.exe_path);
    }
    SwitchState::begin(entries, foreground_pid(), own, reverse)
}

impl Kiosk {
    /// A switcher event from the keyboard hook (the hotkey consumer runs them one after the other).
    pub(crate) async fn on_switch(self: &Arc<Self>, kind: HotkeyKind) {
        match kind {
            HotkeyKind::SwitchNext | HotkeyKind::SwitchPrev => {
                self.switch_step(kind == HotkeyKind::SwitchPrev).await;
            }
            HotkeyKind::SwitchCommit => self.switch_commit().await,
            HotkeyKind::SwitchCancel => {
                if self.switch.lock().take().is_some() {
                    tracing::info!("switcher cancelled");
                }
                self.hide_switcher();
            }
            _ => {}
        }
    }

    /// Switching needs an open session, no lock and no lock overlay.
    fn can_switch(&self) -> bool {
        !self.is_locked()
            && self.overlay.kind() != OverlayKind::Lock
            && self
                .app
                .try_state::<AppState>()
                .is_some_and(|state| state.session().is_some())
    }

    async fn switch_step(self: &Arc<Self>, reverse: bool) {
        if !self.can_switch() {
            *self.switch.lock() = None;
            return;
        }
        let stepped = {
            let mut slot = self.switch.lock();
            match slot.as_mut() {
                Some(state) if state.is_fresh() => {
                    state.step(reverse);
                    Some(state.payload())
                }
                _ => {
                    *slot = None;
                    None
                }
            }
        };
        let payload = match stepped {
            Some(payload) => payload,
            None => {
                let shell_hwnd = self.window.hwnd();
                let built = tauri::async_runtime::spawn_blocking(move || {
                    if let Err(e) = clubshell_winutil::input::tap_key(MASK_KEY) {
                        tracing::debug!(error = %e, "mask key not sent");
                    }
                    snapshot(shell_hwnd, reverse)
                })
                .await
                .ok()
                .flatten();
                let Some(state) = built else {
                    tracing::debug!("alt+tab: nothing to switch to");
                    return;
                };
                tracing::info!(
                    windows = state.entries().len(),
                    selected = state.selected(),
                    "switcher opened"
                );
                let payload = state.payload();
                *self.switch.lock() = Some(state);
                payload
            }
        };
        if let Err(e) = self
            .overlay
            .show(OverlayKind::Switcher, Some(payload), Some(SWITCH_STALE))
        {
            tracing::warn!(error = %e, "switcher overlay failed");
        }
    }

    fn hide_switcher(&self) {
        if self.overlay.kind() == OverlayKind::Switcher {
            if let Err(e) = self.overlay.hide() {
                tracing::warn!(error = %e, "switcher overlay hide failed");
            }
        }
    }

    /// Alt released: the selected window goes to the front.
    async fn switch_commit(self: &Arc<Self>) {
        let state = self.switch.lock().take();
        self.hide_switcher();
        let Some(state) = state else {
            return;
        };
        if !self.can_switch() {
            return;
        }
        let target = state.target().clone();
        if target.shell {
            self.player_chose_shell();
            let front = self.window.focus();
            self.end_hand_off();
            tracing::info!(front, "alt+tab: back to the shell");
            return;
        }
        let (hwnd, pid) = (target.hwnd, target.pid);
        self.hand_off_foreground(pid);
        let raised =
            tauri::async_runtime::spawn_blocking(move || open_windows::bring_to_front(hwnd, pid));
        let front = matches!(
            tokio::time::timeout(SWITCH_FOCUS_TIMEOUT, raised).await,
            Ok(Ok(true))
        );
        if front {
            tracing::info!(pid, title = %target.title, "alt+tab: program in front");
        } else {
            tracing::warn!(pid, title = %target.title, "alt+tab: program did not come to the front");
            if !self.is_game_mode() {
                self.end_hand_off();
            }
        }
    }

    /// Drops an Alt+Tab in progress (lock).
    pub(crate) fn cancel_switch(&self) {
        self.keyboard.end_switching();
        if self.switch.lock().take().is_some() {
            self.hide_switcher();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const OWN: u32 = 100;
    const SHELL: isize = 1;

    fn window(hwnd: isize, pid: u32, title: &str, exe: &str) -> WindowDescriptor {
        WindowDescriptor {
            hwnd,
            pid,
            title: title.into(),
            class: "SomeWindowClass".into(),
            exe_path: exe.into(),
            visible: true,
            ..WindowDescriptor::default()
        }
    }

    fn sample() -> Vec<WindowDescriptor> {
        vec![
            window(10, 7, "Counter-Strike 2", r"D:\Games\cs2\cs2.exe"),
            window(
                SHELL,
                OWN,
                "ClubShell",
                r"C:\Program Files\ClubShell\Shell\clubshell.exe",
            ),
            window(
                11,
                8,
                "Discord",
                r"C:\Users\kiosk\AppData\Local\Discord\Discord.exe",
            ),
            // A second window of the game's process: one entry per program.
            window(12, 7, "Steam overlay", r"D:\Games\cs2\cs2.exe"),
            window(13, 20, "Program Manager", r"C:\Windows\explorer.exe"),
            window(14, 21, "Task Manager", r"C:\Windows\System32\Taskmgr.exe"),
            WindowDescriptor {
                tool_window: true,
                ..window(15, 22, "Tray helper", r"C:\Tools\helper.exe")
            },
            WindowDescriptor {
                visible: false,
                ..window(16, 23, "Hidden", r"C:\Tools\hidden.exe")
            },
            // The Shell's other windows (overlay, HUD) are never entries.
            window(
                17,
                OWN,
                "ClubShell Overlay",
                r"C:\Program Files\ClubShell\Shell\clubshell.exe",
            ),
            WindowDescriptor {
                cloaked: true,
                ..window(18, 24, "Suspended UWP", r"C:\Apps\uwp.exe")
            },
            window(19, 25, "Command Prompt", r"C:\Windows\System32\cmd.exe"),
        ]
    }

    #[test]
    fn the_list_is_the_shell_and_the_players_programs_in_z_order() {
        let list = switch_list(&sample(), OWN, SHELL);
        let summary: Vec<(bool, u32, &str)> = list
            .iter()
            .map(|e| (e.shell, e.pid, e.title.as_str()))
            .collect();
        assert_eq!(
            summary,
            vec![(false, 7, "Counter-Strike 2"), (true, OWN, ""), (false, 8, "Discord")],
            "no Explorer, Task Manager, console, tool, hidden or cloaked window; one entry per process"
        );
        assert_eq!(list[0].hwnd, 10, "the program's front-most window");
        // The Shell is "home" even when its window is not enumerated (off Windows, a minimized edge case).
        let without = switch_list(&sample()[2..3], OWN, SHELL);
        assert!(without[0].shell && without.len() == 2);
        assert_eq!(switch_list(&[], OWN, 0).len(), 1);
    }

    #[test]
    fn alt_tab_selects_the_window_after_the_one_in_front_and_cycles() {
        let list = switch_list(&sample(), OWN, SHELL);
        // The game in front: Alt+Tab goes to the Shell (the window used before it), then on to Discord, then round.
        let mut state = SwitchState::begin(list.clone(), 7, OWN, false).unwrap();
        assert!(state.target().shell);
        state.step(false);
        assert_eq!(state.target().pid, 8);
        state.step(false);
        assert_eq!(state.target().pid, 7, "wraps around");
        state.step(true);
        assert_eq!(state.target().pid, 8, "Shift+Tab goes back");
        // The Shell in front (its own pid, the overlay's included).
        let state = SwitchState::begin(list.clone(), OWN, OWN, false).unwrap();
        assert_eq!(state.target().pid, 8);
        let state = SwitchState::begin(list.clone(), OWN, OWN, true).unwrap();
        assert_eq!(state.target().pid, 7);
        // Something unlisted in front: the front-most entry (the last one backwards).
        assert_eq!(
            SwitchState::begin(list.clone(), 999, OWN, false)
                .unwrap()
                .selected(),
            0
        );
        assert_eq!(
            SwitchState::begin(list.clone(), 0, OWN, true)
                .unwrap()
                .selected(),
            2
        );
        // The Shell alone: no switcher.
        assert!(SwitchState::begin(switch_list(&[], OWN, SHELL), OWN, OWN, false).is_none());
        assert_eq!(step_index(0, 0, false), 0);
    }

    #[test]
    fn the_overlay_payload_carries_titles_icons_and_the_selection_only() {
        let state = SwitchState::begin(switch_list(&sample(), OWN, SHELL), 7, OWN, false).unwrap();
        let payload = state.payload();
        assert_eq!(payload["selected"], 1);
        assert_eq!(payload["items"][0]["title"], "Counter-Strike 2");
        assert_eq!(payload["items"][1]["shell"], true);
        assert!(
            payload["items"][0].get("hwnd").is_none()
                && payload["items"][0].get("exePath").is_none()
        );
        assert!(state.is_fresh());
        assert!(SWITCH_STALE >= Duration::from_secs(5));
    }
}
