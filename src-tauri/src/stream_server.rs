use std::collections::HashMap;
use std::fs::File;
use std::io::{Read, Seek, SeekFrom, Write};
use std::net::{TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

pub struct MediaStreamServer {
    port: u16,
    token: String,
    next_id: AtomicU64,
    files: Arc<Mutex<HashMap<u64, PathBuf>>>,
}

impl MediaStreamServer {
    pub fn start() -> Result<Self, String> {
        let listener = TcpListener::bind("127.0.0.1:0")
            .map_err(|e| format!("Failed to bind local media server: {e}"))?;
        let port = listener
            .local_addr()
            .map_err(|e| format!("Failed to inspect local server port: {e}"))?
            .port();

        let seed = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(42);
        let token = format!("{:x}{:x}", std::process::id(), seed & 0xFFFF_FFFF_FFFF);

        let files: Arc<Mutex<HashMap<u64, PathBuf>>> = Arc::new(Mutex::new(HashMap::new()));
        let files_bg = Arc::clone(&files);
        let token_bg = token.clone();

        std::thread::spawn(move || {
            for stream in listener.incoming().flatten() {
                let files_ref = Arc::clone(&files_bg);
                let tok_ref = token_bg.clone();
                std::thread::spawn(move || {
                    handle_connection(stream, &files_ref, &tok_ref);
                });
            }
        });

        Ok(Self {
            port,
            token,
            next_id: AtomicU64::new(1),
            files,
        })
    }

    pub fn register_file(&self, path: PathBuf) -> String {
        let id = self.next_id.fetch_add(1, Ordering::Relaxed);
        let mut map = self.files.lock().unwrap();
        if map.len() > 6 {
            let min_keep = id.saturating_sub(4);
            map.retain(|&k, _| k >= min_keep);
        }
        map.insert(id, path);
        format!("http://127.0.0.1:{}/media/{}?t={}", self.port, id, self.token)
    }
}

fn mime_for_path(path: &Path) -> &'static str {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    match ext.as_str() {
        "mp4" | "m4v" | "mov" => "video/mp4",
        "mkv" | "webm" => "video/webm",
        "avi" => "video/x-msvideo",
        "ts" => "video/mp2t",
        "mp3" => "audio/mpeg",
        "wav" => "audio/wav",
        "flac" => "audio/flac",
        "m4a" => "audio/mp4",
        "aac" => "audio/aac",
        "ogg" | "opus" => "audio/ogg",
        "wma" => "audio/x-ms-wma",
        "aiff" => "audio/aiff",
        _ => "application/octet-stream",
    }
}

fn handle_connection(
    mut stream: TcpStream,
    files: &Arc<Mutex<HashMap<u64, PathBuf>>>,
    expected_token: &str,
) {
    let _ = stream.set_read_timeout(Some(Duration::from_secs(5)));
    let mut buf = [0u8; 4096];
    let n = match stream.read(&mut buf) {
        Ok(n) if n > 0 => n,
        _ => return,
    };

    let req = String::from_utf8_lossy(&buf[..n]);
    let mut lines = req.lines();
    let request_line = match lines.next() {
        Some(l) => l,
        None => return,
    };

    let mut parts = request_line.split_whitespace();
    let method = parts.next().unwrap_or("");
    let target = parts.next().unwrap_or("");

    if method != "GET" && method != "HEAD" {
        let _ = stream.write_all(b"HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\n\r\n");
        return;
    }

    let (path_part, query_part) = target.split_once('?').unwrap_or((target, ""));
    let token_ok = query_part
        .split('&')
        .any(|kv| kv == format!("t={}", expected_token));
    if !token_ok {
        let _ = stream.write_all(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
        return;
    }

    let id: u64 = match path_part.strip_prefix("/media/").and_then(|s| s.parse().ok()) {
        Some(id) => id,
        None => {
            let _ = stream.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n");
            return;
        }
    };

    let file_path = {
        let map = files.lock().unwrap();
        map.get(&id).cloned()
    };

    let file_path = match file_path {
        Some(p) => p,
        None => {
            let _ = stream.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n");
            return;
        }
    };

    let mut range_header: Option<String> = None;
    for line in lines {
        if let Some((k, v)) = line.split_once(':') {
            if k.trim().eq_ignore_ascii_case("range") {
                range_header = Some(v.trim().to_string());
                break;
            }
        }
    }

    let mut file = match File::open(&file_path) {
        Ok(f) => f,
        Err(_) => {
            let _ = stream.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n\r\n");
            return;
        }
    };

    let file_len = match file.metadata() {
        Ok(m) => m.len(),
        Err(_) => return,
    };

    let mime = mime_for_path(&file_path);
    let (status_line, start, end) = if let Some(ref rh) = range_header {
        if let Some((s, e)) = parse_byte_range(rh, file_len) {
            ("HTTP/1.1 206 Partial Content", s, e)
        } else {
            let _ = write!(
                stream,
                "HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{}\r\nContent-Length: 0\r\n\r\n",
                file_len
            );
            return;
        }
    } else {
        ("HTTP/1.1 200 OK", 0, file_len.saturating_sub(1))
    };

    let content_len = if file_len == 0 { 0 } else { end - start + 1 };

    let mut headers = format!(
        "{}\r\nContent-Type: {}\r\nAccept-Ranges: bytes\r\nContent-Length: {}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-store\r\nConnection: close\r\n",
        status_line, mime, content_len
    );
    if status_line.contains("206") {
        headers.push_str(&format!("Content-Range: bytes {}-{}/{}\r\n", start, end, file_len));
    }
    headers.push_str("\r\n");

    if stream.write_all(headers.as_bytes()).is_err() {
        return;
    }

    if method == "HEAD" || content_len == 0 {
        return;
    }

    if file.seek(SeekFrom::Start(start)).is_err() {
        return;
    }

    let mut chunk = [0u8; 262144];
    let mut remaining = content_len;
    while remaining > 0 {
        let to_read = (remaining as usize).min(chunk.len());
        match file.read(&mut chunk[..to_read]) {
            Ok(0) => break,
            Ok(read_n) => {
                if stream.write_all(&chunk[..read_n]).is_err() {
                    break;
                }
                remaining -= read_n as u64;
            }
            Err(_) => break,
        }
    }
}

fn parse_byte_range(header: &str, file_len: u64) -> Option<(u64, u64)> {
    if file_len == 0 {
        return None;
    }
    let spec = header.strip_prefix("bytes=")?.split(',').next()?.trim();
    let (s_str, e_str) = spec.split_once('-')?;

    if s_str.is_empty() {
        let suffix: u64 = e_str.parse().ok()?;
        if suffix == 0 {
            return None;
        }
        let start = file_len.saturating_sub(suffix);
        Some((start, file_len - 1))
    } else {
        let start: u64 = s_str.parse().ok()?;
        if start >= file_len {
            return None;
        }
        let end = if e_str.is_empty() {
            file_len - 1
        } else {
            e_str.parse::<u64>().ok()?.min(file_len - 1)
        };
        if end < start {
            None
        } else {
            Some((start, end))
        }
    }
}