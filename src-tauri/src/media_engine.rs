use crate::models::{ExportRequest, ExportResult, KeepSegment, WaveformResult};
use crate::workspace::{create_same_drive_temp_dir, get_session_dir, resolve_ffmpeg_path, TempDirGuard};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::time::Instant;

#[cfg(windows)]
use std::os::windows::process::CommandExt;

#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

static ACTIVE_WAVEFORM_PID: AtomicU32 = AtomicU32::new(0);
static ACTIVE_EXPORT_PID: AtomicU32 = AtomicU32::new(0);
static EXPORT_CANCELLED: AtomicBool = AtomicBool::new(false);
static PREVIEW_SEQ: AtomicU64 = AtomicU64::new(1);

#[cfg(windows)]
extern "system" {
    fn OpenProcess(access: u32, inherit_handle: i32, process_id: u32) -> isize;
    fn TerminateProcess(handle: isize, exit_code: u32) -> i32;
    fn CloseHandle(handle: isize) -> i32;
}

fn terminate_pid(pid: u32) {
    if pid == 0 {
        return;
    }
    #[cfg(windows)]
    unsafe {
        const PROCESS_TERMINATE: u32 = 0x0001;
        let h = OpenProcess(PROCESS_TERMINATE, 0, pid);
        if h != 0 {
            TerminateProcess(h, 1);
            CloseHandle(h);
        }
    }
}

pub fn cancel_waveform_scan() {
    let pid = ACTIVE_WAVEFORM_PID.swap(0, Ordering::SeqCst);
    terminate_pid(pid);
}

pub fn cancel_export() {
    EXPORT_CANCELLED.store(true, Ordering::SeqCst);
    let exp_pid = ACTIVE_EXPORT_PID.swap(0, Ordering::SeqCst);
    terminate_pid(exp_pid);
}

pub fn cancel_active_jobs() {
    cancel_waveform_scan();
    cancel_export();
}

fn ffmpeg_cmd(ffmpeg: &Path) -> Command {
    let mut cmd = Command::new(ffmpeg);
    #[cfg(windows)]
    cmd.creation_flags(CREATE_NO_WINDOW);
    cmd
}

pub fn is_audio_extension(path: &Path) -> bool {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    matches!(
        ext.as_str(),
        "mp3" | "wav" | "flac" | "m4a" | "aac" | "ogg" | "wma" | "opus" | "aiff"
    )
}

#[derive(Debug, Default)]
pub struct ProbeDetails {
    pub duration: f64,
    pub fps: f64,
    pub video_codec: String,
    pub is_hevc: bool,
    pub audio_codec: String,
    pub audio_bitrate_kbps: u32,
    pub audio_sample_rate: u32,
}

pub fn probe_media(path: &Path) -> ProbeDetails {
    let mut info = ProbeDetails {
        duration: 0.0,
        fps: 30.0,
        video_codec: String::new(),
        is_hevc: false,
        audio_codec: "aac".to_string(),
        audio_bitrate_kbps: 192,
        audio_sample_rate: 44100,
    };

    let Some(ffmpeg) = resolve_ffmpeg_path() else {
        return info;
    };

    let output = ffmpeg_cmd(&ffmpeg)
        .args(["-hide_banner", "-probesize", "2M", "-analyzeduration", "2M", "-i"])
        .arg(path)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .output();

    if let Ok(out) = output {
        let stderr = String::from_utf8_lossy(&out.stderr);
        parse_probe_stderr(&stderr, &mut info);
    }

    info
}

fn parse_probe_stderr(stderr: &str, info: &mut ProbeDetails) {
    for line in stderr.lines() {
        let trimmed = line.trim();

        if let Some(rest) = trimmed.strip_prefix("Duration:") {
            if let Some(time_str) = rest.split(',').next() {
                let parts: Vec<&str> = time_str.trim().split(':').collect();
                if parts.len() == 3 {
                    if let (Ok(h), Ok(m), Ok(s)) = (
                        parts[0].parse::<f64>(),
                        parts[1].parse::<f64>(),
                        parts[2].parse::<f64>(),
                    ) {
                        info.duration = h * 3600.0 + m * 60.0 + s;
                    }
                }
            }
        }

        if trimmed.contains("Stream #") && trimmed.contains("Video:") {
            if let Some((_, after_v)) = trimmed.split_once("Video:") {
                if let Some(codec_tok) = after_v.trim().split(|c: char| c == ' ' || c == ',' || c == '(').next() {
                    let c = codec_tok.trim().to_ascii_lowercase();
                    if !c.is_empty() {
                        info.is_hevc = c == "hevc" || c == "h265";
                        info.video_codec = c;
                    }
                }
                if let Some(fps_val) = extract_number_before(after_v, " fps") {
                    if (10.0..=240.0).contains(&fps_val) {
                        info.fps = (fps_val * 100.0).round() / 100.0;
                    }
                }
            }
        }

        if trimmed.contains("Stream #") && trimmed.contains("Audio:") {
            if let Some((_, after_a)) = trimmed.split_once("Audio:") {
                if let Some(codec_tok) = after_a.trim().split(|c: char| c == ' ' || c == ',' || c == '(').next() {
                    let c = codec_tok.trim().to_ascii_lowercase();
                    if !c.is_empty() {
                        info.audio_codec = c;
                    }
                }
                if let Some(sr) = extract_number_before(after_a, " Hz") {
                    if sr >= 8000.0 {
                        info.audio_sample_rate = sr as u32;
                    }
                }
                if let Some(br) = extract_number_before(after_a, " kb/s") {
                    if br >= 32.0 {
                        info.audio_bitrate_kbps = (br as u32).clamp(64, 512);
                    }
                }
            }
        }
    }
}

fn extract_number_before(haystack: &str, marker: &str) -> Option<f64> {
    let idx = haystack.find(marker)?;
    let prefix = haystack[..idx].trim_end();
    let num_token = prefix
        .rsplit(|c: char| !(c.is_ascii_digit() || c == '.'))
        .next()?;
    num_token.parse::<f64>().ok()
}

pub fn extract_waveform(path: &Path, peaks_per_sec: u32) -> Result<WaveformResult, String> {
    cancel_waveform_scan();
    let ffmpeg = resolve_ffmpeg_path().ok_or_else(|| "FFmpeg engine not found".to_string())?;
    let pps = peaks_per_sec.max(5);
    let sample_rate = 1000u32;
    let samples_per_bin = (sample_rate / pps).max(1) as usize;

    let mut child = ffmpeg_cmd(&ffmpeg)
        .args([
            "-hide_banner", "-loglevel", "error",
            "-probesize", "1M", "-analyzeduration", "1M",
            "-vn", "-sn", "-dn", "-i",
        ])
        .arg(path)
        .args(["-ac", "1", "-ar", "1000", "-f", "s16le", "pipe:1"])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|e| format!("Failed to start FFmpeg waveform scan: {e}"))?;

    let pid = child.id();
    ACTIVE_WAVEFORM_PID.store(pid, Ordering::SeqCst);

    let mut stdout = child.stdout.take().ok_or("Missing FFmpeg stdout pipe")?;
    let mut peaks = Vec::with_capacity(2048);
    let mut buf = [0u8; 32768];
    let mut sample_count: usize = 0;
    let mut bin_max: i32 = 0;
    let mut leftover: Option<u8> = None;

    loop {
        let n = stdout.read(&mut buf).unwrap_or(0);
        if n == 0 {
            break;
        }
        let mut offset = 0usize;
        if let Some(lo) = leftover.take() {
            let s = i16::from_le_bytes([lo, buf[0]]);
            let abs = (s as i32).abs();
            if abs > bin_max { bin_max = abs; }
            sample_count += 1;
            if sample_count >= samples_per_bin {
                peaks.push(((bin_max.min(32768) * 255) / 32768) as u8);
                bin_max = 0;
                sample_count = 0;
            }
            offset = 1;
        }

        let mut i = offset;
        while i + 1 < n {
            let s = i16::from_le_bytes([buf[i], buf[i + 1]]);
            let abs = (s as i32).abs();
            if abs > bin_max { bin_max = abs; }
            sample_count += 1;
            if sample_count >= samples_per_bin {
                peaks.push(((bin_max.min(32768) * 255) / 32768) as u8);
                bin_max = 0;
                sample_count = 0;
            }
            i += 2;
        }

        if (n - offset) % 2 == 1 {
            leftover = Some(buf[n - 1]);
        }
    }

    if sample_count > 0 {
        peaks.push(((bin_max.min(32768) * 255) / 32768) as u8);
    }

    let status = child.wait();
    let _ = ACTIVE_WAVEFORM_PID.compare_exchange(pid, 0, Ordering::SeqCst, Ordering::SeqCst);

    if let Ok(st) = status {
        if !st.success() && peaks.is_empty() {
            return Err("Waveform scan cancelled".to_string());
        }
    }

    Ok(WaveformResult {
        peaks,
        peaks_per_sec: pps,
    })
}

pub fn detect_speech_segments(
    path: &Path,
    total_duration: f64,
    noise_db: f64,
    min_silence_sec: f64,
) -> Result<Vec<KeepSegment>, String> {
    if total_duration <= 0.1 {
        return Ok(Vec::new());
    }
    let ffmpeg = resolve_ffmpeg_path().ok_or_else(|| "FFmpeg engine not found".to_string())?;
    let af = format!("silencedetect=noise={:.1}dB:d={:.2}", noise_db, min_silence_sec);

    let out = ffmpeg_cmd(&ffmpeg)
        .args(["-hide_banner", "-vn", "-sn", "-dn", "-i"])
        .arg(path)
        .args(["-af", &af, "-f", "null", "NUL"])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .output()
        .map_err(|e| format!("Silence scan failed: {e}"))?;

    let stderr = String::from_utf8_lossy(&out.stderr);
    let mut silences: Vec<(f64, f64)> = Vec::new();
    let mut cur_start: Option<f64> = None;

    for line in stderr.lines() {
        if let Some(val) = parse_after_key(line, "silence_start:") {
            cur_start = Some(val);
        } else if let Some(val) = parse_after_key(line, "silence_end:") {
            if let Some(s) = cur_start.take() {
                silences.push((s, val));
            }
        }
    }

    if let Some(s) = cur_start {
        if total_duration > s + 0.4 {
            silences.push((s, total_duration));
        }
    }

    if silences.is_empty() {
        return Ok(Vec::new());
    }

    let speech_pad = 0.12;
    let mut kept = vec![(0.0_f64, total_duration)];
    for (sil_s, sil_e) in silences {
        let cut_s = if sil_s <= 0.15 { 0.0 } else { sil_s + speech_pad };
        let cut_e = if (total_duration - sil_e) <= 0.15 {
            total_duration
        } else {
            sil_e - speech_pad
        };
        if cut_e - cut_s < 0.25 {
            continue;
        }

        let mut next = Vec::new();
        for (seg_s, seg_e) in kept {
            if cut_e <= seg_s || cut_s >= seg_e {
                next.push((seg_s, seg_e));
            } else {
                if cut_s > seg_s + 0.05 {
                    next.push((seg_s, cut_s));
                }
                if cut_e < seg_e - 0.05 {
                    next.push((cut_e, seg_e));
                }
            }
        }
        kept = next;
    }

    Ok(kept
        .into_iter()
        .filter(|(s, e)| e - s >= 0.08)
        .map(|(start, end)| KeepSegment { start, end })
        .collect())
}

fn parse_after_key(line: &str, key: &str) -> Option<f64> {
    let idx = line.find(key)?;
    let rest = line[idx + key.len()..].trim_start();
    let tok = rest.split(|c: char| c.is_whitespace() || c == '|').next()?;
    tok.parse::<f64>().ok()
}

pub fn create_compatible_preview(input_path: &Path) -> Result<(PathBuf, bool), String> {
    let ffmpeg = resolve_ffmpeg_path().ok_or_else(|| "FFmpeg engine not found".to_string())?;
    let session = get_session_dir();

    if let Ok(entries) = fs::read_dir(&session) {
        for e in entries.flatten() {
            let name = e.file_name();
            if name.to_string_lossy().starts_with("preview_") {
                let _ = fs::remove_file(e.path());
            }
        }
    }

    let probe = probe_media(input_path);
    let web_video = matches!(
        probe.video_codec.as_str(),
        "h264" | "hevc" | "h265" | "vp8" | "vp9" | "av1"
    );

    if web_video {
        let seq = PREVIEW_SEQ.fetch_add(1, Ordering::Relaxed);
        let out_path = session.join(format!("preview_{}.mp4", seq));

        let mut cmd = ffmpeg_cmd(&ffmpeg);
        cmd.args(["-hide_banner", "-loglevel", "error", "-y", "-i"])
            .arg(input_path)
            .args(["-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn", "-c:v", "copy"]);

        if probe.is_hevc {
            cmd.args(["-tag:v", "hvc1"]);
        }

        if matches!(probe.audio_codec.as_str(), "aac" | "mp3") {
            cmd.args(["-c:a", "copy"]);
        } else {
            cmd.args(["-c:a", "aac", "-b:a", "128k"]);
        }

        cmd.arg(&out_path);

        if let Ok(out) = cmd
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::piped())
            .output()
        {
            if out.status.success() && out_path.exists() {
                return Ok((out_path, false));
            }
        }
        let _ = fs::remove_file(&out_path);
    }

    // Fallback for non-browser video codecs (e.g. Apple ProRes / MJPEG / DNxHD in MOV):
    // generate a fast audio-only preview so Waveform Preview Mode plays sound cleanly
    let seq = PREVIEW_SEQ.fetch_add(1, Ordering::Relaxed);
    let audio_path = session.join(format!("preview_{}.m4a", seq));
    let mut acmd = ffmpeg_cmd(&ffmpeg);
    acmd.args(["-hide_banner", "-loglevel", "error", "-y", "-i"])
        .arg(input_path)
        .args(["-vn", "-sn", "-dn", "-map", "0:a:0?", "-c:a", "aac", "-b:a", "128k"])
        .arg(&audio_path);

    let aout = acmd
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .output()
        .map_err(|e| format!("Audio preview failed: {e}"))?;

    if !aout.status.success() || !audio_path.exists() {
        let err = String::from_utf8_lossy(&aout.stderr);
        return Err(format!("Preview remux error: {}", err.trim()));
    }

    Ok((audio_path, true))
}

pub fn generate_smart_output_path(
    input_path: &Path,
    segment_count: usize,
    is_extend_mode: bool,
    loop_count: u32,
    normalized: bool,
    rotation_degrees: i32,
) -> PathBuf {
    let dir = input_path.parent().unwrap_or_else(|| Path::new("."));
    let stem = input_path
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or("output");
    let ext = input_path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("mp4");

    let mode_tag = if is_extend_mode {
        format!("_loop{}x", loop_count.max(2))
    } else if segment_count > 1 {
        format!("_{}clips", segment_count)
    } else {
        "_cut".to_string()
    };

    let rot_norm = ((rotation_degrees % 360) + 360) % 360;
    let rot_tag = if rot_norm != 0 {
        format!("_r{}", rot_norm)
    } else {
        String::new()
    };
    let norm_tag = if normalized { "_norm" } else { "" };
    let base_candidate = format!("{}{}{}{}", stem, mode_tag, rot_tag, norm_tag);

    let mut full = dir.join(format!("{}.{}", base_candidate, ext));
    let mut counter = 2u32;
    while full.exists() {
        full = dir.join(format!("{}_{}.{}", base_candidate, counter, ext));
        counter += 1;
    }
    full
}

fn run_ffmpeg_tracked(cmd: &mut Command, require_success: bool) -> Result<String, String> {
    if EXPORT_CANCELLED.load(Ordering::SeqCst) {
        return Err("EXPORT_CANCELLED".to_string());
    }

    let child = cmd
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|e| format!("Failed to execute FFmpeg: {e}"))?;

    let pid = child.id();
    ACTIVE_EXPORT_PID.store(pid, Ordering::SeqCst);

    let out = child
        .wait_with_output()
        .map_err(|e| format!("FFmpeg execution interrupted: {e}"))?;

    let _ = ACTIVE_EXPORT_PID.compare_exchange(pid, 0, Ordering::SeqCst, Ordering::SeqCst);

    if EXPORT_CANCELLED.load(Ordering::SeqCst) {
        return Err("EXPORT_CANCELLED".to_string());
    }

    let stderr = String::from_utf8_lossy(&out.stderr).to_string();
    if require_success && !out.status.success() {
        return Err(stderr.trim().to_string());
    }
    Ok(stderr)
}

fn parse_max_volume_db(stderr: &str) -> Option<f64> {
    for line in stderr.lines() {
        if let Some(v) = parse_after_key(line, "max_volume:") {
            return Some(v);
        }
    }
    None
}

/// Audition-grade peak scan ONLY on the exported single clip.
fn measure_single_clip_peak_db(ffmpeg: &Path, input_path: &Path, start: f64, dur: f64) -> Result<Option<f64>, String> {
    let mut cmd = ffmpeg_cmd(ffmpeg);
    cmd.args(["-hide_banner", "-vn", "-sn", "-dn", "-threads", "0"]);
    if start > 0.005 {
        cmd.args(["-ss", &format!("{:.3}", start)]);
    }
    cmd.arg("-i").arg(input_path);
    cmd.args(["-t", &format!("{:.3}", dur.max(0.03))]);
    cmd.args(["-af", "volumedetect", "-f", "null", "NUL"]);

    let stderr = run_ffmpeg_tracked(&mut cmd, false)?;
    Ok(parse_max_volume_db(&stderr))
}

/// Audition-grade peak scan ONLY on the unique exported slices listed in measure_list.
fn measure_concat_clips_peak_db(ffmpeg: &Path, temp_dir: &Path, list_name: &str) -> Result<Option<f64>, String> {
    let mut cmd = ffmpeg_cmd(ffmpeg);
    cmd.current_dir(temp_dir);
    cmd.args([
        "-hide_banner", "-vn", "-sn", "-dn", "-threads", "0",
        "-f", "concat", "-safe", "0", "-i", list_name,
        "-af", "volumedetect", "-f", "null", "NUL",
    ]);

    let stderr = run_ffmpeg_tracked(&mut cmd, false)?;
    Ok(parse_max_volume_db(&stderr))
}

/// Linear peak gain to standard -1.0 dB ceiling (Audition style, zero clipping).
/// Returns 0.0 if peak is already optimal (>= -1.3 dB) or silent (<= -80 dB) so export stays instant stream-copy.
fn compute_audition_gain_db(peak_db: Option<f64>) -> f64 {
    const TARGET_CEILING_DB: f64 = -1.0;
    const OPTIMAL_THRESHOLD_DB: f64 = -1.3;
    const SILENCE_FLOOR_DB: f64 = -80.0;
    const MAX_SAFE_BOOST_DB: f64 = 36.0;

    match peak_db {
        Some(p) if p < OPTIMAL_THRESHOLD_DB && p > SILENCE_FLOOR_DB => {
            let gain = (TARGET_CEILING_DB - p).min(MAX_SAFE_BOOST_DB);
            (gain * 100.0).round() / 100.0
        }
        _ => 0.0,
    }
}

fn build_audio_encode_args(ext_lower: &str, bitrate_kbps: u32, sample_rate: u32) -> Vec<String> {
    let br = format!("{}k", bitrate_kbps.clamp(96, 320));
    let sr = if sample_rate >= 8000 { sample_rate } else { 44100 }.to_string();

    match ext_lower {
        "mp3" => vec!["-c:a".into(), "libmp3lame".into(), "-b:a".into(), br, "-ar".into(), sr],
        "wav" => vec!["-c:a".into(), "pcm_s16le".into()],
        "flac" => vec!["-c:a".into(), "flac".into(), "-compression_level".into(), "1".into()],
        "ogg" => vec!["-c:a".into(), "vorbis".into(), "-strict".into(), "-2".into(), "-b:a".into(), br],
        "opus" | "webm" => vec!["-c:a".into(), "opus".into(), "-strict".into(), "-2".into(), "-b:a".into(), br],
        "wma" => vec!["-c:a".into(), "wmav2".into(), "-b:a".into(), br],
        _ => vec!["-c:a".into(), "aac".into(), "-b:a".into(), br, "-ar".into(), sr],
    }
}

pub fn export_segments(req: ExportRequest) -> Result<ExportResult, String> {
    cancel_waveform_scan();
    EXPORT_CANCELLED.store(false, Ordering::SeqCst);

    let sw = Instant::now();
    let ffmpeg = resolve_ffmpeg_path().ok_or_else(|| "FFmpeg engine not found".to_string())?;
    let input_path = PathBuf::from(&req.input_path);
    if !input_path.exists() {
        return Err("Source file no longer exists.".to_string());
    }

    let base_intervals: Vec<(f64, f64)> = req
        .segments
        .iter()
        .filter(|s| s.end - s.start >= 0.03)
        .map(|s| (s.start.max(0.0), s.end))
        .collect();

    if base_intervals.is_empty() {
        return Err("No clips selected to export.".to_string());
    }

    let loops = if req.is_extend_mode {
        req.loop_count.clamp(2, 50) as usize
    } else {
        1
    };

    let ext_orig = input_path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("mp4");
    let ext_lower = ext_orig.to_ascii_lowercase();

    let norm_rot = ((req.rotation_degrees % 360) + 360) % 360;
    let rot_display_arg: Option<&str> = if !req.is_audio && norm_rot != 0 {
        Some(match norm_rot {
            90 => "-90",
            270 => "90",
            _ => "180",
        })
    } else {
        None
    };

    let apply_codecs = |cmd: &mut Command, gain_db: f64| {
        if req.is_audio {
            cmd.args(["-vn", "-sn", "-dn"]);
        } else {
            cmd.args(["-map", "0:v:0?", "-map", "0:a?", "-sn", "-dn"]);
        }

        if gain_db >= 0.25 {
            if !req.is_audio {
                cmd.args(["-c:v", "copy"]);
            }
            cmd.args(["-af", &format!("volume={:.2}dB", gain_db)]);
            let enc_args = build_audio_encode_args(&ext_lower, req.audio_bitrate_kbps, req.audio_sample_rate);
            cmd.args(enc_args);
        } else {
            cmd.args(["-c", "copy"]);
        }
    };

    let applied_gain_db: f64;
    let output_path: PathBuf;

    if base_intervals.len() == 1 && loops == 1 {
        let (s, e) = base_intervals[0];
        let dur = (e - s).max(0.03);

        applied_gain_db = if req.normalize_audio {
            let peak = measure_single_clip_peak_db(&ffmpeg, &input_path, s, dur)?;
            compute_audition_gain_db(peak)
        } else {
            0.0
        };

        let actually_boosted = applied_gain_db >= 0.25;
        output_path = match req.output_path {
            Some(p) if !p.trim().is_empty() => PathBuf::from(p),
            _ => generate_smart_output_path(
                &input_path,
                base_intervals.len(),
                false,
                1,
                actually_boosted,
                req.rotation_degrees,
            ),
        };

        let mut cmd = ffmpeg_cmd(&ffmpeg);
        cmd.args(["-hide_banner", "-loglevel", "error", "-y", "-threads", "0"]);
        if !req.is_audio {
            cmd.arg("-noaccurate_seek");
        }
        if s > 0.005 {
            cmd.args(["-ss", &format!("{:.3}", s)]);
        }
        if let Some(rot) = rot_display_arg {
            cmd.args(["-display_rotation:v:0", rot]);
        }
        cmd.arg("-i").arg(&input_path);
        cmd.args(["-t", &format!("{:.3}", dur)]);
        apply_codecs(&mut cmd, applied_gain_db);
        cmd.args(["-avoid_negative_ts", "make_zero"]);
        cmd.arg(&output_path);

        if let Err(err) = run_ffmpeg_tracked(&mut cmd, true) {
            if err == "EXPORT_CANCELLED" {
                let _ = fs::remove_file(&output_path);
            }
            return Err(err);
        }
    } else {
        let preferred_parent = req
            .output_path
            .as_deref()
            .filter(|p| !p.trim().is_empty())
            .and_then(|p| Path::new(p).parent())
            .or_else(|| input_path.parent());

        let temp_dir = create_same_drive_temp_dir(preferred_parent);
        let _guard = TempDirGuard(temp_dir.clone());
        let mut unique_names: Vec<String> = Vec::with_capacity(base_intervals.len());

        // Slice ONLY unique base clips once (even in 10x loop mode)
        for (i, (s, e)) in base_intervals.iter().enumerate() {
            let rel_name = format!("s{}.{}", i, ext_orig);
            let seg_path = temp_dir.join(&rel_name);

            let mut slice_cmd = ffmpeg_cmd(&ffmpeg);
            slice_cmd.args(["-hide_banner", "-loglevel", "error", "-y"]);
            if !req.is_audio {
                slice_cmd.arg("-noaccurate_seek");
            }
            if *s > 0.005 {
                slice_cmd.args(["-ss", &format!("{:.3}", s)]);
            }
            slice_cmd.arg("-i").arg(&input_path);
            slice_cmd.args(["-t", &format!("{:.3}", (e - s).max(0.03))]);
            if req.is_audio {
                slice_cmd.args(["-vn", "-sn", "-dn"]);
            } else {
                slice_cmd.args(["-map", "0:v:0?", "-map", "0:a?", "-sn", "-dn"]);
            }
            slice_cmd.args(["-c", "copy", "-avoid_negative_ts", "make_zero"]);
            slice_cmd.arg(&seg_path);
            run_ffmpeg_tracked(&mut slice_cmd, true)?;

            unique_names.push(rel_name);
        }

        // Measure peak ONLY once across the unique kept slices (export-time only)
        applied_gain_db = if req.normalize_audio {
            let mut measure_list = String::new();
            for name in &unique_names {
                measure_list.push_str(&format!("file '{}'\n", name));
            }
            fs::write(temp_dir.join("measure.txt"), measure_list.as_bytes())
                .map_err(|e| format!("Failed to write peak manifest: {e}"))?;
            let peak = measure_concat_clips_peak_db(&ffmpeg, &temp_dir, "measure.txt")?;
            compute_audition_gain_db(peak)
        } else {
            0.0
        };

        let mut concat_list = String::new();
        for _ in 0..loops {
            for name in &unique_names {
                concat_list.push_str(&format!("file '{}'\n", name));
            }
        }
        fs::write(temp_dir.join("concat.txt"), concat_list.as_bytes())
            .map_err(|e| format!("Failed to write concat manifest: {e}"))?;

        let actually_boosted = applied_gain_db >= 0.25;
        output_path = match req.output_path {
            Some(p) if !p.trim().is_empty() => PathBuf::from(p),
            _ => generate_smart_output_path(
                &input_path,
                base_intervals.len(),
                req.is_extend_mode,
                req.loop_count,
                actually_boosted,
                req.rotation_degrees,
            ),
        };

        let mut concat_cmd = ffmpeg_cmd(&ffmpeg);
        concat_cmd.current_dir(&temp_dir);
        concat_cmd.args(["-hide_banner", "-loglevel", "error", "-y", "-threads", "0"]);
        concat_cmd.args(["-f", "concat", "-safe", "0"]);
        if let Some(rot) = rot_display_arg {
            concat_cmd.args(["-display_rotation:v:0", rot]);
        }
        concat_cmd.args(["-i", "concat.txt"]);
        apply_codecs(&mut concat_cmd, applied_gain_db);
        concat_cmd.arg(&output_path);

        if let Err(err) = run_ffmpeg_tracked(&mut concat_cmd, true) {
            if err == "EXPORT_CANCELLED" {
                let _ = fs::remove_file(&output_path);
            }
            return Err(err);
        }
    }

    let base_dur: f64 = base_intervals.iter().map(|(s, e)| (e - s).max(0.0)).sum();
    let final_duration = base_dur * (loops as f64);

    Ok(ExportResult {
        output_path: output_path.to_string_lossy().to_string(),
        final_duration,
        applied_gain_db,
        elapsed_ms: sw.elapsed().as_millis() as u64,
        segment_count: base_intervals.len() * loops,
    })
}