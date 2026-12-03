//! `pc_*` commands (`TAURI_COMMANDS.md` §2.15, local, no IPC): the player's pointer settings ([`mouse`]), audio output
//! device ([`audio`]) and graphics-card vendor panel ([`gpu_panel`]), shown in Profile → Settings.
//!
//! They run in the Shell process because they belong to the player's logon session (SPI values, the vendor panel on the
//! player's desktop); the Agent lives in session 0 and can do neither. The kiosk profile is not reset between players,
//! so the club's values found at start are put back when the player leaves — `auth_logout`, `session.ended`,
//! `auth.expired` — and the vendor panel is closed ([`baseline`], [`restore_player_changes`]).
//!
//! Core Audio and app activation are COM: those calls run on a short-lived thread of their own ([`com_call`]), never on
//! Tauri's worker threads, which are not set up for COM and must not be left in an apartment.

pub mod audio;
pub mod baseline;
pub mod gpu_panel;
pub mod mouse;

use std::path::PathBuf;
use std::sync::{Arc, OnceLock};

use clubshell_protocol::commands::names::events as ev;
use clubshell_protocol::commands::{
    names, GpuPanelKind, GpuPanelState, SysGpuPanelsRequest, SysGpuPanelsResponse,
    SysOpenGpuPanelRequest, SysOpenGpuPanelResponse, SysSaveGpuBaselineRequest,
    SysSaveGpuBaselineResponse,
};
use clubshell_protocol::error::ErrorCode;
use tauri::State;
use tokio::sync::broadcast::error::RecvError;

use self::audio::{AudioDefaults, AudioOutputs};
use self::baseline::{NativeBackend, Tracker};
use self::gpu_panel::{GpuPanelInfo, GpuVendor, PanelHost};
use self::mouse::{MousePatch, MouseSettings};
use crate::kiosk::Kiosk;
use crate::state::{AppState, CmdResult, ShellError};

/// Baseline file under `%LOCALAPPDATA%` (the kiosk user can always write there).
const BASELINE_FILE: &str = r"ClubShell\pc-baseline.json";

/// Process-wide state of the `pc_*` commands.
pub struct PcRuntime {
    pub tracker: Tracker,
    pub panels: PanelHost,
}

static RUNTIME: OnceLock<PcRuntime> = OnceLock::new();

pub fn runtime() -> &'static PcRuntime {
    RUNTIME.get_or_init(|| PcRuntime {
        tracker: Tracker::new(
            Box::new(NativeBackend),
            baseline_path(),
            native::boot_unix(),
        ),
        panels: PanelHost::default(),
    })
}

fn baseline_path() -> Option<PathBuf> {
    std::env::var_os("LOCALAPPDATA")
        .filter(|v| !v.is_empty())
        .map(|dir| PathBuf::from(dir).join(BASELINE_FILE))
}

/// Called once from `setup`: remembers the club's values (or adopts the baseline a previous run left) and restores
/// them whenever the Agent reports the player gone. The reading runs in the background so a slow audio service never
/// holds the kiosk window back; a change that comes first captures the baseline itself ([`Tracker::change`]).
pub fn spawn(state: &AppState) {
    spawn_com("baseline", || runtime().tracker.start());
    let state = state.clone();
    tauri::async_runtime::spawn(async move {
        let mut events = state.agent.events();
        loop {
            match events.recv().await {
                Ok(env) if env.name == ev::SESSION_ENDED || env.name == ev::AUTH_EXPIRED => {
                    restore_player_changes(if env.name == ev::SESSION_ENDED {
                        "sessionEnded"
                    } else {
                        "authExpired"
                    });
                }
                Ok(_) => {}
                Err(RecvError::Lagged(n)) => tracing::warn!(skipped = n, "pc bridge lagged"),
                Err(RecvError::Closed) => break,
            }
        }
    });
}

/// The player left (logout, end of session): closes the vendor panel and puts the club's values back, off the
/// caller's thread. Idempotent: nothing happens when nothing changed.
pub fn restore_player_changes(reason: &'static str) {
    runtime().panels.close();
    spawn_com("restore", move || {
        runtime().tracker.restore(reason);
    });
}

// ───────────────────────────── commands ─────────────────────────────

/// Pointer and panel changes are a player's: refused without one, so the restore at logout always covers them.
fn require_player(state: &AppState) -> CmdResult<()> {
    if state.user().is_some() {
        Ok(())
    } else {
        Err(ShellError::forbidden("needs a signed-in player"))
    }
}

/// `pc_mouse_get`.
#[tauri::command]
pub async fn pc_mouse_get() -> CmdResult<MouseSettings> {
    blocking(|| {
        runtime()
            .tracker
            .read(|b| b.read_mouse())
            .map(|m| m.settings())
    })
    .await
}

/// `pc_mouse_set`: speed 1–20, double-click 200–900 ms (`validation` otherwise); returns the values now in effect.
#[tauri::command]
pub async fn pc_mouse_set(
    state: State<'_, AppState>,
    patch: MousePatch,
) -> CmdResult<MouseSettings> {
    patch.validate()?;
    require_player(&state)?;
    blocking(move || {
        runtime().tracker.change(|backend, club| {
            let current = backend.read_mouse()?;
            let next = current.patched(&patch, club.mouse.as_ref());
            if next != current {
                backend.write_mouse(&next, &current)?;
                tracing::info!(
                    speed = next.speed,
                    precision = next.settings().enhance_precision,
                    double_click_ms = next.double_click_ms,
                    "mouse settings changed"
                );
            }
            Ok(next.settings())
        })
    })
    .await
}

/// `pc_audio_outputs`: active outputs, the default one marked.
#[tauri::command]
pub async fn pc_audio_outputs() -> CmdResult<AudioOutputs> {
    com_call("audio", || {
        runtime().tracker.read(|_| audio::native::list())
    })
    .await
}

/// `pc_audio_set_output`: makes `deviceId` the default output for every role; `notFound` for an unknown or inactive
/// device, `forbidden` when this PC cannot switch (`canSwitch: false`).
#[tauri::command]
pub async fn pc_audio_set_output(
    state: State<'_, AppState>,
    device_id: String,
) -> CmdResult<AudioOutputs> {
    require_player(&state)?;
    com_call("audio", move || {
        let list = audio::native::list()?;
        let id = audio::validate_device_id(&device_id, &list.devices)?;
        if !list.can_switch {
            return Err(ShellError::forbidden(
                "the default audio device cannot be changed on this PC",
            ));
        }
        runtime().tracker.change(|backend, _| {
            let current = backend.audio_defaults()?;
            let wanted = AudioDefaults::all(&id);
            if wanted != current {
                backend.set_audio_defaults(&wanted, &current)?;
                tracing::info!(device = %id, "default audio output changed");
            }
            Ok(())
        })?;
        audio::native::list()
    })
    .await
}

/// `pc_gpu_panels`: vendor panels installed for the kiosk user (the UI matches them against `sys_hardware`'s GPUs),
/// only those the Agent lets the player open (D-127, `sys.gpuPanels` without a token: a session, the club's switch, and
/// for AMD and Intel — whose settings are not rolled back at boot — the owner's second switch). Empty when the Agent
/// refuses (no session, switched off); an Agent before D-127 is not asked.
#[tauri::command]
pub async fn pc_gpu_panels(state: State<'_, AppState>) -> CmdResult<Vec<GpuPanelInfo>> {
    let installed = blocking(|| Ok(gpu_panel::installed_here())).await?;
    let answer: CmdResult<SysGpuPanelsResponse> = state
        .agent
        .request(
            names::sys::GPU_PANELS,
            &SysGpuPanelsRequest { admin_token: None },
        )
        .await;
    match answer {
        Ok(resp) => Ok(for_players(installed, &resp.items)),
        Err(e)
            if e.code == ErrorCode::NotFound
                && e.details.as_ref().is_some_and(|d| {
                    d.get("name").and_then(|n| n.as_str()) == Some(names::sys::GPU_PANELS)
                }) =>
        {
            Ok(installed)
        }
        Err(e) => {
            tracing::debug!(code = ?e.code, "graphics panels not offered to the player");
            Ok(Vec::new())
        }
    }
}

/// The installed panels a player may open according to the Agent.
pub fn for_players(installed: Vec<GpuPanelInfo>, agent: &[GpuPanelState]) -> Vec<GpuPanelInfo> {
    installed
        .into_iter()
        .filter(|p| {
            agent
                .iter()
                .any(|a| a.kind == panel_kind(p.vendor) && a.players && a.installed)
        })
        .collect()
}

/// `sys_save_gpu_baseline` → `sys.saveGpuBaseline` (D-127): «Сохранить настройки видеокарты как стандарт ПК» of the
/// administrator menu. Needs the unexpired token from `sys_unlock_admin`.
#[tauri::command]
pub async fn sys_save_gpu_baseline(
    state: State<'_, AppState>,
    admin_token: String,
) -> CmdResult<SysSaveGpuBaselineResponse> {
    if !state.admin_token_valid(&admin_token) {
        return Err(ShellError::unauthorized("invalid or expired admin token"));
    }
    tracing::warn!("GPU settings saved as the PC's standard from the administrator menu");
    state
        .agent
        .request(
            names::sys::SAVE_GPU_BASELINE,
            &SysSaveGpuBaselineRequest { admin_token },
        )
        .await
}

/// `pc_gpu_panel_open`: `vendor` ∈ `nvidia` | `amd` | `intel`, for the player. The Agent decides first
/// (`sys.openGpuPanel` without a token, D-127): a session must be open and the club must let players open the panel
/// (`features.gpuPanel`); it lets the panel's processes past the process allow-list while it runs. Then the panel is
/// opened over the Shell ([`open_panel`]). `forbidden` without a player or while the PC is locked.
#[tauri::command]
pub async fn pc_gpu_panel_open(
    state: State<'_, AppState>,
    kiosk: State<'_, Arc<Kiosk>>,
    vendor: String,
) -> CmdResult<()> {
    let vendor = GpuVendor::parse(&vendor)
        .ok_or_else(|| ShellError::validation("vendor", "must be nvidia, amd or intel"))?;
    require_player(&state)?;
    if kiosk.is_locked() {
        return Err(ShellError::forbidden("the PC is locked"));
    }
    let allowed: CmdResult<SysOpenGpuPanelResponse> = state
        .agent
        .request(
            names::sys::OPEN_GPU_PANEL,
            &SysOpenGpuPanelRequest {
                kind: panel_kind(vendor),
                admin_token: None,
            },
        )
        .await;
    let allowed = match allowed {
        Ok(resp) => resp,
        Err(e) if is_unknown_message(&e) => {
            // An Agent before D-127: the club's switch, checked here as before.
            let settings: serde_json::Value =
                state.agent.request(names::settings::GET, &()).await?;
            if settings["features"]["gpuPanel"] != serde_json::Value::Bool(true) {
                return Err(ShellError::forbidden(
                    "the club turned the graphics panel off",
                ));
            }
            no_agent_answer(vendor)
        }
        Err(e) => {
            tracing::warn!(?vendor, code = ?e.code, "graphics panel refused by the Agent");
            return Err(e);
        }
    };
    open_panel(Arc::clone(&kiosk), vendor, &allowed, "player").await
}

/// `sys_gpu_panels` → `sys.gpuPanels` for the administrator menu (D-127): the PC's video card panels as the Agent sees
/// them (vendor from the hardware inventory, installed for the kiosk account). Needs the unexpired token from
/// `sys_unlock_admin`.
#[tauri::command]
pub async fn sys_gpu_panels(
    state: State<'_, AppState>,
    admin_token: String,
) -> CmdResult<Vec<GpuPanelState>> {
    if !state.admin_token_valid(&admin_token) {
        return Err(ShellError::unauthorized("invalid or expired admin token"));
    }
    let resp: SysGpuPanelsResponse = state
        .agent
        .request(
            names::sys::GPU_PANELS,
            &SysGpuPanelsRequest {
                admin_token: Some(admin_token),
            },
        )
        .await?;
    Ok(resp.items)
}

/// `sys_open_gpu_panel` → `sys.openGpuPanel` with the admin token (D-127: «Панель NVIDIA» / «Настройки AMD» of the
/// administrator menu), then the panel over the Shell ([`open_panel`]); no player needed, the lock screen included.
#[tauri::command]
pub async fn sys_open_gpu_panel(
    state: State<'_, AppState>,
    kiosk: State<'_, Arc<Kiosk>>,
    admin_token: String,
    vendor: String,
) -> CmdResult<SysOpenGpuPanelResponse> {
    let vendor = GpuVendor::parse(&vendor)
        .ok_or_else(|| ShellError::validation("vendor", "must be nvidia, amd or intel"))?;
    if !state.admin_token_valid(&admin_token) {
        tracing::warn!("sys_open_gpu_panel rejected: invalid or expired admin token");
        return Err(ShellError::unauthorized("invalid or expired admin token"));
    }
    let resp: SysOpenGpuPanelResponse = state
        .agent
        .request(
            names::sys::OPEN_GPU_PANEL,
            &SysOpenGpuPanelRequest {
                kind: panel_kind(vendor),
                admin_token: Some(admin_token),
            },
        )
        .await?;
    open_panel(Arc::clone(&kiosk), vendor, &resp, "administrator").await?;
    Ok(resp)
}

/// The wire kind of a vendor.
pub fn panel_kind(vendor: GpuVendor) -> GpuPanelKind {
    match vendor {
        GpuVendor::Nvidia => GpuPanelKind::Nvidia,
        GpuVendor::Amd => GpuPanelKind::Amd,
        GpuVendor::Intel => GpuPanelKind::Intel,
    }
}

/// The Agent does not know `sys.openGpuPanel` (`notFound` with `details.name`): it predates D-127.
pub fn is_unknown_message(e: &ShellError) -> bool {
    e.code == ErrorCode::NotFound
        && e.details.as_ref().is_some_and(|d| {
            d.get("name").and_then(|n| n.as_str()) == Some(names::sys::OPEN_GPU_PANEL)
        })
}

fn no_agent_answer(vendor: GpuVendor) -> SysOpenGpuPanelResponse {
    SysOpenGpuPanelResponse {
        kind: panel_kind(vendor),
        already_open: false,
        pids: Vec::new(),
        by_admin: false,
    }
}

/// Opens the panel the Agent allowed: the kiosk's topmost/foreground guard pauses (an approved window of another
/// process, like a program the player started: the Shell does not take the screen back while it is open), the panel
/// starts from the Shell process as the kiosk account, never elevated (a Store app through
/// `IApplicationActivationManager`, which brings a running one forward; a classic one as a child), and its windows are
/// watched: closed or minimized, the guard comes back and the Shell is on top. `notFound` when the panel is not
/// installed for the kiosk account.
async fn open_panel(
    kiosk: Arc<Kiosk>,
    vendor: GpuVendor,
    allowed: &SysOpenGpuPanelResponse,
    who: &'static str,
) -> CmdResult<()> {
    let launch = blocking(move || Ok(gpu_panel::resolve_here(vendor)))
        .await?
        .ok_or_else(|| ShellError::not_found("graphics panel"))?;
    let running: Vec<u32> = allowed
        .pids
        .iter()
        .filter_map(|&p| u32::try_from(p).ok())
        .collect();
    tracing::info!(?vendor, who, ?launch, ?running, "graphics panel opening");
    kiosk.begin_external_window();
    match com_call("gpu-panel", move || gpu_panel::native::launch(&launch)).await {
        Ok(pid) => {
            runtime().panels.opened(Arc::clone(&kiosk), vendor, pid);
            for pid in running {
                runtime().panels.add_pid(pid);
            }
            Ok(())
        }
        Err(e) => {
            tracing::warn!(?vendor, who, error = %e, "graphics panel did not start");
            runtime().panels.launch_failed(&kiosk);
            Err(e)
        }
    }
}

// ───────────────────────────── threads ─────────────────────────────

async fn blocking<T: Send + 'static>(
    f: impl FnOnce() -> CmdResult<T> + Send + 'static,
) -> CmdResult<T> {
    tauri::async_runtime::spawn_blocking(f)
        .await
        .map_err(|e| ShellError::internal(format!("worker failed: {e}")))?
}

/// Runs `f` on a new COM-initialised thread and awaits its result.
async fn com_call<T: Send + 'static>(
    what: &'static str,
    f: impl FnOnce() -> CmdResult<T> + Send + 'static,
) -> CmdResult<T> {
    let (tx, rx) = tokio::sync::oneshot::channel();
    std::thread::Builder::new()
        .name(format!("pc-{what}"))
        .spawn(move || {
            let _com = ComGuard::init();
            let _ = tx.send(f());
        })
        .map_err(|e| ShellError::internal(format!("cannot start the {what} thread: {e}")))?;
    rx.await
        .map_err(|_| ShellError::internal(format!("the {what} thread ended without an answer")))?
}

/// Fire-and-forget [`com_call`].
pub(crate) fn spawn_com(what: &'static str, f: impl FnOnce() + Send + 'static) {
    let spawned = std::thread::Builder::new()
        .name(format!("pc-{what}"))
        .spawn(move || {
            let _com = ComGuard::init();
            f();
        });
    if let Err(e) = spawned {
        tracing::warn!(what, error = %e, "cannot start a COM thread");
    }
}

/// COM apartment (STA) of the current thread for the guard's lifetime.
pub(crate) struct ComGuard {
    #[cfg_attr(not(windows), allow(dead_code))]
    initialized: bool,
}

#[cfg(windows)]
impl ComGuard {
    pub(crate) fn init() -> Self {
        use windows::Win32::System::Com::{
            CoInitializeEx, COINIT_APARTMENTTHREADED, COINIT_DISABLE_OLE1DDE,
        };
        // SAFETY: balanced by CoUninitialize in Drop when it succeeded (S_OK or S_FALSE).
        let hr = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE) };
        Self {
            initialized: hr.is_ok(),
        }
    }
}

#[cfg(windows)]
impl Drop for ComGuard {
    fn drop(&mut self) {
        if self.initialized {
            // SAFETY: matches the successful CoInitializeEx of this thread.
            unsafe { windows::Win32::System::Com::CoUninitialize() };
        }
    }
}

#[cfg(not(windows))]
impl ComGuard {
    pub(crate) fn init() -> Self {
        Self { initialized: false }
    }
}

#[cfg(windows)]
mod native {
    /// Boot time in Unix seconds (now − uptime).
    pub fn boot_unix() -> u64 {
        // SAFETY: no preconditions.
        let uptime_ms = unsafe { windows::Win32::System::SystemInformation::GetTickCount64() };
        super::now_unix().saturating_sub(uptime_ms / 1000)
    }
}

#[cfg(not(windows))]
mod native {
    pub fn boot_unix() -> u64 {
        0
    }
}

fn now_unix() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn state(kind: GpuPanelKind, installed: bool, players: bool) -> GpuPanelState {
        GpuPanelState {
            kind,
            installed,
            open: false,
            players,
            rolled_back: kind == GpuPanelKind::Nvidia,
        }
    }

    #[test]
    fn players_see_only_what_the_agent_lets_them_open() {
        let installed = vec![
            GpuPanelInfo {
                vendor: GpuVendor::Nvidia,
                name: "NVIDIA Control Panel",
            },
            GpuPanelInfo {
                vendor: GpuVendor::Amd,
                name: "AMD Software",
            },
        ];
        // AMD's settings are not rolled back: the owner's second switch is off.
        let agent = [
            state(GpuPanelKind::Nvidia, true, true),
            state(GpuPanelKind::Amd, true, false),
        ];
        let shown = for_players(installed.clone(), &agent);
        assert_eq!(shown.len(), 1);
        assert_eq!(shown[0].vendor, GpuVendor::Nvidia);
        // Not installed for the kiosk account as the Agent sees it, or no card of the vendor: nothing.
        assert!(for_players(
            installed.clone(),
            &[state(GpuPanelKind::Nvidia, false, true)]
        )
        .is_empty());
        assert!(for_players(installed, &[]).is_empty());
    }

    #[test]
    fn an_agent_before_d127_is_told_by_its_unknown_message() {
        let mut old = ShellError::not_found("x");
        old.details = Some(serde_json::json!({ "name": names::sys::OPEN_GPU_PANEL }));
        assert!(is_unknown_message(&old));
        assert!(!is_unknown_message(&ShellError::not_found(
            "graphics panel"
        )));
        assert_eq!(panel_kind(GpuVendor::Intel), GpuPanelKind::Intel);
        assert_eq!(panel_kind(GpuVendor::Amd), GpuPanelKind::Amd);
    }

    #[test]
    fn baseline_lives_in_local_app_data() {
        if let Some(path) = baseline_path() {
            assert!(
                path.ends_with(r"ClubShell\pc-baseline.json") || path.ends_with("pc-baseline.json")
            );
        }
        assert!(native::boot_unix() <= now_unix());
    }

    #[test]
    fn com_calls_answer_from_their_own_thread() {
        let caller = std::thread::current().id();
        let answer = tauri::async_runtime::block_on(com_call("test", move || {
            Ok(std::thread::current().id() != caller)
        }));
        assert_eq!(answer, Ok(true));
        let failed: CmdResult<()> =
            tauri::async_runtime::block_on(com_call("test", || Err(ShellError::not_found("x"))));
        assert_eq!(
            failed.unwrap_err().code,
            clubshell_protocol::error::ErrorCode::NotFound
        );
    }
}
