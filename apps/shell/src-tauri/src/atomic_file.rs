//! Crash-safe file writes and damaged-file handling for the Shell's own files (D-124).
//!
//! A power cut right after a plain `std::fs::write` can leave an NTFS file with its new length and
//! no data (all zero bytes; seen on club PCs for the themes, `cache\media\index.json` and
//! `pending-update\shell.json`, SHELL_CHANGES 98). Every write here goes to a temporary file next to
//! the target, is flushed to the disk (`sync_all` = `FlushFileBuffers`) and then moved over the
//! target with `MoveFileExW(MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)` on Windows (a plain
//! rename elsewhere): after a crash the target is the old file or the new one, never a hole.

use std::io::Write;
use std::path::{Path, PathBuf};

/// Infix of a quarantined copy: `neon.json.corrupt-20261201T221800Z`.
pub const CORRUPT_INFIX: &str = ".corrupt-";

/// Writes `bytes` to `path` through a flushed temporary file in the same directory.
pub fn write(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
    if let Some(dir) = path.parent().filter(|d| !d.as_os_str().is_empty()) {
        std::fs::create_dir_all(dir)?;
    }
    let temp = temp_path(path);
    let result = (|| {
        let mut file = std::fs::File::create(&temp)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        replace(&temp, path)
    })();
    if result.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    result
}

/// `true` for content no ClubShell writer produces: empty, only whitespace, or any NUL byte (what a
/// power cut leaves).
pub fn looks_damaged(bytes: &[u8]) -> bool {
    bytes.contains(&0) || bytes.iter().all(u8::is_ascii_whitespace)
}

/// Moves a damaged file aside to `<path>.corrupt-<UTC time>`; returns the new path. Best effort: a
/// file the Shell may not rename (the themes are read-only for the kiosk user; the Agent writes
/// them back at its start) stays where it is.
pub fn quarantine(path: &Path) -> Option<PathBuf> {
    let stamp = chrono::Utc::now().format("%Y%m%dT%H%M%SZ");
    let mut name = path.file_name()?.to_os_string();
    name.push(format!("{CORRUPT_INFIX}{stamp}"));
    let target = path.with_file_name(name);
    match std::fs::rename(path, &target) {
        Ok(()) => Some(target),
        Err(e) => {
            tracing::debug!(path = %path.display(), error = %e, "damaged file not moved aside");
            None
        }
    }
}

fn temp_path(path: &Path) -> PathBuf {
    let mut name = path.file_name().unwrap_or_default().to_os_string();
    name.push(format!(
        ".{}.tmp",
        &uuid::Uuid::new_v4().simple().to_string()[..8]
    ));
    path.with_file_name(name)
}

#[cfg(windows)]
fn replace(from: &Path, to: &Path) -> std::io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::{
        MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
    };

    let wide = |p: &Path| -> Vec<u16> { p.as_os_str().encode_wide().chain(Some(0)).collect() };
    let (from_w, to_w) = (wide(from), wide(to));
    // SAFETY: both buffers are NUL-terminated UTF-16 strings that outlive the call.
    unsafe {
        MoveFileExW(
            PCWSTR(from_w.as_ptr()),
            PCWSTR(to_w.as_ptr()),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    }
    .map_err(|e| std::io::Error::other(e.to_string()))
}

#[cfg(not(windows))]
fn replace(from: &Path, to: &Path) -> std::io::Result<()> {
    std::fs::rename(from, to)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir(tag: &str) -> PathBuf {
        let dir =
            std::env::temp_dir().join(format!("clubshell-atomic-{tag}-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn write_replaces_the_file_and_leaves_no_temporary_file() {
        let dir = temp_dir("write");
        let file = dir.join("a.json");
        write(&file, b"{\"v\":1}").unwrap();
        write(&file, b"{\"v\":2}").unwrap();
        assert_eq!(std::fs::read(&file).unwrap(), b"{\"v\":2}");
        assert_eq!(std::fs::read_dir(&dir).unwrap().count(), 1);
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn zeros_truncation_and_blank_files_count_as_damaged() {
        assert!(looks_damaged(&[0u8; 210]));
        assert!(looks_damaged(b""));
        assert!(looks_damaged(b" \r\n"));
        assert!(looks_damaged(b"{\"a\":1}\0\0"));
        assert!(!looks_damaged(b"{\"a\":1}"));
    }

    #[test]
    fn quarantine_moves_the_file_aside() {
        let dir = temp_dir("quarantine");
        let file = dir.join("neon.json");
        std::fs::write(&file, [0u8; 16]).unwrap();
        let moved = quarantine(&file).expect("moved");
        assert!(!file.exists());
        assert!(moved
            .file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with("neon.json.corrupt-"));
        std::fs::remove_dir_all(dir).unwrap();
    }
}
