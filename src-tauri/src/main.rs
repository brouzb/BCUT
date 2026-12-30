#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod media_engine;
mod models;
mod mp4_keyframes;
mod stream_server;
mod workspace;

use models::{ExportRequest, ExportResult, KeepSegment, MediaInfo, PreviewResult, WaveformResult};
use std::path::{Path, PathBuf};
use std::process::Command;
use stream_server::MediaStreamServer;
use tauri::State;

#[cfg(windows)]
use std::os::windows::process::CommandExt;

struct AppState {
    server: MediaStreamServer,
}

#[tauri::command]
async fn pick_media_file() -> Option<String> {
    tauri::async_runtime::spawn_blocking(|| {
        rfd::FileDialog::new()
            .set_title("Open Video or Audio File")
            .add_filter(
                "All Media Files",
                &[
                    "mp4", "mkv", "mov", "m4v", "webm", "avi", "ts",
                    "mp3", "wav", "flac", "m4a", "aac", "ogg", "wma", "opus", "aiff",
                ],
            )
            .add_filter("Video Files", &["mp4", "mkv", "mov", "m4v", "webm", "avi", "ts"])
            .add_filter("Audio Files", &["mp3", "wav", "flac", "m4a", "aac", "ogg", "wma", "opus", "aiff"])
            .pick_file()
            .map(|p| p.to_string_lossy().to_string())
    })
    .await
    .ok()
    .flatten()
}

#[tauri::command]
async fn pick_save_path(
    input_path: String,
    segment_count: usize,
    is_extend_mode: bool,
    loop_count: u32,
    normalize_audio: bool,
    rotation_degrees: i32,
) -> Option<String> {
    tauri::async_runtime::spawn_blocking(move || {
        let src = PathBuf::from(&input_path);
        let suggested = media_engine::generate_smart_output_path(
            &src,
            segment_count,
            is_extend_mode,
            loop_count,
            normalize_audio,
            rotation_degrees,
        );
        let ext = src
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("mp4")
            .to_string();
        let dir = suggested.parent().unwrap_or_else(|| Path::new("."));
        let fname = suggested
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("output.mp4");

        rfd::FileDialog::new()
            .set_title("Save As (Same Format & Quality)")
            .set_directory(dir)
            .set_file_name(fname)
            .add_filter(&format!("Same Format (.{})", ext), &[ext.as_str()])
            .save_file()
            .map(|p| p.to_string_lossy().to_string())
    })
    .await
    .ok()
    .flatten()
}

#[tauri::command]
async fn load_media(path: String, state: State<'_, AppState>) -> Result<MediaInfo, String> {
    media_engine::cancel_waveform_scan();
    let path_buf = PathBuf::from(&path);
    if !path_buf.exists() {
        return Err("File not found.".to_string());
    }

    let stream_url = state.server.register_file(path_buf.clone());

    tauri::async_runtime::spawn_blocking(move || {
        let meta = std::fs::metadata(&path_buf).map_err(|e| format!("Cannot read file: {e}"))?;
        let file_name = path_buf
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("media")
            .to_string();
        let container = path_buf
            .extension()
            .and_then(|e| e.to_str())
            .unwrap_or("")
            .to_ascii_uppercase();
        let is_audio = media_engine::is_audio_extension(&path_buf);
        let probe = media_engine::probe_media(&path_buf);
        let keyframes = if is_audio {
            Vec::new()
        } else {
            mp4_keyframes::extract_mp4_keyframes(&path_buf)
        };

        Ok(MediaInfo {
            file_path: path_buf.to_string_lossy().to_string(),
            file_name,
            file_size_bytes: meta.len(),
            stream_url,
            duration: probe.duration,
            fps: if is_audio { 100.0 } else { probe.fps },
            is_audio,
            video_codec: probe.video_codec,
            is_hevc: probe.is_hevc,
            audio_codec: probe.audio_codec,
            audio_bitrate_kbps: probe.audio_bitrate_kbps,
            audio_sample_rate: probe.audio_sample_rate,
            container,
            has_ffmpeg: workspace::resolve_ffmpeg_path().is_some(),
            keyframes,
        })
    })
    .await
    .map_err(|e| format!("Worker error: {e}"))?
}

#[tauri::command]
async fn create_compatible_preview(path: String, state: State<'_, AppState>) -> Result<PreviewResult, String> {
    let path_buf = PathBuf::from(&path);
    let (preview_path, audio_only) = tauri::async_runtime::spawn_blocking(move || {
        media_engine::create_compatible_preview(&path_buf)
    })
    .await
    .map_err(|e| format!("Worker error: {e}"))??;

    Ok(PreviewResult {
        stream_url: state.server.register_file(preview_path),
        audio_only,
    })
}

#[tauri::command]
async fn extract_waveform(path: String) -> Result<WaveformResult, String> {
    let path_buf = PathBuf::from(&path);
    tauri::async_runtime::spawn_blocking(move || media_engine::extract_waveform(&path_buf, 20))
        .await
        .map_err(|e| format!("Worker error: {e}"))?
}

#[tauri::command]
async fn detect_silence(path: String, total_duration: f64) -> Result<Vec<KeepSegment>, String> {
    let path_buf = PathBuf::from(&path);
    tauri::async_runtime::spawn_blocking(move || {
        media_engine::detect_speech_segments(&path_buf, total_duration, -35.0, 0.7)
    })
    .await
    .map_err(|e| format!("Worker error: {e}"))?
}

#[tauri::command]
async fn export_media(req: ExportRequest) -> Result<ExportResult, String> {
    tauri::async_runtime::spawn_blocking(move || media_engine::export_segments(req))
        .await
        .map_err(|e| format!("Worker error: {e}"))?
}

#[tauri::command]
fn cancel_export() {
    media_engine::cancel_export();
}

#[tauri::command]
fn open_in_explorer(path: String) -> Result<(), String> {
    let p = PathBuf::from(&path);
    if !p.exists() {
        return Err("File not found.".to_string());
    }
    #[cfg(windows)]
    {
        Command::new("explorer.exe")
            .raw_arg(format!("/select,\"{}\"", path.replace('/', "\\")))
            .spawn()
            .map_err(|e| format!("Could not open Explorer: {e}"))?;
    }
    Ok(())
}

fn configure_low_memory_webview2() {
    if std::env::var_os("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS").is_none() {
        std::env::set_var(
            "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS",
            concat!(
                "--disable-extensions ",
                "--disable-sync ",
                "--disable-background-networking ",
                "--disable-component-update ",
                "--disable-spell-checking ",
                "--disable-domain-reliability ",
                "--disk-cache-size=1 ",
                "--media-cache-size=1 ",
                "--renderer-process-limit=1 ",
                "--js-flags=--max-old-space-size=64 ",
                "--disable-features=Translate,OptimizationHints,MediaRouter,msSmartScreenProtection,msEdgeMiniMenu,msEdgeMouseGestureSupported"
            ),
        );
    }
}

fn main() {
    configure_low_memory_webview2();
    workspace::sweep_orphan_sessions();
    let _ = workspace::resolve_ffmpeg_path();

    let server = MediaStreamServer::start().expect("Failed to start local media stream server");

    let app = tauri::Builder::default()
        .manage(AppState { server })
        .invoke_handler(tauri::generate_handler![
            pick_media_file,
            pick_save_path,
            load_media,
            create_compatible_preview,
            extract_waveform,
            detect_silence,
            export_media,
            cancel_export,
            open_in_explorer
        ])
        .build(tauri::generate_context!())
        .expect("Failed to build BCUT Pro v2");

    app.run(|_app_handle, event| {
        if let tauri::RunEvent::Exit = event {
            media_engine::cancel_active_jobs();
            workspace::cleanup_session();
        }
    });
}