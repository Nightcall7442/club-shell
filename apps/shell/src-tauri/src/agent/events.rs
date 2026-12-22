//! Agent → webview fan-out (`TAURI_COMMANDS.md` §3): every IPC event becomes the Tauri event
//! `agent://<name>` (the IPC name with `.` → `:`, see [`agent_event_name`]) with the same payload,
//! pipe state changes become `kiosk://connectivity`, and a few events also update [`AppState`]
//! caches / the kiosk seam before they are forwarded.

use std::sync::Arc;
use std::time::{Duration, Instant};

use clubshell_protocol::commands::names::events as ev;
use clubshell_protocol::commands::{names, AuthStatusResponse, GamesRunningResponse};
use clubshell_protocol::events::{
    ConnectivityEvent, GameStateChanged, ShellCommand, ShellCommandKind,
};
use clubshell_protocol::games::RunningGame;
use clubshell_protocol::ipc::IpcEnvelope;
use clubshell_protocol::session::Session;
use parking_lot::Mutex;
use serde_json::Value;
use tauri::{AppHandle, Emitter};
use tokio::sync::broadcast::error::RecvError;

use super::ConnectivityStatus;
use crate::state::AppState;

/// Minimum interval between two forwarded `sys.metrics` events.
pub const METRICS_MIN_INTERVAL: Duration = Duration::from_secs(1);

/// Tauri event name for an IPC event name: `agent://` and the IPC name with `.` → `:`
/// (`sys.readinessChanged` → `agent://sys:readinessChanged`). Tauri 2 takes only letters, digits,
/// `-`, `/`, `:` and `_` in an event name and refuses to emit any other, so with the dot no agent
/// event ever reached the webview (SHELL_CHANGES 88). The webview maps the name the same way
/// (`wireEventName` in `apps/shell/src/lib/tauri.ts`).
pub fn agent_event_name(ipc_name: &str) -> String {
    format!("agent://{}", ipc_name.replace('.', ":"))
}

/// `kiosk://connectivity` event name.
pub const CONNECTIVITY_EVENT: &str = "kiosk://connectivity";

/// Background task: `state.agent.events()` + `state.agent.state()` → webview events.
pub struct EventForwarder;

impl EventForwarder {
    /// Spawns the forwarder on the Tauri runtime. `state` must be the same handle that was passed to
    /// `tauri::Builder::manage`. The task ends when the agent's event channel closes.
    pub fn spawn(app: AppHandle, state: AppState) -> tauri::async_runtime::JoinHandle<()> {
        tauri::async_runtime::spawn(async move {
            let mut events = state.agent.events();
            let mut link = state.agent.state();
            let mut filter = EventFilter::default();
            let lock = Arc::new(LockSync::default());
            // Publish the current pipe state once so a late-listening webview still learns it.
            let status = link.borrow_and_update().clone();
            if status.is_connected() {
                resync(&state, &lock);
            }
            emit_connectivity(&app, &status);
            loop {
                tokio::select! {
                    next = events.recv() => match next {
                        Ok(env) => forward(&app, &state, &mut filter, &lock, env),
                        Err(RecvError::Lagged(n)) => {
                            // A lock, an unlock or a game's exit may be among the lost ones.
                            tracing::warn!(skipped = n, "webview event forwarding lagged; asking the agent again");
                            resync(&state, &lock);
                        }
                        Err(RecvError::Closed) => break,
                    },
                    changed = link.changed() => {
                        if changed.is_err() {
                            break;
                        }
                        let status = link.borrow_and_update().clone();
                        if status.is_connected() {
                            resync(&state, &lock);
                        }
                        emit_connectivity(&app, &status);
                    }
                }
            }
            tracing::info!("event forwarder stopped");
        })
    }
}

/// Per-event rate limiting state.
#[derive(Default)]
struct EventFilter {
    last_metrics: Option<Instant>,
}

impl EventFilter {
    /// `true` when a `sys.metrics` event may be forwarded now.
    fn allow_metrics(&mut self) -> bool {
        let now = Instant::now();
        if self
            .last_metrics
            .is_some_and(|t| now.duration_since(t) < METRICS_MIN_INTERVAL)
        {
            return false;
        }
        self.last_metrics = Some(now);
        true
    }
}

/// The native lock as the Agent wants it: the last `shell.command{lock|unlock}`, or the state it
/// reports when asked. An answer is dropped when a command came after the question: the command is
/// newer.
#[derive(Default)]
struct LockSync {
    commands: Mutex<u64>,
}

impl LockSync {
    fn asked(&self) -> u64 {
        *self.commands.lock()
    }

    fn command(&self, state: &AppState, locked: bool) {
        let mut commands = self.commands.lock();
        *commands += 1;
        state.kiosk().set_locked(locked);
    }

    fn answer(&self, state: &AppState, asked: u64, locked: bool) {
        let commands = self.commands.lock();
        if *commands == asked {
            state.kiosk().set_locked(locked);
        }
    }
}

/// What the Agent's events would have told, asked again: they are lost while no Shell is connected
/// (a crash, an update, an Agent restart) and when the forwarder lags.
fn resync(state: &AppState, lock: &Arc<LockSync>) {
    restore_game_mode(state);
    if state.config.kiosk.overlay_on_lock {
        let (state, lock) = (state.clone(), Arc::clone(lock));
        tauri::async_runtime::spawn(async move { restore_lock(&state, &lock).await });
    }
}

/// Seals or opens the PC as `auth.status.kioskLocked` says. Without it a Shell that restarted under a
/// lock came up open, and one that missed the unlock stayed sealed. Absent (an older Agent, or one
/// that has seen no lock or unlock): unchanged.
async fn restore_lock(state: &AppState, lock: &LockSync) {
    let asked = lock.asked();
    match state
        .agent
        .request::<_, AuthStatusResponse>(names::auth::STATUS, &())
        .await
    {
        Ok(status) => {
            if let Some(locked) = status.kiosk_locked {
                lock.answer(state, asked, locked);
            }
        }
        Err(e) => {
            tracing::warn!(error = %e, "auth.status after hello failed; the kiosk lock is unchanged")
        }
    }
}

/// After every hello (a Shell that started or reconnected while a game runs: crash, update, the
/// Agent's heartbeat watchdog, an Agent restart) the Shell asks the Agent what runs and restores
/// game mode with those games' pids allowed. Without it the new Shell started with game mode off and
/// its foreground guard minimized the game every few seconds (D-99).
fn restore_game_mode(state: &AppState) {
    let state = state.clone();
    tauri::async_runtime::spawn(async move {
        match state
            .agent
            .request::<_, GamesRunningResponse>(names::games::RUNNING, &())
            .await
        {
            Ok(resp) => {
                log_reconcile(&resp.items);
                state.games_reconcile(&resp.items);
            }
            Err(e) => {
                tracing::warn!(error = %e, "games.running after hello failed; game mode unchanged")
            }
        }
    });
}

fn log_reconcile(items: &[RunningGame]) {
    if !items.is_empty() {
        let pids: Vec<i32> = items.iter().map(|g| g.pid).collect();
        tracing::info!(
            count = items.len(),
            ?pids,
            "games running at hello: game mode restored"
        );
    }
}

fn emit_connectivity(app: &AppHandle, status: &ConnectivityStatus) {
    if let Err(e) = app.emit(CONNECTIVITY_EVENT, status) {
        tracing::warn!(error = %e, "cannot emit kiosk://connectivity");
    }
}

/// Applies the side effects of one Agent event and forwards it as `agent://<name>`.
fn forward(
    app: &AppHandle,
    state: &AppState,
    filter: &mut EventFilter,
    lock: &LockSync,
    env: IpcEnvelope,
) {
    if !ev::ALL.contains(&env.name.as_str()) {
        tracing::debug!(name = %env.name, "unknown agent event ignored");
        return;
    }
    let payload = env.payload.unwrap_or(Value::Null);
    match env.name.as_str() {
        ev::SESSION_UPDATED => match serde_json::from_value::<Session>(payload.clone()) {
            Ok(session) => state.set_session(Some(session)),
            Err(e) => tracing::warn!(error = %e, "session.updated payload not a Session"),
        },
        ev::SESSION_ENDED => {
            state.set_session(None);
            state.games_clear();
        }
        ev::AUTH_EXPIRED => {
            state.set_user(None);
            state.set_session(None);
            state.clear_admin_unlock();
        }
        ev::SYS_CONNECTIVITY => {
            match serde_json::from_value::<ConnectivityEvent>(payload.clone()) {
                Ok(connectivity) => {
                    let _ = state.connectivity.send_replace(Some(connectivity));
                }
                Err(e) => tracing::warn!(error = %e, "sys.connectivity payload malformed"),
            }
        }
        ev::SYS_METRICS => {
            if !filter.allow_metrics() {
                return;
            }
        }
        ev::GAME_STATE_CHANGED => match serde_json::from_value::<GameStateChanged>(payload.clone())
        {
            Ok(change) => {
                // One game exiting ends game mode only when no other game runs (D-99).
                state.game_state_changed(&change);
                tracing::info!(game = %change.title, state = %change.state, pid = ?change.pid, exit_code = ?change.exit_code, "game state changed");
            }
            Err(e) => tracing::warn!(error = %e, "game.stateChanged payload malformed"),
        },
        ev::SHELL_COMMAND => match serde_json::from_value::<ShellCommand>(payload.clone()) {
            Ok(command) => {
                tracing::info!(command = %command.command, id = %command.command_id, "shell command");
                if state.config.kiosk.overlay_on_lock {
                    match command.command {
                        ShellCommandKind::Lock => lock.command(state, true),
                        ShellCommandKind::Unlock => lock.command(state, false),
                        _ => {}
                    }
                }
            }
            Err(e) => tracing::warn!(error = %e, "shell.command payload malformed"),
        },
        _ => {}
    }
    if let Err(e) = app.emit(&agent_event_name(&env.name), payload) {
        tracing::error!(name = %env.name, error = %e, "cannot emit agent event to webview");
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::agent::AgentClient;
    use crate::config::ShellConfig;
    use crate::state::KioskControl;

    #[test]
    fn metrics_are_rate_limited_to_one_per_second() {
        let mut f = EventFilter::default();
        assert!(f.allow_metrics());
        assert!(!f.allow_metrics());
        f.last_metrics = Some(Instant::now() - METRICS_MIN_INTERVAL - Duration::from_millis(1));
        assert!(f.allow_metrics());
    }

    #[derive(Default)]
    struct FakeKiosk {
        locked: Mutex<Option<bool>>,
    }

    impl KioskControl for FakeKiosk {
        fn set_locked(&self, locked: bool) {
            *self.locked.lock() = Some(locked);
        }
        fn set_game_mode(&self, _on: bool) {}
        fn shutdown(&self) {}
    }

    fn state_with_kiosk() -> (AppState, Arc<FakeKiosk>) {
        let cfg = ShellConfig::defaults();
        let state = AppState::new(cfg.clone(), AgentClient::mock(&cfg));
        let kiosk = Arc::new(FakeKiosk::default());
        state.set_kiosk(kiosk.clone());
        (state, kiosk)
    }

    #[test]
    fn the_agents_answer_sets_the_lock_unless_a_newer_command_came() {
        let (state, kiosk) = state_with_kiosk();
        let lock = LockSync::default();
        lock.answer(&state, lock.asked(), true);
        assert_eq!(*kiosk.locked.lock(), Some(true), "sealed after a restart");

        // The desk unlocks between the question and its answer.
        let asked = lock.asked();
        lock.command(&state, false);
        lock.answer(&state, asked, true);
        assert_eq!(*kiosk.locked.lock(), Some(false), "the command is newer");

        lock.answer(&state, lock.asked(), true);
        assert_eq!(*kiosk.locked.lock(), Some(true));
    }

    #[tokio::test]
    async fn an_agent_that_does_not_report_the_lock_leaves_it_alone() {
        // The mock answers `auth.status` without `kioskLocked`, as an older Agent does.
        let (state, kiosk) = state_with_kiosk();
        restore_lock(&state, &LockSync::default()).await;
        assert_eq!(*kiosk.locked.lock(), None);
    }

    /// Tauri 2's own rule for event names (`tauri::event::EventName`, not public): an `emit` with
    /// any other character fails.
    fn tauri_accepts(name: &str) -> bool {
        name.chars()
            .all(|c| c.is_alphanumeric() || matches!(c, '-' | '/' | ':' | '_'))
    }

    #[test]
    fn event_names_are_mirrored() {
        assert_eq!(
            agent_event_name(ev::SESSION_UPDATED),
            "agent://session:updated"
        );
        assert_eq!(
            agent_event_name(ev::SYS_READINESS_CHANGED),
            "agent://sys:readinessChanged"
        );
        assert_eq!(ev::ALL.len(), 23);
    }

    #[test]
    fn every_forwarded_event_name_is_one_tauri_emits() {
        for name in ev::ALL {
            let wire = agent_event_name(name);
            assert!(tauri_accepts(&wire), "{wire} would be refused by Tauri");
        }
        assert!(tauri_accepts(CONNECTIVITY_EVENT));
        assert!(!tauri_accepts("agent://sys.readinessChanged"));
    }
}
