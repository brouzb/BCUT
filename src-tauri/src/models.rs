use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct KeepSegment {
    pub start: f64,
    pub end: f64,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MediaInfo {
    pub file_path: String,
    pub file_name: String,
    pub file_size_bytes: u64,
    pub stream_url: String,
    pub duration: f64,
    pub fps: f64,
    pub is_audio: bool,
    pub video_codec: String,
    pub is_hevc: bool,
    pub audio_codec: String,
    pub audio_bitrate_kbps: u32,
    pub audio_sample_rate: u32,
    pub container: String,
    pub has_ffmpeg: bool,
    pub keyframes: Vec<f64>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WaveformResult {
    pub peaks: Vec<u8>,
    pub peaks_per_sec: u32,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportRequest {
    pub input_path: String,
    pub output_path: Option<String>,
    pub segments: Vec<KeepSegment>,
    pub is_audio: bool,
    pub normalize_audio: bool,
    pub rotation_degrees: i32,
    pub is_extend_mode: bool,
    pub loop_count: u32,
    pub audio_bitrate_kbps: u32,
    pub audio_sample_rate: u32,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportResult {
    pub output_path: String,
    pub final_duration: f64,
    pub applied_gain_db: f64,
    pub elapsed_ms: u64,
    pub segment_count: usize,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PreviewResult {
    pub stream_url: String,
    pub audio_only: bool,
}