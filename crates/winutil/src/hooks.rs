//! Low-level keyboard and mouse hooks (`WH_KEYBOARD_LL`, `WH_MOUSE_LL`) for kiosk hardening.
//!
//! Each hook runs on its own thread with a private message loop: a low-level hook is called on the
//! thread that installed it, and Windows silently removes the hook when that thread does not pump
//! messages within `LowLevelHooksTimeout` (default 300 ms). The filter callback therefore executes on
//! the hook thread and must return well under 1 ms — no I/O, no logging above `trace`, no blocking
//! locks. A panicking filter is caught and treated as [`HookAction::Pass`].
//!
//! One `WH_KEYBOARD_LL` and one `WH_MOUSE_LL` hook per process: installing a second returns
//! [`WinUtilError::Busy`]; swap the filter with [`LowLevelKeyboardHook::set_filter`] instead.
//!
//! `Ctrl+Alt+Del` is the Secure Attention Sequence: winlogon consumes it before any hook sees it, so a
//! [`BlockedCombo`] for it parses (policy files list it) but never matches. It is disabled through
//! policy (`ExplorerPolicy.disableTaskManager` + `DisableCAD`), not here.

use std::fmt;
use std::str::FromStr;
use std::sync::Arc;

use crate::{Rect, Result, WinUtilError};

/// Virtual-key codes used by the combo parser (subset of `winuser.h`).
pub mod vk {
    pub const LBUTTON: u32 = 0x01;
    pub const RBUTTON: u32 = 0x02;
    pub const MBUTTON: u32 = 0x04;
    pub const BACK: u32 = 0x08;
    pub const TAB: u32 = 0x09;
    pub const RETURN: u32 = 0x0D;
    pub const SHIFT: u32 = 0x10;
    pub const CONTROL: u32 = 0x11;
    pub const MENU: u32 = 0x12;
    pub const PAUSE: u32 = 0x13;
    pub const CAPITAL: u32 = 0x14;
    pub const ESCAPE: u32 = 0x1B;
    pub const SPACE: u32 = 0x20;
    pub const PRIOR: u32 = 0x21;
    pub const NEXT: u32 = 0x22;
    pub const END: u32 = 0x23;
    pub const HOME: u32 = 0x24;
    pub const LEFT: u32 = 0x25;
    pub const UP: u32 = 0x26;
    pub const RIGHT: u32 = 0x27;
    pub const DOWN: u32 = 0x28;
    pub const SNAPSHOT: u32 = 0x2C;
    pub const INSERT: u32 = 0x2D;
    pub const DELETE: u32 = 0x2E;
    pub const LWIN: u32 = 0x5B;
    pub const RWIN: u32 = 0x5C;
    pub const APPS: u32 = 0x5D;
    pub const F1: u32 = 0x70;
    pub const F24: u32 = 0x87;
    pub const NUMLOCK: u32 = 0x90;
    pub const SCROLL: u32 = 0x91;
    pub const LSHIFT: u32 = 0xA0;
    pub const RSHIFT: u32 = 0xA1;
    pub const LCONTROL: u32 = 0xA2;
    pub const RCONTROL: u32 = 0xA3;
    pub const LMENU: u32 = 0xA4;
    pub const RMENU: u32 = 0xA5;
}

/// `KBDLLHOOKSTRUCT.flags` bits.
pub mod llkhf {
    pub const EXTENDED: u32 = 0x01;
    pub const INJECTED: u32 = 0x10;
    pub const ALTDOWN: u32 = 0x20;
    pub const UP: u32 = 0x80;
}

/// Filter verdict: let the event through or swallow it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum HookAction {
    Pass,
    Block,
}

/// One keyboard event as seen by the low-level hook. Modifier flags reflect the state tracked by the
/// hook itself (so a swallowed `Win` press still counts as held for the following `Win+D`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct KeyEvent {
    /// Virtual-key code.
    pub vk: u32,
    /// Hardware scan code.
    pub scan: u32,
    /// Raw `KBDLLHOOKSTRUCT.flags` (see [`llkhf`]).
    pub flags: u32,
    pub alt: bool,
    pub ctrl: bool,
    pub shift: bool,
    pub win: bool,
    /// `true` for `WM_KEYUP` / `WM_SYSKEYUP`.
    pub key_up: bool,
}

impl KeyEvent {
    /// `true` when the event was produced by `SendInput` (our own [`crate::input`] calls included).
    pub fn injected(&self) -> bool {
        self.flags & llkhf::INJECTED != 0
    }
}

/// Keyboard filter run on the hook thread (< 1 ms budget).
pub type KeyFilter = Arc<dyn Fn(&KeyEvent) -> HookAction + Send + Sync>;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum ModifierKind {
    Ctrl,
    Alt,
    Shift,
    Win,
}

fn modifier_of(vk: u32) -> Option<ModifierKind> {
    match vk {
        vk::CONTROL | vk::LCONTROL | vk::RCONTROL => Some(ModifierKind::Ctrl),
        vk::MENU | vk::LMENU | vk::RMENU => Some(ModifierKind::Alt),
        vk::SHIFT | vk::LSHIFT | vk::RSHIFT => Some(ModifierKind::Shift),
        vk::LWIN | vk::RWIN => Some(ModifierKind::Win),
        _ => None,
    }
}

/// `true` for `Ctrl`, `Alt`, `Shift` and `Win`, either side.
pub fn is_modifier(vk: u32) -> bool {
    modifier_of(vk).is_some()
}

/// The physical modifier keys; the index is the bit in [`Modifiers`].
const MODIFIER_KEYS: [u32; 8] = [
    vk::LCONTROL,
    vk::RCONTROL,
    vk::LMENU,
    vk::RMENU,
    vk::LSHIFT,
    vk::RSHIFT,
    vk::LWIN,
    vk::RWIN,
];

/// A swallowed modifier still counts as held this long after its last press (auto-repeat renews it).
const SWALLOWED_HOLD_MS: u32 = 10_000;

/// The modifier keys held, each side on its own: with one bit per kind, releasing the left `Shift`
/// forgot the right one.
///
/// Presses come from the hook's events, because Windows' own key state never learns of a press the
/// filter swallowed. A release can be missed, though (`Ctrl+Alt+Del` moves the keyboard to another
/// desktop), and the key stayed "held" until pressed again. So before every other key
/// [`reconcile`](Self::reconcile) compares with Windows' state, which is up to date for the
/// modifiers then: only the event being filtered is not in it yet.
#[derive(Clone, Copy, Debug, Default)]
#[cfg_attr(not(windows), allow(dead_code))]
struct Modifiers {
    held: u8,
    /// Presses Windows saw too (not swallowed).
    passed: u8,
    /// Event time of the last swallowed press.
    swallowed_ms: u32,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl Modifiers {
    fn bit(vk: u32) -> Option<u8> {
        let vk = match vk {
            vk::CONTROL => vk::LCONTROL,
            vk::MENU => vk::LMENU,
            vk::SHIFT => vk::LSHIFT,
            other => other,
        };
        MODIFIER_KEYS
            .iter()
            .position(|&key| key == vk)
            .map(|i| 1 << i)
    }

    /// Before the filter: takes the event in. `is_down` is Windows' key state (`GetAsyncKeyState`).
    fn event(&mut self, vk: u32, key_up: bool, time_ms: u32, is_down: impl Fn(u32) -> bool) {
        match Self::bit(vk) {
            Some(bit) if key_up => {
                self.held &= !bit;
                self.passed &= !bit;
            }
            Some(bit) => self.held |= bit,
            None if !key_up => self.reconcile(time_ms, is_down),
            None => {}
        }
    }

    /// After the filter: what became of a modifier's press.
    fn filtered(&mut self, vk: u32, key_up: bool, time_ms: u32, action: HookAction) {
        match (Self::bit(vk), action) {
            (Some(bit), HookAction::Pass) if !key_up => self.passed |= bit,
            (Some(_), HookAction::Block) if !key_up => self.swallowed_ms = time_ms,
            _ => {}
        }
    }

    fn reconcile(&mut self, now_ms: u32, is_down: impl Fn(u32) -> bool) {
        for (i, &key) in MODIFIER_KEYS.iter().enumerate() {
            let bit = 1 << i;
            if is_down(key) {
                self.held |= bit;
                self.passed |= bit;
            } else if self.passed & bit != 0
                || now_ms.wrapping_sub(self.swallowed_ms) > SWALLOWED_HOLD_MS
            {
                // Released unseen; or a swallowed press nobody renewed, which Windows never saw either.
                self.held &= !bit;
                self.passed &= !bit;
            }
        }
    }

    fn holds(&self, kind: ModifierKind) -> bool {
        MODIFIER_KEYS
            .iter()
            .enumerate()
            .any(|(i, &key)| self.held & (1 << i) != 0 && modifier_of(key) == Some(kind))
    }
}

/// Checks at which a key was down behind the hook's back before the hook counts as gone.
const MISSES: u32 = 3;

/// Checks skipped after that, so a hook that some other program keeps bypassing is not reinstalled
/// over and over.
const REST_CHECKS: u32 = 30;

/// Finds out that Windows dropped the keyboard hook. It does so silently when a hook answers too late
/// too often (`LowLevelHooksTimeout`; a game taking every core is enough): the handle stays valid and
/// no event comes any more.
///
/// A key that Windows has as down although the hook never saw it go down, and not one event since, is
/// a miss. With a working hook this does not happen: it sees every press before Windows' key state
/// does, injected ones too, and the next event of any key starts the count again.
#[derive(Clone, Copy, Debug, Default)]
#[cfg_attr(not(windows), allow(dead_code))]
struct HookHealth {
    /// Keys whose last event seen was a press, by virtual-key code.
    down: [u128; 2],
    misses: u32,
    rest: u32,
}

#[cfg_attr(not(windows), allow(dead_code))]
impl HookHealth {
    /// The keys looked at: no mouse buttons, no side-less `Shift`/`Ctrl`/`Alt` (the hook gets the
    /// sides), no media, gamepad or reserved codes.
    fn keys() -> impl Iterator<Item = u32> {
        (vk::BACK..vk::SHIFT)
            .chain(vk::PAUSE..=vk::RMENU)
            .chain(0xBA..=0xC2)
            .chain(0xDB..=0xDE)
    }

    fn slot(vk: u32) -> (usize, u128) {
        let vk = vk & 0xFF;
        ((vk / 128) as usize, 1 << (vk % 128))
    }

    /// The hook was installed while `pressed` were already down.
    fn installed(&mut self, pressed: &[u32]) {
        self.misses = 0;
        for &vk in pressed {
            let (word, bit) = Self::slot(vk);
            self.down[word] |= bit;
        }
    }

    fn event(&mut self, vk: u32, key_up: bool) {
        self.misses = 0;
        let (word, bit) = Self::slot(vk);
        if key_up {
            self.down[word] &= !bit;
        } else {
            self.down[word] |= bit;
        }
    }

    /// Periodic check with the [`keys`](Self::keys) Windows has as down; `true` when the hook has to be
    /// installed again.
    fn is_gone(&mut self, pressed: &[u32]) -> bool {
        if self.rest > 0 {
            self.rest -= 1;
            return false;
        }
        let missed = pressed.iter().any(|&vk| {
            let (word, bit) = Self::slot(vk);
            self.down[word] & bit == 0
        });
        if missed {
            self.misses += 1;
        }
        if self.misses < MISSES {
            return false;
        }
        self.misses = 0;
        self.rest = REST_CHECKS;
        true
    }
}

fn modifier_from_name(token: &str) -> Option<ModifierKind> {
    match token.to_ascii_lowercase().as_str() {
        "ctrl" | "control" | "ctl" => Some(ModifierKind::Ctrl),
        "alt" => Some(ModifierKind::Alt),
        "shift" => Some(ModifierKind::Shift),
        "win" | "windows" | "meta" | "super" | "cmd" | "lwin" | "rwin" => Some(ModifierKind::Win),
        _ => None,
    }
}

const NAMED_KEYS: &[(&str, u32)] = &[
    ("Del", vk::DELETE),
    ("Tab", vk::TAB),
    ("Esc", vk::ESCAPE),
    ("Enter", vk::RETURN),
    ("Space", vk::SPACE),
    ("Backspace", vk::BACK),
    ("Insert", vk::INSERT),
    ("Home", vk::HOME),
    ("End", vk::END),
    ("PageUp", vk::PRIOR),
    ("PageDown", vk::NEXT),
    ("Left", vk::LEFT),
    ("Up", vk::UP),
    ("Right", vk::RIGHT),
    ("Down", vk::DOWN),
    ("PrintScreen", vk::SNAPSHOT),
    ("Pause", vk::PAUSE),
    ("CapsLock", vk::CAPITAL),
    ("NumLock", vk::NUMLOCK),
    ("ScrollLock", vk::SCROLL),
    ("Apps", vk::APPS),
];

fn key_from_name(token: &str) -> Option<u32> {
    let n = token.to_ascii_lowercase();
    let alias = match n.as_str() {
        "delete" => Some(vk::DELETE),
        "escape" => Some(vk::ESCAPE),
        "return" => Some(vk::RETURN),
        "back" => Some(vk::BACK),
        "ins" => Some(vk::INSERT),
        "pgup" | "prior" => Some(vk::PRIOR),
        "pgdn" | "next" => Some(vk::NEXT),
        "prtsc" | "prtscn" | "snapshot" | "print" => Some(vk::SNAPSHOT),
        "break" => Some(vk::PAUSE),
        "contextmenu" => Some(vk::APPS),
        _ => None,
    };
    if alias.is_some() {
        return alias;
    }
    if let Some((_, code)) = NAMED_KEYS
        .iter()
        .find(|(name, _)| name.eq_ignore_ascii_case(&n))
    {
        return Some(*code);
    }
    if let Some(num) = n.strip_prefix('f') {
        if let Ok(i) = num.parse::<u32>() {
            if (1..=24).contains(&i) {
                return Some(vk::F1 + i - 1);
            }
        }
    }
    if let Some(hex) = n.strip_prefix("vk0x").or_else(|| n.strip_prefix("0x")) {
        return u32::from_str_radix(hex, 16)
            .ok()
            .filter(|v| (1..=0xFE).contains(v));
    }
    let mut chars = n.chars();
    match (chars.next(), chars.next()) {
        (Some(c), None) if c.is_ascii_alphanumeric() => Some(c.to_ascii_uppercase() as u32),
        _ => None,
    }
}

/// Canonical name of a virtual key for [`BlockedCombo`]'s `Display`.
pub fn key_name(vk: u32) -> String {
    if let Some((name, _)) = NAMED_KEYS.iter().find(|(_, code)| *code == vk) {
        return (*name).to_owned();
    }
    if (vk::F1..=vk::F24).contains(&vk) {
        return format!("F{}", vk - vk::F1 + 1);
    }
    if (0x30..=0x39).contains(&vk) || (0x41..=0x5A).contains(&vk) {
        return char::from_u32(vk)
            .map(|c| c.to_string())
            .unwrap_or_default();
    }
    format!("Vk0x{vk:02X}")
}

/// A key chord such as `Alt+Tab`, `Win`, `Ctrl+Shift+Esc` or `F12`, parsed from the
/// `policy.explorer.blockedKeyCombos` / `shell.json → kiosk.exitHotkey` string form.
///
/// Matching is a superset match: every listed modifier must be held, extra modifiers are ignored
/// (`Alt+Tab` also matches `Alt+Shift+Tab`). A modifier-only combo (`Win`) matches presses of that
/// modifier key itself, both left and right variants.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub struct BlockedCombo {
    pub ctrl: bool,
    pub alt: bool,
    pub shift: bool,
    pub win: bool,
    /// Non-modifier key; `None` for a modifier-only combo.
    pub key: Option<u32>,
}

/// Built-in kiosk set applied when no policy is cached (ARCHITECTURE.md §5). `Win` alone already
/// swallows every `Win+…` chord; the explicit entries are belt and braces for hooks installed after
/// the key went down.
pub const KIOSK_DEFAULTS: &[&str] = &[
    "Alt+Tab",
    "Alt+Esc",
    "Ctrl+Esc",
    "Alt+F4",
    "Ctrl+Shift+Esc",
    "Win",
    "Win+D",
    "Win+R",
    "Win+E",
    "Win+L",
    "Win+I",
    "Win+Tab",
    "PrintScreen",
];

impl BlockedCombo {
    /// Parses `"Ctrl+Alt+Del"`-style text (case-insensitive tokens joined by `+`).
    pub fn parse(text: &str) -> Result<Self> {
        text.parse()
    }

    /// Parses a list, failing on the first malformed entry.
    pub fn parse_all<S: AsRef<str>>(items: &[S]) -> Result<Vec<Self>> {
        items.iter().map(|s| Self::parse(s.as_ref())).collect()
    }

    /// [`KIOSK_DEFAULTS`] parsed.
    pub fn kiosk_defaults() -> Vec<Self> {
        KIOSK_DEFAULTS
            .iter()
            .map(|s| Self::parse(s).expect("built-in combos parse"))
            .collect()
    }

    fn set(&mut self, m: ModifierKind) {
        match m {
            ModifierKind::Ctrl => self.ctrl = true,
            ModifierKind::Alt => self.alt = true,
            ModifierKind::Shift => self.shift = true,
            ModifierKind::Win => self.win = true,
        }
    }

    fn has(&self, m: ModifierKind) -> bool {
        match m {
            ModifierKind::Ctrl => self.ctrl,
            ModifierKind::Alt => self.alt,
            ModifierKind::Shift => self.shift,
            ModifierKind::Win => self.win,
        }
    }

    /// `Ctrl+Alt+Del`: parses for config compatibility but can never be intercepted by a hook.
    pub fn is_secure_attention(&self) -> bool {
        self.ctrl && self.alt && self.key == Some(vk::DELETE)
    }

    /// `true` when `ev` (down or up) is this chord.
    pub fn matches(&self, ev: &KeyEvent) -> bool {
        let held = (!self.ctrl || ev.ctrl)
            && (!self.alt || ev.alt)
            && (!self.shift || ev.shift)
            && (!self.win || ev.win);
        if !held {
            return false;
        }
        match self.key {
            Some(k) => ev.vk == k,
            None => modifier_of(ev.vk).is_some_and(|m| self.has(m)),
        }
    }

    /// `true` when any combo in `combos` matches.
    pub fn any_matches(combos: &[BlockedCombo], ev: &KeyEvent) -> bool {
        combos.iter().any(|c| c.matches(ev))
    }
}

impl FromStr for BlockedCombo {
    type Err = WinUtilError;

    fn from_str(s: &str) -> Result<Self> {
        let mut combo = BlockedCombo::default();
        let mut seen = false;
        for token in s.split('+').map(str::trim) {
            if token.is_empty() {
                return Err(WinUtilError::Invalid(format!(
                    "empty token in key combo '{s}'"
                )));
            }
            seen = true;
            if let Some(m) = modifier_from_name(token) {
                combo.set(m);
                continue;
            }
            if combo.key.is_some() {
                return Err(WinUtilError::Invalid(format!(
                    "more than one key in combo '{s}'"
                )));
            }
            let code = key_from_name(token).ok_or_else(|| {
                WinUtilError::Invalid(format!("unknown key '{token}' in combo '{s}'"))
            })?;
            combo.key = Some(code);
        }
        if !seen {
            return Err(WinUtilError::Invalid("empty key combo".to_owned()));
        }
        Ok(combo)
    }
}

impl fmt::Display for BlockedCombo {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let mut parts: Vec<String> = Vec::new();
        if self.ctrl {
            parts.push("Ctrl".into());
        }
        if self.alt {
            parts.push("Alt".into());
        }
        if self.shift {
            parts.push("Shift".into());
        }
        if self.win {
            parts.push("Win".into());
        }
        if let Some(k) = self.key {
            parts.push(key_name(k));
        }
        f.write_str(&parts.join("+"))
    }
}

/// Filter that blocks every chord in `combos` and passes everything else.
pub fn block_combos(combos: Vec<BlockedCombo>) -> KeyFilter {
    Arc::new(move |ev| {
        if BlockedCombo::any_matches(&combos, ev) {
            HookAction::Block
        } else {
            HookAction::Pass
        }
    })
}

/// One mouse event as seen by the low-level hook.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct MouseEvent {
    /// Screen coordinates (physical pixels).
    pub x: i32,
    pub y: i32,
    /// `WM_MOUSEMOVE`, `WM_LBUTTONDOWN`, `WM_MOUSEWHEEL`, …
    pub message: u32,
    /// Raw `MSLLHOOKSTRUCT.mouseData` (wheel delta / X button in the high word).
    pub data: u32,
    /// Raw `MSLLHOOKSTRUCT.flags` (`LLMHF_INJECTED = 1`).
    pub flags: u32,
}

impl MouseEvent {
    pub fn injected(&self) -> bool {
        self.flags & 1 != 0
    }

    pub fn is_move(&self) -> bool {
        self.message == 0x0200
    }

    pub fn is_wheel(&self) -> bool {
        matches!(self.message, 0x020A | 0x020E)
    }

    pub fn is_button(&self) -> bool {
        matches!(self.message, 0x0201..=0x0209 | 0x020B..=0x020D)
    }
}

/// Mouse filter run on the hook thread (< 1 ms budget).
pub type MouseFilter = Arc<dyn Fn(&MouseEvent) -> HookAction + Send + Sync>;

/// Filter that swallows events within `margin` px of the edges of `bounds` (or only its four corners
/// when `corners_only`), so the cursor cannot reach hot corners / an auto-hidden taskbar strip.
pub fn edge_blocker(bounds: Rect, margin: i32, corners_only: bool) -> MouseFilter {
    Arc::new(move |ev| {
        let near_x = ev.x < bounds.left + margin || ev.x >= bounds.right - margin;
        let near_y = ev.y < bounds.top + margin || ev.y >= bounds.bottom - margin;
        let hit = if corners_only {
            near_x && near_y
        } else {
            near_x || near_y
        };
        if hit {
            HookAction::Block
        } else {
            HookAction::Pass
        }
    })
}

#[cfg(windows)]
mod imp {
    use super::*;
    use std::panic::{catch_unwind, AssertUnwindSafe};
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::mpsc;
    use std::thread::JoinHandle;

    use parking_lot::{Mutex, RwLock};
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::System::Threading::{
        GetCurrentThread, GetCurrentThreadId, SetThreadPriority, THREAD_PRIORITY_TIME_CRITICAL,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        CallNextHookEx, DispatchMessageW, GetMessageW, PeekMessageW, PostThreadMessageW,
        SetWindowsHookExW, TranslateMessage, UnhookWindowsHookEx, HHOOK, HOOKPROC, KBDLLHOOKSTRUCT,
        MSG, MSLLHOOKSTRUCT, PM_NOREMOVE, WH_KEYBOARD_LL, WH_MOUSE_LL, WINDOWS_HOOK_ID, WM_KEYUP,
        WM_QUIT, WM_SYSKEYUP, WM_USER,
    };

    use crate::input::is_key_down;
    use crate::{from_error, Win32Ret};

    struct KeyboardState {
        filter: RwLock<KeyFilter>,
        /// Modifier keys currently held, as observed by this hook.
        mods: Mutex<Modifiers>,
        health: Mutex<HookHealth>,
    }

    struct MouseState {
        filter: RwLock<MouseFilter>,
    }

    // Hook procedures carry no user data, so the active hook's state lives in a process-wide slot.
    // Uncontended parking_lot locks are a single CAS: well inside the hook budget.
    static KEYBOARD: Mutex<Option<Arc<KeyboardState>>> = Mutex::new(None);
    static MOUSE: Mutex<Option<Arc<MouseState>>> = Mutex::new(None);

    fn pressed_keys() -> Vec<u32> {
        HookHealth::keys().filter(|&vk| is_key_down(vk)).collect()
    }

    impl KeyboardState {
        fn event(&self, info: &KBDLLHOOKSTRUCT, key_up: bool) -> KeyEvent {
            let vk = info.vkCode;
            let mods = {
                let mut mods = self.mods.lock();
                mods.event(vk, key_up, info.time, is_key_down);
                *mods
            };
            let flags = info.flags.0;
            KeyEvent {
                vk,
                scan: info.scanCode,
                flags,
                alt: mods.holds(ModifierKind::Alt) || (flags & llkhf::ALTDOWN != 0),
                ctrl: mods.holds(ModifierKind::Ctrl),
                shift: mods.holds(ModifierKind::Shift),
                win: mods.holds(ModifierKind::Win),
                key_up,
            }
        }

        fn decide(&self, ev: &KeyEvent) -> HookAction {
            let filter = self.filter.read().clone();
            catch_unwind(AssertUnwindSafe(|| filter(ev))).unwrap_or(HookAction::Pass)
        }
    }

    impl MouseState {
        fn decide(&self, ev: &MouseEvent) -> HookAction {
            let filter = self.filter.read().clone();
            catch_unwind(AssertUnwindSafe(|| filter(ev))).unwrap_or(HookAction::Pass)
        }
    }

    // SAFETY (both procs): invoked by user32 on the hook thread with `lparam` pointing at a valid
    // `KBDLLHOOKSTRUCT` / `MSLLHOOKSTRUCT` whenever `code >= 0` (documented contract of low-level hooks).
    unsafe extern "system" fn keyboard_proc(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        if code >= 0 {
            let state = KEYBOARD.lock().clone();
            if let Some(state) = state {
                let info = &*(lparam.0 as *const KBDLLHOOKSTRUCT);
                let msg = wparam.0 as u32;
                let ev = state.event(info, msg == WM_KEYUP || msg == WM_SYSKEYUP);
                state.health.lock().event(ev.vk, ev.key_up);
                let action = state.decide(&ev);
                state
                    .mods
                    .lock()
                    .filtered(ev.vk, ev.key_up, info.time, action);
                if action == HookAction::Block {
                    tracing::trace!(vk = ev.vk, key_up = ev.key_up, "blocked key");
                    return LRESULT(1);
                }
            }
        }
        CallNextHookEx(HHOOK::default(), code, wparam, lparam)
    }

    unsafe extern "system" fn mouse_proc(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        if code >= 0 {
            let state = MOUSE.lock().clone();
            if let Some(state) = state {
                let info = &*(lparam.0 as *const MSLLHOOKSTRUCT);
                let ev = MouseEvent {
                    x: info.pt.x,
                    y: info.pt.y,
                    message: wparam.0 as u32,
                    data: info.mouseData,
                    flags: info.flags,
                };
                if state.decide(&ev) == HookAction::Block {
                    return LRESULT(1);
                }
            }
        }
        CallNextHookEx(HHOOK::default(), code, wparam, lparam)
    }

    /// Dedicated thread owning one low-level hook and pumping its message loop.
    struct HookThread {
        thread_id: u32,
        join: Option<JoinHandle<()>>,
        installed: Arc<AtomicBool>,
    }

    impl HookThread {
        fn spawn(kind: WINDOWS_HOOK_ID, proc_: HOOKPROC, name: &'static str) -> Result<Self> {
            let (ready_tx, ready_rx) = mpsc::channel::<Result<u32>>();
            let installed = Arc::new(AtomicBool::new(false));
            let flag = Arc::clone(&installed);
            let join = std::thread::Builder::new()
                .name(format!("winutil-{name}"))
                .spawn(move || hook_thread_main(kind, proc_, &ready_tx, &flag))?;
            let thread_id = ready_rx.recv().map_err(|_| WinUtilError::Closed)??;
            Ok(Self {
                thread_id,
                join: Some(join),
                installed,
            })
        }
    }

    fn hook_thread_main(
        kind: WINDOWS_HOOK_ID,
        proc_: HOOKPROC,
        ready: &mpsc::Sender<Result<u32>>,
        installed: &AtomicBool,
    ) {
        // SAFETY: plain Win32 calls on this thread; `msg` outlives every call that writes to it and the
        // hook is removed before the thread exits.
        unsafe {
            let mut msg = MSG::default();
            // Force creation of this thread's message queue before publishing the thread id, so that
            // `PostThreadMessageW(WM_QUIT)` from `Drop` can never fail with ERROR_INVALID_THREAD_ID.
            let _ = PeekMessageW(&mut msg, HWND::default(), WM_USER, WM_USER, PM_NOREMOVE);
            let module = match GetModuleHandleW(PCWSTR::null()) {
                Ok(m) => m,
                Err(e) => {
                    let _ = ready.send(Err(from_error("GetModuleHandleW", e)));
                    return;
                }
            };
            let hook = match SetWindowsHookExW(kind, proc_, module, 0).ret("SetWindowsHookExW") {
                Ok(h) => h,
                Err(e) => {
                    let _ = ready.send(Err(e));
                    return;
                }
            };
            installed.store(true, Ordering::Release);
            // Every key and click on the PC waits for this thread, and Windows drops a hook that answers
            // late: a game loading every core must not keep it from running. The filters are short.
            if let Err(e) = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL) {
                tracing::warn!(error = %e, "hook thread priority not raised");
            }
            let _ = ready.send(Ok(GetCurrentThreadId()));
            while GetMessageW(&mut msg, HWND::default(), 0, 0).0 > 0 {
                let _ = TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            let _ = UnhookWindowsHookEx(hook);
            installed.store(false, Ordering::Release);
        }
    }

    impl Drop for HookThread {
        fn drop(&mut self) {
            // SAFETY: posting a thread message has no memory-safety preconditions.
            let _ = unsafe { PostThreadMessageW(self.thread_id, WM_QUIT, WPARAM(0), LPARAM(0)) };
            if let Some(join) = self.join.take() {
                let _ = join.join();
            }
        }
    }

    /// Process-wide `WH_KEYBOARD_LL` hook. Uninstalled on drop (posts `WM_QUIT`, joins the thread).
    pub struct LowLevelKeyboardHook {
        state: Arc<KeyboardState>,
        thread: HookThread,
    }

    impl LowLevelKeyboardHook {
        /// Installs the hook with `filter`; [`WinUtilError::Busy`] when one is already active.
        pub fn install(filter: KeyFilter) -> Result<Self> {
            let state = Arc::new(KeyboardState {
                filter: RwLock::new(filter),
                mods: Mutex::new(Modifiers::default()),
                health: Mutex::new(HookHealth::default()),
            });
            {
                let mut slot = KEYBOARD.lock();
                if slot.is_some() {
                    return Err(WinUtilError::Busy("WH_KEYBOARD_LL hook"));
                }
                *slot = Some(Arc::clone(&state));
            }
            state.health.lock().installed(&pressed_keys());
            match HookThread::spawn(WH_KEYBOARD_LL, Some(keyboard_proc), "kbhook") {
                Ok(thread) => {
                    tracing::info!("WH_KEYBOARD_LL installed");
                    Ok(Self { state, thread })
                }
                Err(e) => {
                    *KEYBOARD.lock() = None;
                    Err(e)
                }
            }
        }

        /// Installs the hook blocking exactly `combos`.
        pub fn with_blocked(combos: Vec<BlockedCombo>) -> Result<Self> {
            Self::install(block_combos(combos))
        }

        /// Replaces the filter without reinstalling (policy reload).
        pub fn set_filter(&self, filter: KeyFilter) {
            *self.state.filter.write() = filter;
        }

        /// `true` while the hook thread holds a live hook.
        pub fn is_installed(&self) -> bool {
            self.thread.installed.load(Ordering::Acquire)
        }

        /// Call about once a second: installs the hook again when Windows dropped it (see
        /// [`HookHealth`]). Returns whether it did.
        pub fn check(&mut self) -> Result<bool> {
            // Read before taking the lock the hook needs for every key.
            let pressed = pressed_keys();
            if !self.state.health.lock().is_gone(&pressed) {
                return Ok(false);
            }
            // The new one first: there is no moment without a hook.
            let thread = HookThread::spawn(WH_KEYBOARD_LL, Some(keyboard_proc), "kbhook")?;
            self.state.health.lock().installed(&pressed);
            self.thread = thread;
            Ok(true)
        }
    }

    impl Drop for LowLevelKeyboardHook {
        fn drop(&mut self) {
            *KEYBOARD.lock() = None;
            tracing::info!("WH_KEYBOARD_LL removed");
        }
    }

    /// Process-wide `WH_MOUSE_LL` hook. Uninstalled on drop.
    pub struct LowLevelMouseHook {
        state: Arc<MouseState>,
        thread: HookThread,
    }

    impl LowLevelMouseHook {
        /// Installs the hook with `filter`; [`WinUtilError::Busy`] when one is already active.
        pub fn install(filter: MouseFilter) -> Result<Self> {
            let state = Arc::new(MouseState {
                filter: RwLock::new(filter),
            });
            {
                let mut slot = MOUSE.lock();
                if slot.is_some() {
                    return Err(WinUtilError::Busy("WH_MOUSE_LL hook"));
                }
                *slot = Some(Arc::clone(&state));
            }
            match HookThread::spawn(WH_MOUSE_LL, Some(mouse_proc), "mousehook") {
                Ok(thread) => {
                    tracing::info!("WH_MOUSE_LL installed");
                    Ok(Self { state, thread })
                }
                Err(e) => {
                    *MOUSE.lock() = None;
                    Err(e)
                }
            }
        }

        /// Installs an [`edge_blocker`] filter.
        pub fn block_edges(bounds: Rect, margin: i32, corners_only: bool) -> Result<Self> {
            Self::install(edge_blocker(bounds, margin, corners_only))
        }

        pub fn set_filter(&self, filter: MouseFilter) {
            *self.state.filter.write() = filter;
        }

        pub fn is_installed(&self) -> bool {
            self.thread.installed.load(Ordering::Acquire)
        }
    }

    impl Drop for LowLevelMouseHook {
        fn drop(&mut self) {
            *MOUSE.lock() = None;
            tracing::info!("WH_MOUSE_LL removed");
        }
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;

    /// Non-Windows stub: [`install`](Self::install) always fails with [`WinUtilError::Unsupported`].
    pub struct LowLevelKeyboardHook {
        _private: (),
    }

    impl LowLevelKeyboardHook {
        pub fn install(_filter: KeyFilter) -> Result<Self> {
            Err(WinUtilError::Unsupported)
        }

        pub fn with_blocked(_combos: Vec<BlockedCombo>) -> Result<Self> {
            Err(WinUtilError::Unsupported)
        }

        pub fn set_filter(&self, _filter: KeyFilter) {}

        pub fn is_installed(&self) -> bool {
            false
        }

        pub fn check(&mut self) -> Result<bool> {
            Err(WinUtilError::Unsupported)
        }
    }

    /// Non-Windows stub: [`install`](Self::install) always fails with [`WinUtilError::Unsupported`].
    pub struct LowLevelMouseHook {
        _private: (),
    }

    impl LowLevelMouseHook {
        pub fn install(_filter: MouseFilter) -> Result<Self> {
            Err(WinUtilError::Unsupported)
        }

        pub fn block_edges(_bounds: Rect, _margin: i32, _corners_only: bool) -> Result<Self> {
            Err(WinUtilError::Unsupported)
        }

        pub fn set_filter(&self, _filter: MouseFilter) {}

        pub fn is_installed(&self) -> bool {
            false
        }
    }
}

pub use imp::{LowLevelKeyboardHook, LowLevelMouseHook};

#[cfg(test)]
mod tests {
    use super::*;

    fn ev(vk: u32, ctrl: bool, alt: bool, shift: bool, win: bool) -> KeyEvent {
        KeyEvent {
            vk,
            scan: 0,
            flags: 0,
            alt,
            ctrl,
            shift,
            win,
            key_up: false,
        }
    }

    #[test]
    fn parses_documented_forms() {
        let cases: &[(&str, BlockedCombo)] = &[
            (
                "Ctrl+Alt+Del",
                BlockedCombo {
                    ctrl: true,
                    alt: true,
                    key: Some(vk::DELETE),
                    ..Default::default()
                },
            ),
            (
                "Alt+Tab",
                BlockedCombo {
                    alt: true,
                    key: Some(vk::TAB),
                    ..Default::default()
                },
            ),
            (
                "Win",
                BlockedCombo {
                    win: true,
                    ..Default::default()
                },
            ),
            (
                "Alt+F4",
                BlockedCombo {
                    alt: true,
                    key: Some(vk::F1 + 3),
                    ..Default::default()
                },
            ),
            (
                "Ctrl+Shift+Esc",
                BlockedCombo {
                    ctrl: true,
                    shift: true,
                    key: Some(vk::ESCAPE),
                    ..Default::default()
                },
            ),
            (
                "Ctrl+Esc",
                BlockedCombo {
                    ctrl: true,
                    key: Some(vk::ESCAPE),
                    ..Default::default()
                },
            ),
            (
                "Win+D",
                BlockedCombo {
                    win: true,
                    key: Some(u32::from(b'D')),
                    ..Default::default()
                },
            ),
            (
                "win + r",
                BlockedCombo {
                    win: true,
                    key: Some(u32::from(b'R')),
                    ..Default::default()
                },
            ),
            (
                "Win+L",
                BlockedCombo {
                    win: true,
                    key: Some(u32::from(b'L')),
                    ..Default::default()
                },
            ),
            (
                "Alt+Esc",
                BlockedCombo {
                    alt: true,
                    key: Some(vk::ESCAPE),
                    ..Default::default()
                },
            ),
            (
                "F1",
                BlockedCombo {
                    key: Some(vk::F1),
                    ..Default::default()
                },
            ),
            (
                "f24",
                BlockedCombo {
                    key: Some(vk::F24),
                    ..Default::default()
                },
            ),
            (
                "PrintScreen",
                BlockedCombo {
                    key: Some(vk::SNAPSHOT),
                    ..Default::default()
                },
            ),
            (
                "Ctrl+Alt+Shift+F12",
                BlockedCombo {
                    ctrl: true,
                    alt: true,
                    shift: true,
                    key: Some(vk::F1 + 11),
                    ..Default::default()
                },
            ),
            (
                "Ctrl+Alt+Delete",
                BlockedCombo {
                    ctrl: true,
                    alt: true,
                    key: Some(vk::DELETE),
                    ..Default::default()
                },
            ),
            (
                "Vk0x5D",
                BlockedCombo {
                    key: Some(vk::APPS),
                    ..Default::default()
                },
            ),
        ];
        for (text, expected) in cases {
            let parsed = BlockedCombo::parse(text).unwrap_or_else(|e| panic!("{text}: {e}"));
            assert_eq!(&parsed, expected, "{text}");
            // Display round-trips through the parser.
            assert_eq!(
                BlockedCombo::parse(&parsed.to_string()).unwrap(),
                parsed,
                "{text} → {parsed}"
            );
        }
        assert_eq!(
            BlockedCombo::parse("Ctrl+Alt+Del").unwrap().to_string(),
            "Ctrl+Alt+Del"
        );
        assert_eq!(BlockedCombo::parse("Win+D").unwrap().to_string(), "Win+D");
        assert_eq!(BlockedCombo::parse("f4").unwrap().to_string(), "F4");
        assert!(BlockedCombo::parse("Ctrl+Alt+Del")
            .unwrap()
            .is_secure_attention());
        assert!(!BlockedCombo::parse("Alt+Tab")
            .unwrap()
            .is_secure_attention());
    }

    #[test]
    fn rejects_malformed() {
        for bad in [
            "",
            "+",
            "Ctrl+",
            "Ctrl+Foo",
            "Alt+Tab+Esc",
            "F25",
            "Vk0x00",
            "Hyper+X",
        ] {
            assert!(
                matches!(BlockedCombo::parse(bad), Err(WinUtilError::Invalid(_))),
                "{bad}"
            );
        }
        assert!(BlockedCombo::parse_all(&["Alt+Tab", "Nope"]).is_err());
        assert_eq!(
            BlockedCombo::parse_all(&["Alt+Tab", "Win"]).unwrap().len(),
            2
        );
        assert_eq!(BlockedCombo::kiosk_defaults().len(), KIOSK_DEFAULTS.len());
    }

    #[test]
    fn matching_is_superset_on_modifiers() {
        let alt_tab = BlockedCombo::parse("Alt+Tab").unwrap();
        assert!(alt_tab.matches(&ev(vk::TAB, false, true, false, false)));
        assert!(
            alt_tab.matches(&ev(vk::TAB, false, true, true, false)),
            "Alt+Shift+Tab is also a switcher"
        );
        assert!(!alt_tab.matches(&ev(vk::TAB, false, false, false, false)));
        assert!(!alt_tab.matches(&ev(vk::ESCAPE, false, true, false, false)));

        let win = BlockedCombo::parse("Win").unwrap();
        assert!(win.matches(&ev(vk::LWIN, false, false, false, true)));
        assert!(win.matches(&ev(vk::RWIN, false, false, false, true)));
        assert!(!win.matches(&ev(vk::LCONTROL, true, false, false, false)));
        assert!(
            !win.matches(&ev(u32::from(b'D'), false, false, false, true)),
            "Win+D is a separate combo"
        );

        let f1 = BlockedCombo::parse("F1").unwrap();
        assert!(f1.matches(&ev(vk::F1, true, false, false, false)));

        let combos = BlockedCombo::kiosk_defaults();
        assert!(
            BlockedCombo::any_matches(&combos, &ev(vk::ESCAPE, true, false, true, false)),
            "Ctrl+Shift+Esc"
        );
        assert!(!BlockedCombo::any_matches(
            &combos,
            &ev(u32::from(b'A'), false, false, false, false)
        ));

        let filter = block_combos(combos);
        assert_eq!(
            filter(&ev(vk::SNAPSHOT, false, false, false, false)),
            HookAction::Block
        );
        assert_eq!(
            filter(&ev(vk::SPACE, false, false, false, false)),
            HookAction::Pass
        );
    }

    #[test]
    fn edge_blocker_geometry() {
        let bounds = Rect::from_size(0, 0, 1920, 1080);
        let mouse = |x, y| MouseEvent {
            x,
            y,
            message: 0x0200,
            data: 0,
            flags: 0,
        };
        let corners = edge_blocker(bounds, 4, true);
        assert_eq!(corners(&mouse(0, 0)), HookAction::Block);
        assert_eq!(corners(&mouse(1919, 1079)), HookAction::Block);
        assert_eq!(corners(&mouse(960, 0)), HookAction::Pass);
        let edges = edge_blocker(bounds, 4, false);
        assert_eq!(edges(&mouse(960, 0)), HookAction::Block);
        assert_eq!(edges(&mouse(960, 540)), HookAction::Pass);
        assert!(mouse(0, 0).is_move());
        assert!(MouseEvent {
            message: 0x0201,
            ..mouse(0, 0)
        }
        .is_button());
        assert!(MouseEvent {
            message: 0x020A,
            ..mouse(0, 0)
        }
        .is_wheel());
    }

    #[test]
    fn key_names() {
        assert_eq!(key_name(vk::DELETE), "Del");
        assert_eq!(key_name(vk::F1 + 9), "F10");
        assert_eq!(key_name(u32::from(b'Q')), "Q");
        assert_eq!(key_name(0xBA), "Vk0xBA");
        assert!(KeyEvent {
            flags: llkhf::INJECTED,
            ..ev(1, false, false, false, false)
        }
        .injected());
    }

    /// The hook as it runs: Windows' key state follows the presses that were not swallowed.
    #[derive(Default)]
    struct Keyboard {
        mods: Modifiers,
        windows: std::collections::HashSet<u32>,
        now_ms: u32,
    }

    impl Keyboard {
        fn key(&mut self, vk: u32, key_up: bool, action: HookAction) -> Modifiers {
            self.now_ms = self.now_ms.wrapping_add(50);
            let windows = &self.windows;
            self.mods
                .event(vk, key_up, self.now_ms, |k| windows.contains(&k));
            let seen = self.mods;
            self.mods.filtered(vk, key_up, self.now_ms, action);
            if action == HookAction::Pass {
                if key_up {
                    self.windows.remove(&vk);
                } else {
                    self.windows.insert(vk);
                }
            }
            seen
        }
    }

    const A: u32 = 0x41;

    #[test]
    fn each_side_of_a_modifier_is_held_on_its_own() {
        let mut kb = Keyboard::default();
        kb.key(vk::LSHIFT, false, HookAction::Pass);
        kb.key(vk::RSHIFT, false, HookAction::Pass);
        kb.key(vk::LSHIFT, true, HookAction::Pass);
        assert!(
            kb.key(A, false, HookAction::Pass)
                .holds(ModifierKind::Shift),
            "the right one is still held"
        );
        kb.key(vk::RSHIFT, true, HookAction::Pass);
        assert!(!kb
            .key(A, false, HookAction::Pass)
            .holds(ModifierKind::Shift));
    }

    #[test]
    fn a_release_the_hook_missed_does_not_leave_the_key_held() {
        // Ctrl+Alt+Del: the presses are seen, the releases happen on the secure desktop.
        let mut kb = Keyboard::default();
        kb.key(vk::LCONTROL, false, HookAction::Pass);
        kb.key(vk::LMENU, false, HookAction::Pass);
        assert!(kb.key(A, false, HookAction::Pass).holds(ModifierKind::Alt));
        kb.windows.clear();
        let seen = kb.key(A, false, HookAction::Pass);
        assert!(!seen.holds(ModifierKind::Ctrl) && !seen.holds(ModifierKind::Alt));
        // And a press missed while no hook was installed is found.
        kb.windows.insert(vk::RCONTROL);
        assert!(kb.key(A, false, HookAction::Pass).holds(ModifierKind::Ctrl));
    }

    #[test]
    fn a_swallowed_modifier_counts_as_held_although_windows_never_saw_it() {
        // Lock-all: the admin exit chord has to be recognised from swallowed keys.
        let mut kb = Keyboard::default();
        for vk in [vk::LCONTROL, vk::LMENU, vk::LSHIFT] {
            kb.key(vk, false, HookAction::Block);
        }
        let seen = kb.key(vk::F1 + 11, false, HookAction::Block);
        assert!(
            seen.holds(ModifierKind::Ctrl)
                && seen.holds(ModifierKind::Alt)
                && seen.holds(ModifierKind::Shift)
        );
        // Its release was missed: it does not stay held for good.
        kb.now_ms = kb.now_ms.wrapping_add(SWALLOWED_HOLD_MS);
        assert!(!kb.key(A, false, HookAction::Pass).holds(ModifierKind::Ctrl));
    }

    #[test]
    fn a_dropped_hook_is_noticed_from_keys_it_never_saw() {
        let mut health = HookHealth::default();
        assert!(!health.is_gone(&[]));
        // The player types into a hook that is gone: some checks find a key down, some do not.
        assert!(!health.is_gone(&[A]));
        assert!(!health.is_gone(&[]));
        assert!(!health.is_gone(&[A + 1]));
        assert!(health.is_gone(&[A]));
        // Then the new one gets its time.
        for _ in 0..REST_CHECKS {
            assert!(!health.is_gone(&[A]));
        }
    }

    #[test]
    fn a_working_hook_is_never_taken_for_gone() {
        let mut health = HookHealth::default();
        // Held since before the installation, then for minutes without an event (another key ended its
        // auto-repeat).
        health.installed(&[vk::LSHIFT]);
        health.event(A, false);
        for _ in 0..100 {
            assert!(!health.is_gone(&[vk::LSHIFT, A]));
        }
        // One press lost to a late answer, typing goes on.
        for _ in 0..100 {
            assert!(!health.is_gone(&[A + 2]));
            health.event(A, true);
        }
        // Mouse buttons and side-less modifiers are down behind the hook's back by nature.
        assert!(
            HookHealth::keys().all(|vk| vk >= vk::BACK && !(vk::SHIFT..=vk::MENU).contains(&vk))
        );
    }
}
