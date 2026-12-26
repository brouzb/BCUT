use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::{SystemTime, UNIX_EPOCH};

const SESSION_PREFIX: &str = "BCUT_run_";
static SESSION_DIR: OnceLock<Mutex<Option<PathBuf>>> = OnceLock::new();
static FFMPEG_PATH: OnceLock<Option<PathBuf>> = OnceLock::new();

#[cfg(windows)]
extern "system" {
    fn OpenProcess(access: u32, inherit_handle: i32, process_id: u32) -> isize;
    fn CloseHandle(handle: isize) -> i32;
}

#[cfg(windows)]
fn is_pid_alive(pid: u32) -> bool {
    const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
    unsafe {
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if h != 0 {
            CloseHandle(h);
            true
        } else {
            false
        }
    }
}

#[cfg(not(windows))]
fn is_pid_alive(_pid: u32) -> bool {
    false
}

pub fn get_session_dir() -> PathBuf {
    let lock = SESSION_DIR.get_or_init(|| Mutex::new(None));
    let mut guard = lock.lock().unwrap();
    if let Some(ref p) = *guard {
        if p.exists() {
            return p.clone();
        }
    }

    sweep_orphan_sessions();
    let dir = std::env::temp_dir().join(format!("{}{}", SESSION_PREFIX, std::process::id()));
    let _ = fs::create_dir_all(&dir);
    *guard = Some(dir.clone());
    dir
}

pub fn sweep_orphan_sessions() {
    let temp_root = std::env::temp_dir();
    let my_pid = std::process::id();
    if let Ok(entries) = fs::read_dir(temp_root) {
        for entry in entries.flatten() {
            let name = entry.file_name();
            let name_str = name.to_string_lossy();
            if let Some(rest) = name_str.strip_prefix(SESSION_PREFIX) {
                if let Ok(pid) = rest.parse::<u32>() {
                    if pid != my_pid && !is_pid_alive(pid) {
                        let _ = fs::remove_dir_all(entry.path());
                    }
                }
            }
        }
    }
}

pub fn cleanup_session() {
    if let Some(lock) = SESSION_DIR.get() {
        let mut guard = lock.lock().unwrap();
        if let Some(dir) = guard.take() {
            let _ = fs::remove_dir_all(dir);
        }
    }
}

pub fn create_same_drive_temp_dir(preferred_parent: Option<&Path>) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() & 0xFFFF_FFFF)
        .unwrap_or(1);
    let folder = format!(".bcut_tmp_{:x}", stamp);

    if let Some(parent) = preferred_parent {
        if parent.exists() {
            let candidate = parent.join(&folder);
            if fs::create_dir_all(&candidate).is_ok() {
                return candidate;
            }
        }
    }

    let fallback = get_session_dir().join(&folder);
    let _ = fs::create_dir_all(&fallback);
    fallback
}

pub fn resolve_ffmpeg_path() -> Option<PathBuf> {
    FFMPEG_PATH
        .get_or_init(|| {
            // 1. Embedded zstd-compressed minimal ffmpeg.exe (release single-file mode)
            #[cfg(feature = "embedded-ffmpeg")]
            {
                static EMBEDDED_ZST: &[u8] = include_bytes!("../assets/ffmpeg.exe.zst");
                let target = get_session_dir().join("ffmpeg.exe");
                if let Ok(mut out) = fs::File::create(&target) {
                    if zstd::stream::copy_decode(EMBEDDED_ZST, &mut out).is_ok() {
                        return Some(target);
                    }
                }
            }

            // 2. Adjacent to executable
            if let Ok(exe) = std::env::current_exe() {
                if let Some(dir) = exe.parent() {
                    let local = dir.join("ffmpeg.exe");
                    if local.exists() {
                        return Some(local);
                    }
                }
            }

            // 3. Dev fallback (v1 folder or PATH)
            let dev_fallback = PathBuf::from(r"D:\vs-code\VideoProjects\VideoCutter\VideoCutter\ffmpeg.exe");
            if dev_fallback.exists() {
                return Some(dev_fallback);
            }

            if let Ok(path_env) = std::env::var("PATH") {
                for p in std::env::split_paths(&path_env) {
                    let cand = p.join("ffmpeg.exe");
                    if cand.exists() {
                        return Some(cand);
                    }
                }
            }

            None
        })
        .clone()
}

pub struct TempDirGuard(pub PathBuf);
impl Drop for TempDirGuard {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}