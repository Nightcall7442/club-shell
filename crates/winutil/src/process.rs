//! Process helpers: the parent of every process (`CreateToolhelp32Snapshot`) and whether a Direct3D
//! game owns the display in exclusive fullscreen (`SHQueryUserNotificationState`).
//!
//! The kiosk uses both while a game starts (D-120): a launcher (`Frozen Throne.exe`, `iCCup Launcher`)
//! starts the game (`war3.exe`) as its child, and the Shell must know that child's window is the game's
//! before the Agent reports the hand-over; and a passive toast must not cover a Direct3D 8/9 game that
//! owns the display.

use std::collections::{HashMap, HashSet};

use crate::Result;

/// The processes descending from `roots` (children, grandchildren, …, up to `depth` generations), roots
/// excluded, given `(pid, parent pid)` pairs. Pid 0 and 4 (System) are never descendants.
pub fn descendants(pairs: &[(u32, u32)], roots: &HashSet<u32>, depth: usize) -> HashSet<u32> {
    let mut children: HashMap<u32, Vec<u32>> = HashMap::new();
    for &(pid, parent) in pairs {
        if pid > 4 && pid != parent {
            children.entry(parent).or_default().push(pid);
        }
    }
    let mut out = HashSet::new();
    let mut level: Vec<u32> = roots.iter().copied().collect();
    for _ in 0..depth {
        let mut next = Vec::new();
        for parent in level {
            for &child in children.get(&parent).map(Vec::as_slice).unwrap_or_default() {
                if !roots.contains(&child) && out.insert(child) {
                    next.push(child);
                }
            }
        }
        if next.is_empty() {
            break;
        }
        level = next;
    }
    out
}

#[cfg(windows)]
mod imp {
    use super::*;

    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };
    use windows::Win32::UI::Shell::{SHQueryUserNotificationState, QUNS_RUNNING_D3D_FULL_SCREEN};

    use crate::Win32Ret;

    /// `(pid, parent pid)` of every process now.
    pub fn parents() -> Result<Vec<(u32, u32)>> {
        // SAFETY: the snapshot handle is closed before returning; `entry` is correctly sized.
        unsafe {
            let snapshot =
                CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0).ret("CreateToolhelp32Snapshot")?;
            let mut out = Vec::with_capacity(256);
            let mut entry = PROCESSENTRY32W {
                dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
                ..Default::default()
            };
            let mut more = Process32FirstW(snapshot, &mut entry).is_ok();
            while more {
                out.push((entry.th32ProcessID, entry.th32ParentProcessID));
                more = Process32NextW(snapshot, &mut entry).is_ok();
            }
            let _ = CloseHandle(snapshot);
            Ok(out)
        }
    }

    /// `Some(elevated)` of `pid`'s token, `None` when this process cannot open it or its token.
    fn token_elevation(pid: Option<u32>) -> Option<bool> {
        use windows::Win32::Foundation::{BOOL, HANDLE};
        use windows::Win32::Security::{
            GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY,
        };
        use windows::Win32::System::Threading::{
            GetCurrentProcess, OpenProcess, OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION,
        };
        // SAFETY: every handle opened here is closed before returning; the out-buffers are correctly sized.
        unsafe {
            let (process, owned) = match pid {
                None => (GetCurrentProcess(), false),
                Some(pid) => (
                    OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, BOOL::from(false), pid).ok()?,
                    true,
                ),
            };
            let mut token = HANDLE::default();
            let opened = OpenProcessToken(process, TOKEN_QUERY, &mut token).is_ok();
            if owned {
                let _ = CloseHandle(process);
            }
            if !opened {
                return None;
            }
            let mut elevation = TOKEN_ELEVATION::default();
            let mut len = 0u32;
            let ok = GetTokenInformation(
                token,
                TokenElevation,
                Some(std::ptr::from_mut(&mut elevation).cast()),
                std::mem::size_of::<TOKEN_ELEVATION>() as u32,
                &mut len,
            )
            .is_ok();
            let _ = CloseHandle(token);
            ok.then_some(elevation.TokenIsElevated != 0)
        }
    }

    /// `pid` runs above this process for User Interface Privilege Isolation: elevated while this process is not, or
    /// not openable at all (LocalSystem, another account) — raising its windows may be refused.
    pub fn runs_above_me(pid: u32) -> bool {
        match token_elevation(Some(pid)) {
            None => true,
            Some(elevated) => elevated && token_elevation(None) != Some(true),
        }
    }

    /// Image name (`war3.exe`) of `pid` from a process snapshot. Unlike `QueryFullProcessImageNameW` it needs no
    /// handle to the process: it reads the name of an elevated or LocalSystem process a standard user cannot open.
    pub fn snapshot_image_name(pid: u32) -> Option<String> {
        if pid == 0 {
            return None;
        }
        // SAFETY: the snapshot handle is closed before returning; `entry` is correctly sized.
        unsafe {
            let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0).ok()?;
            let mut entry = PROCESSENTRY32W {
                dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
                ..Default::default()
            };
            let mut found = None;
            let mut more = Process32FirstW(snapshot, &mut entry).is_ok();
            while more {
                if entry.th32ProcessID == pid {
                    let len = entry
                        .szExeFile
                        .iter()
                        .position(|&c| c == 0)
                        .unwrap_or(entry.szExeFile.len());
                    found = Some(String::from_utf16_lossy(&entry.szExeFile[..len]));
                    break;
                }
                more = Process32NextW(snapshot, &mut entry).is_ok();
            }
            let _ = CloseHandle(snapshot);
            found.filter(|name| !name.is_empty())
        }
    }

    /// A Direct3D application runs in exclusive fullscreen on this desktop (`QUNS_RUNNING_D3D_FULL_SCREEN`):
    /// it owns the display, and a window shown over it either stays unseen or knocks it out of its mode.
    pub fn d3d_exclusive_fullscreen() -> bool {
        // SAFETY: no preconditions.
        unsafe { SHQueryUserNotificationState() }
            .is_ok_and(|state| state == QUNS_RUNNING_D3D_FULL_SCREEN)
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;
    use crate::WinUtilError;

    pub fn parents() -> Result<Vec<(u32, u32)>> {
        Err(WinUtilError::Unsupported)
    }

    pub fn d3d_exclusive_fullscreen() -> bool {
        false
    }

    pub fn snapshot_image_name(_pid: u32) -> Option<String> {
        None
    }

    pub fn runs_above_me(_pid: u32) -> bool {
        false
    }
}

pub use imp::{d3d_exclusive_fullscreen, parents, runs_above_me, snapshot_image_name};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn descendants_follow_the_launcher_to_the_game() {
        // 10 = launcher, 11 = war3.exe (its child), 12 = a helper of war3, 20 = unrelated, 4 = System.
        let pairs = [(10, 1), (11, 10), (12, 11), (20, 1), (4, 0), (13, 12)];
        let roots: HashSet<u32> = [10].into_iter().collect();
        let all = descendants(&pairs, &roots, 4);
        assert_eq!(all, [11, 12, 13].into_iter().collect());
        assert_eq!(descendants(&pairs, &roots, 1), [11].into_iter().collect());
        // A root that is also a child of another root is not reported twice.
        let both: HashSet<u32> = [10, 11].into_iter().collect();
        assert_eq!(
            descendants(&pairs, &both, 4),
            [12, 13].into_iter().collect()
        );
        assert!(descendants(&pairs, &HashSet::new(), 4).is_empty());
        // A self-parented entry (pid reuse) does not loop.
        assert!(descendants(&[(7, 7)], &[7].into_iter().collect(), 4).is_empty());
    }
}
