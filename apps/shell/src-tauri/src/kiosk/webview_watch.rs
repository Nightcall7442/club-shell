//! WebView2 process failures. The Shell's process, its pipe and its heartbeat all live on when a
//! WebView2 process dies, so the Agent's watchdog sees a healthy Shell while the player sees a blank
//! page. `ICoreWebView2::ProcessFailed` tells: a page whose renderer is gone is reloaded (the page
//! asks for the state of the session, the lock and the games as at any start), and without the browser
//! process no webview of the Shell comes back, so the Shell leaves and the watchdog starts a new one.
//!
//! A renderer that hangs without dying is only logged. A liveness ping from the page would not tell a
//! hung page from one Chromium throttles behind a fullscreen game.

use std::collections::VecDeque;
use std::time::{Duration, Instant};

use tauri::WebviewWindow;

/// Reloads of one webview tolerated within [`RELOAD_WINDOW`]; the next failure restarts the Shell.
pub const MAX_RELOADS: usize = 3;
pub const RELOAD_WINDOW: Duration = Duration::from_secs(60);

/// What failed, as far as the reaction differs.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[cfg_attr(not(windows), allow(dead_code))]
enum Failure {
    Browser,
    Renderer,
    /// Hung, or a helper process (GPU, utility, a frame) that WebView2 restarts itself.
    Other,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[cfg_attr(not(windows), allow(dead_code))]
enum Reaction {
    Log,
    Reload,
    RestartShell,
}

/// Recent reloads of one webview.
#[derive(Default)]
#[cfg_attr(not(windows), allow(dead_code))]
struct Reloads(VecDeque<Instant>);

#[cfg_attr(not(windows), allow(dead_code))]
impl Reloads {
    fn react(&mut self, failure: Failure, now: Instant) -> Reaction {
        match failure {
            Failure::Other => Reaction::Log,
            Failure::Browser => Reaction::RestartShell,
            Failure::Renderer => {
                self.0.retain(|&at| now.duration_since(at) < RELOAD_WINDOW);
                if self.0.len() >= MAX_RELOADS {
                    return Reaction::RestartShell;
                }
                self.0.push_back(now);
                Reaction::Reload
            }
        }
    }
}

/// Watches the WebView2 processes behind `window`; call once per webview.
#[cfg(windows)]
#[allow(unsafe_code)]
pub fn watch(window: &WebviewWindow) {
    use std::cell::RefCell;

    use tauri::Manager;
    use webview2_com::Microsoft::Web::WebView2::Win32::{
        COREWEBVIEW2_PROCESS_FAILED_KIND, COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED,
        COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED,
    };
    use webview2_com::ProcessFailedEventHandler;

    let app = window.app_handle().clone();
    let label = window.label().to_owned();
    let posted = window.with_webview(move |webview| {
        let name = label.clone();
        // The handler runs on the webview's own (UI) thread only.
        let reloads = RefCell::new(Reloads::default());
        let handler = ProcessFailedEventHandler::create(Box::new(move |core, args| {
            let mut kind = COREWEBVIEW2_PROCESS_FAILED_KIND::default();
            if let Some(args) = &args {
                // SAFETY: a COM getter writing into a local that outlives the call.
                unsafe { args.ProcessFailedKind(&mut kind) }?;
            }
            let failure = match kind {
                COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED => Failure::Browser,
                COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED => Failure::Renderer,
                _ => Failure::Other,
            };
            let reaction = reloads.borrow_mut().react(failure, Instant::now());
            tracing::error!(window = %name, kind = kind.0, ?failure, ?reaction, "webview process failed");
            match (reaction, core) {
                (Reaction::Log, _) => {}
                (Reaction::Reload, Some(core)) => {
                    // SAFETY: a COM call on the webview the event is about, on its own thread.
                    if let Err(e) = unsafe { core.Reload() } {
                        tracing::error!(window = %name, error = %e, "webview reload failed; restarting the shell");
                        restart_shell(&app);
                    }
                }
                (Reaction::Reload | Reaction::RestartShell, _) => restart_shell(&app),
            }
            Ok(())
        }));
        let mut token = 0i64;
        // SAFETY: COM calls on the controller Tauri hands out, on the webview's own (UI) thread; the
        // webview keeps its own reference to the handler.
        let outcome = unsafe {
            webview
                .controller()
                .CoreWebView2()
                .and_then(|core| core.add_ProcessFailed(&handler, &mut token))
        };
        match outcome {
            Ok(()) => tracing::debug!(window = %label, "webview process failures watched"),
            Err(e) => {
                tracing::warn!(window = %label, error = %e, "webview process failures are not watched");
            }
        }
    });
    if let Err(e) = posted {
        tracing::warn!(window = %window.label(), error = %e, "cannot reach the webview to watch its processes");
    }
}

#[cfg(not(windows))]
pub fn watch(_window: &WebviewWindow) {}

/// Leaves cleanly; the Agent's watchdog starts a new Shell. Not from inside the WebView2 event: the
/// shutdown destroys webview windows.
#[cfg(windows)]
fn restart_shell(app: &tauri::AppHandle) {
    let app = app.clone();
    tauri::async_runtime::spawn(async move { crate::shutdown(&app) });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_dead_renderer_is_reloaded_until_it_keeps_dying() {
        let mut reloads = Reloads::default();
        let t0 = Instant::now();
        for i in 0..MAX_RELOADS as u64 {
            let at = t0 + Duration::from_secs(i);
            assert_eq!(reloads.react(Failure::Renderer, at), Reaction::Reload);
        }
        let next = t0 + Duration::from_secs(10);
        assert_eq!(
            reloads.react(Failure::Renderer, next),
            Reaction::RestartShell
        );
        // A crash an hour later is a new one.
        let later = t0 + RELOAD_WINDOW + Duration::from_secs(3600);
        assert_eq!(reloads.react(Failure::Renderer, later), Reaction::Reload);
    }

    #[test]
    fn a_dead_browser_process_restarts_the_shell_and_a_helper_does_not() {
        let mut reloads = Reloads::default();
        let now = Instant::now();
        assert_eq!(reloads.react(Failure::Browser, now), Reaction::RestartShell);
        assert_eq!(reloads.react(Failure::Other, now), Reaction::Log);
    }
}
