# ClubShell — Kiosk mode

Status: descriptive. Documents the lockdown layers as implemented in `apps/shell/src-tauri/src/kiosk/*.rs`,
`crates/winutil/src/{hooks,window,input,monitor}.rs`, `src/ClubShell.Agent/Policy/*.cs`,
`src/ClubShell.Windows/Registry/PolicyRegistry.cs` and `src/ClubShell.Windows/Hooks/BlockedKeyCombos.cs`.
Configuration schemas are in `ARCHITECTURE.md` §12.2 (`shell.json → kiosk`, `idle`, `monitors`) and §12.3
(`policies.json → explorer`, `processAllowlist`, `usb`, `webFilter`, `kiosk`).

Design rule: **defence in depth, no single point of trust.** The Shell process hardens the interactive session it
runs in; the Agent (LocalSystem, session 0) hardens the OS underneath it so that a crashed or killed Shell still
leaves the player inside a locked-down account.

---

## 1. Layers

```
┌──────────────────────────────────────────────────────────────────────────────────────────────────┐
│ Player at keyboard / mouse / gamepad                                                              │
└───────────────────────────────────────────────┬──────────────────────────────────────────────────┘
                                                │ input
┌───────────────────────────────────────────────▼──────────────────────────────────────────────────┐
│ Layer 1 — Shell process (clubshell-shell.exe, kiosk user, interactive session)                    │
│  keyboard_hook.rs  WH_KEYBOARD_LL: blocked chords, hotkeys, lock-all (+ WH_MOUSE_LL), game mode   │
│  alt_tab.rs        TopmostGuard 250 ms + minimize_others                                          │
│  window_guard.rs   fullscreen borderless, close prevention, refocus, stray-window sweep 3 s        │
│  taskbar.rs        ShowWindow(SW_HIDE) / ABM_SETSTATE autohide, re-hide poll 5 s                  │
│  overlay.rs        always-on-top overlay webview (lock, ads, toasts, hud) — click-through except lock/hud │
│  multi_monitor.rs  ads windows on secondary monitors, WM_DISPLAYCHANGE                            │
│  idle_detector.rs  GetLastInputInfo ∧ ActivityFeed → kiosk://idle                                 │
│  mod.rs            clip_cursor on lock, TabTip virtual keyboard, admin mode, kiosk_exit           │
└───────────────────────────────────────────────┬──────────────────────────────────────────────────┘
                                                │ pipe (auth.hello + shell token)
┌───────────────────────────────────────────────▼──────────────────────────────────────────────────┐
│ Layer 2 — Agent policies (ClubShellAgent.exe, SYSTEM, session 0) — PolicyEnforcer + IPolicyModule │
│  ShellReplacementPolicyModule  per-user Winlogon\Shell = clubshell-shell.exe, auto-logon           │
│  ExplorerPolicyModule          HKU\<sid>\...\Policies: DisableTaskMgr, NoRun, NoWinKeys, …         │
│  ProcessAllowlistModule        deny/allow patterns, sweep + ProcessWatcher kill in kiosk session   │
│  UsbPolicyModule               USBSTOR Start=4, DeviceInstall HID class deny, eject volumes        │
│  WebFilterPolicyModule         hosts sink-hole, DNS servers per adapter, outbound IP firewall      │
└───────────────────────────────────────────────┬──────────────────────────────────────────────────┘
                                                │
┌───────────────────────────────────────────────▼──────────────────────────────────────────────────┐
│ Layer 3 — Account model: kiosk user is a plain BUILTIN\Users member with a rotating random         │
│  password, no explorer, profile wiped between sessions (SHELL_REPLACEMENT.md)                     │
└──────────────────────────────────────────────────────────────────────────────────────────────────┘
```

---

## 2. Layer 1 — Shell process hardening (`apps/shell/src-tauri/src/kiosk`)

`kiosk::spawn_all(&app, &state)` builds one `Kiosk` (`mod.rs`) owning every guard, installs it as the
`KioskControl` of `AppState` (lock / unlock / game mode / shutdown) and starts the Agent-event bridge
(`spawn_bridge`). All guards are disabled in dev mode (section 7).

### 2.1 Keyboard hook (`keyboard_hook.rs`, `crates/winutil/src/hooks.rs`)

Windows allows **one** `WH_KEYBOARD_LL` hook per process, so blocked chords, Alt+Tab, policy chords and hotkeys
all live in a single filter (`Shared::decide`) running on a dedicated hook thread with its own message pump
(`LowLevelKeyboardHook`). The filter budget is < 1 ms: atomics, one uncontended `RwLock` read, a channel send;
no logging or I/O.

Modifiers are tracked from the hook's own events, left and right apart (Windows never learns of a swallowed press),
and compared with `GetAsyncKeyState` before every other key, so a release the hook missed (`Ctrl+Alt+Del` moves the
keyboard to the secure desktop) does not leave `Ctrl` or `Alt` "held" (`Modifiers` in `crates/winutil/src/hooks.rs`).

Windows silently drops a low-level hook that answers too late too often (`LowLevelHooksTimeout`), which a game taking
every core can cause. The hook threads therefore run at `THREAD_PRIORITY_TIME_CRITICAL`, and once a second the Shell
looks for a key that is down in `GetAsyncKeyState` but that the hook never saw go down (`HookHealth`): three such checks
without a single hook event in between, and the hook is installed again (then left alone for 30 s). The mouse hook is
installed afresh for every lock and removed with it.

Decision order per key event:

| # | Check | Result |
|---|-------|--------|
| 1 | `ev.injected()` (`LLKHF_INJECTED`) | pass — remote-control input and `SendInput` are never filtered |
| 2 | key down | `ActivityFeed.touch()` (idle detector input) |
| 3 | hotkey match (`Hotkey.combo.matches`, filtered by `allowed_in_game` in game mode; `lock` and `callAdmin` only while a Shell window is in front) | emit `kiosk://hotkey{name, combo}` (250 ms debounce), block if `consume` |
| 4 | dev mode | pass |
| 5 | `lock_all` | block everything (mouse buttons/wheel too via `mouse_filter`) except the release of a modifier; while the admin PIN dialog is open and the main window has the foreground, plain typing and clicks pass (`Shared::prompt_takes`) |
| 6 | `paused` | pass |
| 7 | chord in `combos` (or `game_combos` in game mode) | block, emit `kiosk://hotkey{blocked}` at most once per second |
| 8 | otherwise | pass |

Blocked chord set = `HookPolicy::combos()`: `BlockedCombo::kiosk_defaults()` (`hooks::KIOSK_DEFAULTS`) filtered by
`shell.json → kiosk.blockAltTab` / `blockWinKey`, ∪ `alt_tab_combos()` when Alt+Tab blocking is on, ∪
`policy.explorer.blockedKeyCombos`. A policy can only **add** chords (`HookPolicy::merge_explorer` ORs the flags).

| `KIOSK_DEFAULTS` chord | Purpose | Kept in game mode? |
|------------------------|---------|--------------------|
| `Alt+Tab`, `Alt+Esc`, `Win+Tab` (+ `Ctrl+Alt+Tab` from `alt_tab_combos`) | task switching | no |
| `Ctrl+Esc`, `Win` (lone key), `Win+D`, `Win+R`, `Win+E`, `Win+I`, `Win+L` | Start menu, desktop, Run, Explorer, Settings, lock | `Win*` yes |
| `Alt+F4` | close window | no |
| `Ctrl+Shift+Esc` | Task Manager | yes |
| `PrintScreen` | screenshots | no |

`Ctrl+Alt+Del` is parsed for config compatibility (`BlockedCombo::is_secure_attention`) but silently dropped from
every set — it cannot be hooked (section 4). The Agent-side equivalent table (`BlockedKeyCombos.Default` in
`src/ClubShell.Windows/Hooks/BlockedKeyCombos.cs`) additionally lists `Alt+Space`, `Apps`, `F1`; it is what
`ExplorerPolicyModule.BlockedKeyComboNames` reports back to the server.

Hotkeys (`default_hotkeys`):

| Chord | `HotkeyKind` | Consumed | Allowed in game |
|-------|--------------|----------|-----------------|
| `shell.json → kiosk.exitHotkey` (default `Ctrl+Alt+Shift+F12`) | `exit` | yes | yes |
| `Ctrl+Alt+Shift+A` (`ADMIN_UNLOCK_CHORD`) | `exit` | yes | yes |
| `F1` (`CALL_ADMIN_CHORD`) | `callAdmin` | yes, while a Shell window is in front; otherwise it is the program's key | no |
| `Ctrl+L` (`LOCK_CHORD`) | `lock` | as `F1` | no |
| `Ctrl+Shift+H` (`HUD_CHORD`) | `hud` | yes | yes — toggles the in-game quick panel natively (`Overlay::toggle_hud`), then forwarded |
| media volume keys | `volumeUp` / `volumeDown` / `mute` | no | yes |
| `F11` (dev only) | `devFullscreen` | yes | handled natively |

### 2.2 Alt+Tab and foreground (`alt_tab.rs`)

The chords are blocked by the hook; `AltTabBlocker` owns the window side: winutil's `TopmostGuard` re-asserts
`HWND_TOPMOST` + foreground every `GUARD_INTERVAL` (250 ms) and `minimize_others` runs when the guard is
(re-)armed. Enabled by `shell.json → kiosk.topmostGuard`; **disabled while a game runs** so the guard never steals
the game's focus.

### 2.3 Window guard (`window_guard.rs`)

| Guard | Mechanism |
|-------|-----------|
| Fullscreen | borderless window sized to the primary monitor rect (`MultiMonitor::primary_rect`), entered at start and on `kiosk_set_fullscreen`. A display change re-places it with `place_window` (`SetWindowPos` with `SWP_NOACTIVATE \| SWP_NOZORDER`, nothing done when the rect is unchanged) and never toggles fullscreen — that activated the Shell under a game switching its display mode (SHELL_CHANGES 80) |
| Close prevention | `WindowEvent::CloseRequested` is cancelled unless `kiosk_exit` is in progress |
| Focus loss | after `REFOCUS_DELAY` (200 ms) `force_foreground` unless the new foreground pid is allow-listed (running game via `allow_foreground_pid`, `TabTip.exe`); emits `kiosk://focus` |
| Stray windows | every `SWEEP_INTERVAL` (3 s) `enumerate_windows` and `SW_FORCEMINIMIZE` top-level windows of non-allow-listed processes; classes in `SKIP_CLASSES` (`Shell_TrayWnd`, `Progman`, `WorkerW`, `IPTIP_Main_Window`, …) are never touched |
| Capture affinity | `set_window_display_affinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` is available but **kept off** so remote-control capture can see the Shell |
| Lock | `set_locked(true)` keeps the overlay in front and stops the sweep from fighting it |

### 2.4 Taskbar (`taskbar.rs`)

The kiosk user has no `explorer.exe`, so there is normally no taskbar. When one appears (administrator started
explorer, safe mode), `Taskbar::set_hidden(true)` uses `ShowWindow(SW_HIDE)` on the tray windows, falls back to
`SHAppBarMessage(ABM_SETSTATE, ABS_AUTOHIDE)`, re-hides every `REHIDE_INTERVAL` (5 s) and on display change, and
restores on shutdown / drop. Enabled by `kiosk.hideTaskbar ∪ policy.explorer.hideTaskbar`. The Agent's
`ExplorerPolicyModule.ApplyTaskbar` (`TaskbarController`) does the same from session 0 on a best-effort basis.

### 2.5 Overlay (`overlay.rs`)

A second, lazily created transparent webview (label `overlay`, `index.html#/overlay`) covering the whole virtual
screen. Kinds: `lock` (opaque, captures input; shown by `set_locked` when `kiosk.overlayOnLock`), `ads`,
`message` (click-through so the game keeps the mouse). Used while a game owns the primary monitor and the main
webview is hidden: `shell.command{showAds|showMessage}`, `admin.message`, `session.warning`, remote-control
indicator (`TOAST_TTL` 15 s). Every `show` broadcasts `kiosk://overlay{kind, payload}`. The lock outranks every other
kind: `Overlay` refuses to show anything over it or to hide it, until `set_locked(false)`.

### 2.6 Multi-monitor (`multi_monitor.rs`)

`EnumDisplayMonitors` enumeration, primary chosen by `shell.json → monitors.primaryIndex` (0, the default, or
an index that does not exist = the OS primary), a `WM_DISPLAYCHANGE` watcher window (`ClubShellDisplayWatch`) → `kiosk://monitorChanged`, and one
always-on-top window per secondary monitor (`ads`, `ads-2`, … = `index.html#/ads?monitor=N&mode=…`) rendering
`monitors.secondaryMode` (`black | mirror | wallpaper`). Not created in dev mode.

### 2.7 Idle (`idle_detector.rs`)

`GetLastInputInfo` polled every second, combined with the hook's `ActivityFeed` (minimum of the two, because
`GetLastInputInfo` cannot be reset by software and gamepad input is invisible to it). Stages from `shell.json →
idle`: `dimAfterSec` → `timeoutSec` → `screensaverAfterSec`; each crossing and the return to activity emit
`kiosk://idle`. Paused in game mode. `kiosk_idle_reset` touches the feed (gamepad navigation).

The Agent's session-0 `IdleDetector` (`src/ClubShell.Windows/Input/IdleDetector.cs`, adapter `IdleMonitorAdapter`)
cannot see interactive input. `power.idleShutdownMin` therefore counts from the last use the Agent knows of
(`PowerScheduler.MeasureIdle`): an open session, a signed-in player, a sign-in attempt, a staff maintenance window.

### 2.8 Lock, cursor, virtual keyboard

`KioskControl::set_locked(true)` (`shell.command{lock}`, session lock): window locked, `keyboard.set_lock_all(true)`
(keyboard + mouse buttons swallowed), cursor clipped to the primary monitor (`winutil::input::clip_cursor`), lock
overlay shown. After every `auth.hello`, and when it lagged behind the events, the Shell asks the Agent for the state
(`auth.status.kioskLocked`), so a Shell restarted under a lock comes back sealed and a missed unlock is caught up. The
Agent unlocks the PC itself on a new session; a sign-in opens only a lock left from a session that is over (time up), not the desk's lock of a free PC. Such a left lock is not reported: a Shell started after the profile reset comes up open. `kiosk_virtual_keyboard` starts `%CommonProgramFiles%\microsoft shared\ink\TabTip.exe`
(`TABTIP_RELATIVE`), allow-listed for the foreground guard, only when `policy.kiosk.allowVirtualKeyboard`.

---

## 3. Layer 2 — Agent-side policies (`src/ClubShell.Agent/Policy`)

`PolicyEnforcer.ApplyAsync(policy)` applies only the sections that differ from `Current` (plus sections that failed
last time), in registration order, and reverts in reverse (`DependencyInjection.AddPolicySubsystem`). Every module
snapshots the registry before its first write and restores it on `RevertAsync` (`RegistryPolicyOps.Apply`,
`RegistryHelper.Snapshot/Apply`). `PolicyContext(KioskUserSid, KioskSessionId)` targets the kiosk account; user-hive
writes go through `RegistryPolicyOps.WithUserHive`, which uses `HKU\<sid>` while logged on and otherwise loads
`NTUSER.DAT` under the mount name `ClubShell-Kiosk`.

| Module (`Section`) | What it writes / does | Scope |
|--------------------|-----------------------|-------|
| `ShellReplacementPolicyModule` (`shellReplacement`) | `ShellRegistry.SetCustomShell(sid, exe)` + `SetAutoLogon` (`SHELL_REPLACEMENT.md`) | kiosk user hive + HKLM Winlogon |
| `ExplorerPolicyModule` (`explorer`) | `PolicyRegistry.RulesFor(policy, sid)` HKU rules (table below), taskbar hide (best effort), resolved `BlockedKeyCombos` for the Shell | kiosk user hive |
| `ProcessAllowlistModule` (`processAllowlist`) | sweep of running processes in the kiosk WTS session + `ProcessWatcher.ProcessStarted` kills | kiosk session only, never session 0 |
| `UsbPolicyModule` (`usb`) | HKLM rules (table below) + eject of already-mounted removable volumes (`IOCTL_STORAGE_EJECT_MEDIA`) when storage is blocked | machine |
| `WebFilterPolicyModule` (`webFilter`) | `DnsFilter`: hosts-file block between `# ClubShell-BEGIN/END`, `dnsServers` on every physical adapter (the previous ones kept in `cache\dns-filter.state`, given back on revert and by `uninstall.ps1`); `FirewallRules` outbound blocks `ClubShell-WebFilter-Block-N` for the public IPv4s the blocked domains resolve to (cached 6 h) | machine |

Registry rules produced by `PolicyRegistry.RulesFor` (all `REG_DWORD` 1/0 unless noted):

| Key (below `HKU\<sid>\Software` or `HKLM\SOFTWARE`) | Value | From |
|------------------------------------------------------|-------|------|
| `Microsoft\Windows\CurrentVersion\Policies\System` | `DisableTaskMgr`, `DisableLockWorkstation`, `DisableChangePassword` | `explorer.disableTaskManager` |
| `Microsoft\Windows\CurrentVersion\Policies\Explorer` | `NoRun` | `explorer.disableRun` |
| same | `NoControlPanel`, `NoClose`, `NoLogoff` | `explorer.disableSettings` |
| same | `NoWinKeys` | `explorer.disableWinKey` |
| `HKLM\SYSTEM\CurrentControlSet\Services\USBSTOR` | `Start` = 3 (allow) / 4 (disabled) | `usb.allowStorage` |
| `HKLM\SOFTWARE\Policies\Microsoft\Windows\DeviceInstall\Restrictions` | `DenyDeviceClasses` = 0/1, `DenyDeviceClassesRetroactive` = 0, `DenyDeviceClasses\1` = HID class GUID `{745a17a0-74d3-11d0-b6fe-00a0c90f57da}` (`REG_SZ`; agents up to 1.0.34 wrote a mistyped one that blocked nothing, replaced at the next apply) or deleted. Devices already installed keep working; one plugged into another port, or a replacement keyboard or mouse, counts as new and is blocked | `usb.allowHid` |

Not registry-backed (by design, see the class remarks in `PolicyRegistry`): `hideTaskbar` (StuckRects blob is
undocumented → runtime hide), `disableAltTab` and `blockedKeyCombos` (hook only).

Process allow-list semantics (`ProcessAllowlistModule`):

| `mode` | Pattern matches (wildcards `*`/`?`, `ProcessKiller.WildcardToRegex`) | Effect |
|--------|-------------------------------------------------------------------|--------|
| `deny` | match | killed (`ProcessBlocked` event, `policyDenied` for `apps.launch` / `games.launch`) |
| `allow` | no match | killed |
| any | `ProcessKiller.SystemCritical`, the Agent and the processes it starts, every `IProtectedProcesses` pid (Shell, running games and everything in a game's job, remote-admin helpers), the children of a running game, files whose Authenticode signature verifies to an anti-cheat vendor (`ProcessAllowlistModule.AntiCheatSigners`: Epic Games / EasyAntiCheat, BattlEye, Riot, FACEIT, Even Balance, Wellbia, INCA) | never killed |
| any | an administrator's maintenance window is open (`sys.adminExit`, §6) | never killed; the session is swept again when it ends |

A pattern with a path separator (`C:\Games\*`, `*\Downloads\*.exe`) is matched against the full path, any other
(`*cheat*`, `cmd.exe`) against the image name only (SHELL_CHANGES 34): `*cheat*` no longer hits every exe in an
`EasyAntiCheat` folder, while `EasyAntiCheat.exe` itself still matches by name and is spared only by its signature or
by being a game's child.

Example deny list from `config/policies.example.json`: `cmd.exe`, `powershell.exe`, `pwsh.exe`, `regedit.exe`,
`taskmgr.exe`, `mmc.exe`, `control.exe`, `msconfig.exe`, `wscript.exe`, `cscript.exe`, `mshta.exe`, `*cheat*`,
`*inject*`.

---

## 4. What cannot be blocked

| Input | Why | Mitigation |
|-------|-----|------------|
| `Ctrl+Alt+Del` | Secure Attention Sequence, consumed by winlogon before any hook (`BlockedKeyCombos.Unblockable`) | The SAS screen only offers what policy allows: `DisableTaskMgr`, `DisableLockWorkstation`, `DisableChangePassword`, `NoLogoff` remove Task Manager, Lock, Change password and Sign out; "Switch user" is irrelevant (kiosk auto-logon, no other interactive accounts on the image). What remains is a screen the player can cancel |
| `Win+L` | dispatched below the hook chain | `DisableLockWorkstation` (written with `explorer.disableTaskManager`); the hook still swallows the chord as belt-and-braces |
| Power / reset button, unplugging | hardware | session state is persisted every tick (`ARCHITECTURE.md` §7); the Agent resumes the timer after boot; `power.idleShutdownMin` / scheduled shutdown are Agent-driven |
| Boot menu, BIOS, USB boot | firmware | set a firmware password, disable external boot, enable Secure Boot (also required by Vanguard on Windows 11 — `ANTICHEAT.md`) |
| Injected input (`SendInput`) | intentionally passed (`ev.injected()`) so remote control works | only processes in the kiosk session can inject; the allow-list kills unknown ones |
| A game's own overlays / browsers (Steam overlay, in-game web views) | they are children of an allow-listed process | `webFilter` still applies (DNS + firewall are machine-wide) |

---

## 5. Game mode relaxations

`KioskControl::set_game_mode(true)` is called when `game.stateChanged{running}` arrives; `false` on
`exited | failed | killed`. `game.stateChanged` also feeds `WindowGuard::allow_foreground_pid(pid)` and
`AllowSetForegroundWindow(pid)`.

The Agent creates the game from session 0, so Windows lets its window take the foreground only with the leave of the
foreground owner: `games_launch` calls `AllowSetForegroundWindow(ASFW_ANY)` before sending `games.launch`, while the
Shell is still in front after the click on "Play" (SHELL_CHANGES 81).

That leave is gone at the player's next input to the Shell, so the Shell also brings the game up itself
(`kiosk/front.rs`): after every `running` event with a pid (from the Shell or from the cash desk; a successor's
`running` replaces the target) it polls every 250 ms, up to 30 s, for a window of that pid the dock would list and
raises it (`open_windows::bring_to_front`). It stops once the game owns the foreground, on its `exited | failed |
killed`, or when another program took the foreground (the player went there). The log gets "game window found",
"game window brought to front ok=…", "game window not found within 30 s", other programs' windows seen meanwhile and
the foreground owner 5 s after `running`.

During a game the Shell never activates itself: `kiosk_focus` is ignored (except `user: true`, the HUD's "back to
ClubShell": the player asked, and the click counts as their input below), display changes wait for the game's end,
and entering game mode also clears tao's ALWAYS_ON_TOP flag (`set_always_on_top(false)`), which would otherwise put
`WS_EX_TOPMOST` back on its next style change. Should the Shell's window get the focus anyway (a game re-creating its
window on a display-mode change, a launcher's window closing: Windows activates the next window down, the Shell's),
the game's window is brought back — unless the Shell is locked, the HUD/lock overlay is up, or the player came to the
Shell (D-123, `kiosk/focus_policy.rs`): Alt+Tab to the Shell or the HUD's "back", a click on the Shell's own window
(a mouse button down with the cursor over the Shell the moment it is activated), or Alt held with the kiosk's switcher
off. Recent input alone never counts: 1.0.33 took any input in the last second for the player — a mouse moving over
the game, an RTS player's clicks, the `Alt` that `force_foreground` injects all reset `GetLastInputInfo` — and left
Steam or Zero Hour behind the Shell every second or two. The game is its family (the reported pid and its children),
the processes of its own folder (GenTool's `GenToolUpdater.exe`) and the launchers' helpers by image name
(`steamwebhelper.exe`, Battle.net, EA, Epic, Riot, Ubisoft, GOG, Easy Anti-Cheat): the foreground moving among them is
still the game, and a window of theirs in front is never taken over. Bringing the game back by itself — this handler
and the D-120 game watch together — happens at most 6 times a minute and not within 5 s of the player's choice; the
watch acts on a nobody's foreground only once it lasted two looks. Every foreground change during a game is logged
(`foreground during the game`: window class, title, pid, image, owner), and `focus changed during the game` names
the window and the input instead of 1.0.33's constant `pid 0`.

Programs from the "Apps" screen (SHELL_CHANGES 87) are started the same way and would stay under the Shell, its
topmost guard taking the screen back within 250 ms. `apps_launch` therefore gives `ASFW_ANY` before the request,
notes the program windows already open, hands the foreground off to the new pid like the dock (allow-list, topmost
guard paused, and tao's ALWAYS_ON_TOP flag cleared as in game mode — with only `WS_EX_TOPMOST` dropped, tao put it
back on its next style change and the program sat in front, invisible under the Shell) and, in the background, waits
up to 60 s for a window of the app's processes (the Agent's `pids`) — else a window that was not there before (a stub
launcher's child, a single-instance program handing over) — and brings it up, handing off to that window's process.
No window in 60 s ends the hand-off (Steam or Discord updating themselves took longer than the former 15 s, and their
window then came up under the Shell to be minimized by the sweep). The command answers at once.

During a hand-off the processes running from the program's own folder (its helpers, its dialogs, Steam's
`steamwebhelper.exe`) count as allow-listed too, so neither the refocus nor the sweep fights them. A check every
400 ms brings the Shell back as soon as the program is not what the player sees: its window was minimized (Windows may
leave the minimized window "in front" over a black screen), it closed, or something outside the allow-list took the
foreground.

An app that runs already is not started a second time (`apps.launch` answers `alreadyRunning`): its front-most window
is brought forward; one without a window (in the tray) is started again (`force`), which makes it show its window.
The Shell lists what runs («Запущено» on Home, on the Apps screen and in the HUD, from `games_running` +
`apps_running`) with «Перейти» (to the front) and «Закрыть» (`games_kill`, or `apps_kill`: `WM_CLOSE` to its windows,
then the Agent ends the rest). How to come back is on screen: Ctrl+Shift+H opens the HUD with "back to ClubShell", and
minimizing the program returns to the Shell.

| Guard | Normal | Game mode |
|-------|--------|-----------|
| Blocked chords | `HookPolicy::combos()` | `HookPolicy::game_combos()`: only `Win*` chords and `Ctrl+Shift+Esc`; `Alt+Tab`, `Alt+F4`, `PrintScreen` released so games and their overlays work |
| Hotkeys | all | only `allowed_in_game`: `exit`, volume keys (`callAdmin`, `lock` disabled — the Shell UI is hidden) |
| `AltTabBlocker` (topmost guard) | on (if `topmostGuard`) | off |
| `WindowGuard` refocus / sweep | on | off; game pid allow-listed |
| Idle detector | on | paused (`IdleDetector::set_paused`) |
| Display change (`WM_DISPLAYCHANGE`) | main window re-placed, overlay re-sized, taskbar re-hidden | logged at info and deferred to the end of game mode: a game switching resolution (CS 1.6, stretched 4:3) must not see the Shell move under it |
| Overlay | main webview | toasts and ads rendered by the overlay window over the game |
| `kiosk_set_guard` request | applied | remembered (`guard_wanted`) and re-applied when the game exits |

Game mode never relaxes Layer 2: process allow-list, USB, web filter and registry lockdown stay active.

---

## 6. Admin unlock

```
Admin presses exit hotkey (Ctrl+Alt+Shift+F12 or Ctrl+Alt+Shift+A)
   │ keyboard_hook: HotkeyKind::Exit → kiosk://hotkey{name:"exit"}
   ▼
React: AdminPinDialog → invoke sys_unlock_admin{pin}
   │ commands/system.rs: trims, ≤ ADMIN_PIN_MAX chars, IPC sys.unlockAdmin
   ▼
Agent SystemHandlers.UnlockAdmin: pin ≤ 32 chars, ≤ 3 failures/min (MaxUnlockAdminAttemptsPerMinute → rateLimited),
   VerifyPin(secure\admin-pin) → unauthorized{notConfigured|badPin} on failure
   success → 32 random bytes hex token, AdminTokenLifetime = 5 min
   ▼
Shell AppState.set_admin_unlock(token, expiresAt)  →  Kiosk::set_admin_mode(true) shows the tray (polled every 5 s)
   │
   ├─ kiosk_exit{adminToken, action: "explorer" | "quit"}  → Kiosk::exit: shutdown all guards, optionally spawn explorer.exe, exit(0)
   ├─ kiosk_set_guard{active}, kiosk_set_fullscreen{on}      → require has_admin_unlock()
   ├─ kiosk_reload                                            → admin unlock or dev mode
   └─ sys.reboot / sys.shutdown via the admin menu             → Agent power module
```

Notes:

- Under a lock the dialog works too: `kiosk_admin_prompt{open}` brings the main window over the lock overlay and lets
  plain typing and clicks through while it has the foreground. Nothing else opens: the blocked chords and every
  `Ctrl` / `Alt` / `Win` chord stay swallowed, the cursor stays clipped, the page behind the dialog is inert, and closing
  the dialog seals the PC again.
- The PIN is validated by the **Agent** (never by the webview) against `C:\ProgramData\ClubShell\secure\admin-pin`
  (PBKDF2, SYSTEM and Administrators only), written by `C:\Program Files\ClubShell\Agent\Install\set-admin-pin.ps1`
  (SHELL_CHANGES 65). `shell.json → kiosk.adminPinHash` is not read: the kiosk account can read `shell.json`, and a
  hash of a short PIN is guessed offline; `settings_get_shell_config` still blanks it. With no PIN file every attempt
  fails with `notConfigured`.
- `AppState::admin_token_valid` compares the cached token and its expiry; `kiosk_exit` refuses invalid or expired
  tokens with `unauthorized`.
- `kiosk_exit` first tells the Agent (`sys.adminExit` with the admin token, SHELL_CHANGES 33), which opens a
  **maintenance window** (`AdminMaintenance`, 30 min by default, at most 480): the watchdog does not relaunch the
  Shell and does not count the exit as a crash, USB storage works, and the process deny-list is not enforced, so
  `cmd`, `reg` and `powershell` run in the kiosk session. A message box on the administrator's desktop says until when.
  The window ends when it times out (the Shell comes back), when the kiosk session signs out (auto-logon brings the
  kiosk back at once — the way to hand the PC back early), when a player's session starts, when the Shell connects
  again, or when the cash desk locks the PC (SHELL_CHANGES 49). It is kept in `secure\maintenance.json` and survives an
  Agent restart in the same Windows boot (an installer, an update), never a reboot (SHELL_CHANGES 69). When it ends the USB policy is applied again and
  the deny-list sweeps the session. An older Agent answers `notFound`; the exit still happens and the watchdog
  relaunches the Shell as before. For longer work use an administrator's own account, `uninstall.ps1` or policy
  `shellReplacement.enabled=false` (`SHELL_REPLACEMENT.md` §7).
- Dev mode is always admin mode (`admin_mode: AtomicBool::new(dev)`).

### 6.0 Power on the lock screen (SHELL_CHANGES 93)

«Выключить» and «Перезагрузить» sit in the lock screen's footer while nobody is signed in, no session is open and the
desk has not locked the PC — on «Подготовка ПК…» too, so a PC that is not ready can be restarted without the PIN. Each
asks first, then `sys.shutdown` / `sys.reboot` (3 s, reason `lockScreen`). The Agent still refuses during a session
(`conflict sessionActive`) and where `agent.json → power.allowShellReboot` is off (`policyDenied`); the screen says so.
The club turns the buttons off with `features.lockScreenPower = false` (admin console «Экран игрока»; absent = on). The
server takes such a stop as planned: the Agent says goodbye with the reason `shutdown` / `reboot` (no `pcOffline` alert).

### 6.1 Staff sign-in to their own Windows account

The maintenance window above runs in the kiosk account, which is a plain user whose profile is reset: no place to install
games, launchers or programs. For that a staff member logs on the club's shared **technician account «ClubTech»** (a local
administrator the Agent creates) from the lock screen — only their PIN, no Windows password: the account's password is
random, set for one auto-logon and replaced once they are in, so nobody knows it:

```
Lock screen «Тех. пользователь» (no player signed in) → staff PIN from the admin console
   │ sys_staff_sign_in{pin} → IPC sys.staffSignIn
   ▼
Agent StaffWindowsSignIn: online, no session, auto-logon is the kiosk's
   │ POST /agents/{pcId}/staff/verify — owner always, cashier with «Обслуживание ПК» (Персонал page); staff journal
   ▼
AdminMaintenance.BeginWindowsSignIn (240 min, at most 480): Shell not restarted, USB storage and service tools allowed
LocalUserManager.EnsureTechUser(ClubTech): created if missing, Administrators, new random password
ShellRegistry.SetAutoLogon(ClubTech, password) (+ mark secure\staff-signin-autologon-paused)
2 s later WTSLogoffSession(kiosk) → Winlogon logs ClubTech on by itself
   │ ClubTech's session → attached, the kiosk's auto-logon resumed, ClubTech's password replaced, notice on the desktop
   ▼
their sign-out (or a restart) → Winlogon logs the kiosk on → Shell connects → window ends
```

- The kiosk's own sign-out does not end this window (`AdminMaintenance.OnSessionEnded` ignores it); the staff member's
  session does. The time running out, a player's session or the Shell connecting end it too.
- While nobody has signed in yet, auto-logon stays paused: the `shellReplacement` policy leaves it alone
  (`AdminMaintenance.AutoLogonPaused`). Nobody within 10 min: auto-logon resumes and the kiosk logon guard restarts the PC
  into the kiosk (`KioskLogonGuard`, at most once per 15 min; refused while someone else is signed in).
- After a reboot the window is gone; an Agent that finds the pause mark resumes auto-logon (and lets the guard restart the
  PC when the kiosk is not logged on). An Agent restarted by an installer keeps the window.
- Refusals on the lock screen: wrong PIN, «not allowed to sign in to the PCs» (the owner's mark is off), a player on the
  PC, no server connection, too many wrong PINs (the cash desk's limits, counted per PC), «the kiosk does not log on by
  itself on this PC».

---

## 7. Dev mode

`kiosk::dev_mode(config)` = `CLUBSHELL_DEV=1` (`config::env::DEV`, `ShellConfig::is_dev`) **or** a debug build
(`cfg!(debug_assertions)`); a release build ignores `CLUBSHELL_DEV` (SHELL_CHANGES 40), so dev mode is debug-only. Effects:

| Area | Dev mode behaviour |
|------|--------------------|
| Window | normal resizable 1280×800 window; `F11` toggles fullscreen natively |
| Hooks | filter installed but never blocks; hotkeys only fire while the Shell window is the foreground (`is_foreground(hwnd)`) |
| Guards | no topmost guard, no sweep, no taskbar hide, no cursor clip, no secondary-monitor windows |
| Agent | `CLUBSHELL_DEV=1` selects the mock agent (`agent/mod.rs`) — no pipe, canned IPC data; a debug build without the variable still uses the pipe |
| Admin | permanently in admin mode (tray visible, `kiosk_reload` allowed) |
| Devtools | `kiosk_open_devtools` still requires `shell.json → devtools: true` and a build with the `devtools` feature |

Frontend-only mock mode is `VITE_MOCK=1` with the Vite dev server (`http://localhost:1420`), independent of the
Rust side.

---

## 8. Recovery when the Shell dies

Owned by `ShellWatchdog` + `CrashRecovery` + `ShellLauncher` (`src/ClubShell.Agent/Watchdog`), detailed in
`SHELL_REPLACEMENT.md` §6. Summary:

| Event | Detection | Action |
|-------|-----------|--------|
| Shell process exits | `ShellLauncher.WaitForExitAsync` | `CrashRecovery.Decide`: uptime < 10 s → restart after `shell.restartDelayMs`; else immediate restart |
| ≥ `shell.maxRestartsPerMinute` crashes in 60 s | sliding window in `CrashRecovery` | **safe mode**: the kiosk stays sealed (no desktop), telemetry `shellCrashLoop`, the Shell is tried again after `shell.safeModeRetrySec` (60 s). Only with `shell.safeModeExplorer = true` (technician PCs) `ShellLauncher.LaunchExplorerAsync` drops `explorer.exe` into the kiosk session and relaunches pause until the session logs on again: on a club PC a game or mod that kills the Shell five times would otherwise get a Windows desktop |
| WebView2 process died under a live Shell | `webview_watch.rs` (`ProcessFailed`) | renderer: the page reloads in place; browser process, or a 4th renderer crash in 60 s: the Shell exits and is relaunched |
| Shell alive but never connects the pipe | `ShellWatchdog.HealthTimeout` (60 s without `IShellConnectionState.IsConnected`) | Shell stopped (WM_CLOSE, then terminate) and relaunched |
| Shell connected but silent | `PipeServer`: no `sys.ping` for `ipc.heartbeatIntervalSec × missedHeartbeatsBeforeKill` (15 s) | connection dropped, Shell terminated when `KillShellOnHeartbeatLoss` (default) → watchdog restarts |
| Kiosk session logs off / disconnects | `SessionChangeWatcher` | watchdog waits (`WaitingForSession`); auto-logon brings the session back |
| Profile reset / Shell update | `IShellRelauncher.StopAsync` | state `Suspended`; no automatic relaunch until `RelaunchAsync` |
| Agent restarts | SCM recovery | Shell is left running (`ShellLauncher.KeepShellOnAgentExit = true`, job without kill-on-close); it reconnects the pipe and re-hellos |

In safe mode the registry lockdown, allow-list, USB and web filter are still applied, and `Taskbar` re-hide logic is
inactive because the Shell is gone — the administrator sees a normal explorer desktop of a restricted user. Every
crash is appended to `C:\ProgramData\ClubShell\crash-history.json` with exit code, uptime, log tail and WER dump
path.

---

## 9. Testing checklist

Run on a real PC (not a VM) with the release build, `policies.example.json` applied and no admin unlock active.

| # | Test | Expected |
|---|------|----------|
| 1 | `Alt+Tab`, `Alt+Esc`, `Win+Tab`, `Ctrl+Alt+Tab` on the Shell | nothing; `kiosk://hotkey{blocked}` logged once per second at most |
| 2 | `Win`, `Win+R`, `Win+E`, `Win+I`, `Win+D`, `Ctrl+Esc` | nothing |
| 3 | `Ctrl+Shift+Esc` | nothing; `Ctrl+Alt+Del` shows the SAS screen without Task Manager / Lock / Sign out |
| 4 | `Alt+F4`, `PrintScreen`, `F1` (call admin), `Ctrl+L` (lock) | Shell stays; `F1` opens the call-admin dialog; `Ctrl+L` locks |
| 5 | Plug a USB stick | not mounted (`USBSTOR Start=4`); already-mounted stick ejected on policy apply |
| 6 | Plug a USB keyboard/mouse (`allowHid: true`) | works |
| 6a | With `allowHid: false`, plug a keyboard/mouse this PC has never seen, then restart with the old ones attached | the new one is not installed; the old ones work |
| 7 | Start a game; press `Alt+Tab`, `Alt+F4`, `PrintScreen` in the game | pass through to the game; `Win` and `Ctrl+Shift+Esc` still blocked |
| 8 | Game exits | Shell back in front within one sweep (≤ 3 s), guards re-armed, idle detector resumed |
| 9 | Kill `clubshell-shell.exe` from the admin panel | relaunched within `watchdogIntervalMs` + `restartDelayMs` |
| 10 | Kill it 5× within a minute | explorer fallback, `shellCrashLoop` telemetry, `crash-history.json` grows |
| 11 | Exit hotkey → wrong PIN ×3 | fourth attempt returns `rateLimited` |
| 12 | Exit hotkey → correct PIN → `kiosk_exit{explorer}` | explorer appears; Shell relaunched by the watchdog unless restarts are suspended |
| 13 | Browse to a `blockedDomains` entry by name and by IP | both fail (hosts + firewall) |
| 14 | Unplug the second monitor | `kiosk://monitorChanged`, ads window removed, primary window re-sized |
| 15 | Leave idle past `idle.timeoutSec` | `kiosk://idle{stage}` events; auto-lock when `policy.kiosk.idleTimeoutSec` / `session.autoLockOnIdleSec` |
| 16 | Remote-control session from the admin panel | injected input passes the hook, indicator toast over a running game |
| 17 | `shell.command{lock}` from the server | overlay, keyboard/mouse swallowed, cursor clipped; `unlock` restores |
| 18 | Revert policy (`shellReplacement.enabled=false`) and log the kiosk user off/on | explorer shell, no lockdown values left in `HKU\<sid>` |

---

## 10. Configuration keys

### `shell.json → kiosk` (Shell side)

| Key | Default | Consumer |
|-----|---------|----------|
| `fullscreen` | true | `WindowGuard` |
| `topmostGuard` | true | `AltTabBlocker` |
| `hideTaskbar` | true | `Taskbar` |
| `blockAltTab` | true | `HookPolicy.block_alt_tab` |
| `blockWinKey` | true | `HookPolicy.block_win_key` |
| `blockCtrlAltDel` | false | informational only (cannot be hooked) |
| `hideCursorAfterSec` | 0 | React (`apps/shell/src/main.tsx`) hides the cursor after N s without pointer movement (0 = never) |
| `overlayOnLock` | true | `set_locked` overlay |
| `gameFrontWatch` | true | D-120 game watch (`front::spawn_watch`): a game's (or its launcher's child's) window up without the foreground gets it back, as Alt+Tab twice did; `false` turns it off |
| `toastsOverExclusiveFullscreen` | false | D-120: passive toasts / ads also over a Direct3D exclusive-fullscreen game (off: chime only) |
| `allowVirtualKeyboard` | true | `kiosk_virtual_keyboard` (policy `kiosk.allowVirtualKeyboard` wins) |
| `exitHotkey` | `Ctrl+Alt+Shift+F12` | `default_hotkeys` (empty = only `Ctrl+Alt+Shift+A`) |
| `adminPinHash` | null | ignored (SHELL_CHANGES 40): the PIN is `secure\admin-pin`, set with `set-admin-pin.ps1` |
| `idle.dimAfterSec` / `timeoutSec` / `screensaverAfterSec` | 120 / 300 / 600 | `IdleDetector` stages |
| `monitors.primaryIndex` / `secondaryMode` | 0 (OS primary) / `black` | `MultiMonitor` |
| `devtools` | false | `kiosk_open_devtools` |

### `policies.json` (server side, applied by the Agent, mirrored to the Shell by `policy.changed`)

| Key | Consumer |
|-----|----------|
| `explorer.disableTaskManager`, `disableRun`, `disableSettings`, `disableWinKey` | `PolicyRegistry.RulesFor` (registry) + `HookPolicy` (Win key) |
| `explorer.hideTaskbar`, `disableAltTab`, `blockedKeyCombos` | Shell hook / taskbar (`Kiosk::update_policy`) |
| `processAllowlist.mode`, `patterns` | `ProcessAllowlistModule`, `GameLaunchService.PolicyDenies`, `GameHandlers` apps launch |
| `usb.allowStorage`, `allowHid` | `UsbPolicyModule` |
| `webFilter.*` | `WebFilterPolicyModule` |
| `kiosk.idleTimeoutSec`, `adsIntervalSec`, `allowVirtualKeyboard` | `Kiosk::apply_policy`, session auto-lock, ads scheduler |

### Environment

| Variable | Set by | Effect |
|----------|--------|--------|
| `CLUBSHELL_DEV=1` | developer | dev mode + mock agent (section 7); debug builds only |
| `CLUBSHELL_PIPE`, `CLUBSHELL_SHELL_TOKEN`, `CLUBSHELL_LOCALE` | `ShellLauncher.BuildEnvironment` | pipe name, token path, UI locale for the launched Shell; any other `CLUBSHELL_*` of the kiosk account's environment is dropped |
