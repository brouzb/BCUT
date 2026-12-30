# BCUT Pro

**A 4.5 MB, single-file, lossless video & audio cutter for Windows.**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square)](#)
[![Stack](https://img.shields.io/badge/Built%20With-Rust%20%2B%20Tauri%202-DEA584?style=flat-square)](#)
[![Size](https://img.shields.io/badge/Single%20EXE-4.51%20MB-22C55E?style=flat-square)](https://github.com/brouzb/BCUT/releases/latest)
[![Release](https://img.shields.io/github/v/release/brouzb/BCUT?style=flat-square&color=3B82F6)](https://github.com/brouzb/BCUT/releases/latest)
[![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

BCUT Pro v2 is a native **Rust + Tauri 2** rewrite engineered for instant everyday trimming — cutting lecture recordings, joining multiple clips, removing pauses, rotating sideways videos, or normalizing quiet audio without re-encoding video, installing runtimes, or leaving cache behind.

![BCUT Pro v2 — Lossless Video & Audio Studio](assets/screenshot.jpg)

---

## Download

- **[Download `BCUT.exe` v2.0.2 (4.51 MB)](https://github.com/brouzb/BCUT/releases/latest)**

> **Zero installation · Zero .NET runtime · Zero external codecs · Zero leftover cache.** Double-click `BCUT.exe`, drop your file, cut, and save. All temporary session files are automatically removed on exit.

---

## Key Features

- **4.5 MB Single-File Portable Executable:** Bundles a custom minimal static FFmpeg 7.1.1 engine (zstd-compressed) inside one standalone `BCUT.exe` (~3.6 MB native Rust core, low-memory WebView2 configuration, and 0% idle CPU when paused).
- **Lossless Stream-Copy Export (`-c copy`):** Cuts and joins clips directly in the original format and quality with `-noaccurate_seek` for near-instant exports.
- **Premiere Pro-Style Editing Workflow:** Instant cut at playhead (`Ctrl+K`), Razor tool (`C`) with click-to-cut guide line, Select tool (`V` / `Esc`), 1-frame stepping (`←` / `→`), and 5-frame stepping (`Shift + ←` / `→`).
- **Opt-In Audition-Style Normalization (`-1.0 dB`):** Prompts on every `Save` / `Save As...` (`Enter` for fastest stream copy, `N` to peak-normalize **only the exported clip(s)** to `-1.0 dB` while keeping video 100% lossless).
- **Multi-Clip Keep-Segments & 60fps Canvas Timeline:** Mark clips with `I` / `O`, zoom `1x-20x` with mouse wheel, and jump between MP4/MOV keyframes with `K` / `L`.
- **One-Click Auto Cut Silence (Undoable):** Automatically detects pauses longer than `0.7s` and turns speech sections into editable clips with full `Ctrl+Z` / `Ctrl+Y` history.
- **Lossless 90° Rotation (`R`):** Rotates video via container display-matrix metadata with zero pixel re-encoding.
- **Broad Format & Unicode/Persian Path Support:** Handles `MP4`, `MOV` (H.264/HEVC, PCM/ALAC audio preview remux, safe primary video stream mapping, and lossless video waveform fallback when Windows lacks HEVC/ProRes codecs), `MKV`, `WebM`, `AVI`, `TS`, `MP3`, `WAV`, `FLAC`, `M4A`, `AAC`, `OGG`, `WMA`, and `OPUS` — 100% safe with Persian/Unicode folder and file names.
- **Cancelable Exports & Instant Open Folder:** Cancel active exports cleanly at any time, and jump straight to the saved file in Explorer from the persistent success banner.

---

## Keyboard Shortcuts

| Action | Shortcut |
|---|---|
| Play / Pause | `Space` |
| Instant Cut at Playhead | `Ctrl+K` |
| Razor Tool / Select Tool | `C` / `V` (or `Esc`) |
| Frame Step (-1f / +1f) | `←` / `→` (or `S` / `D`, `,` / `.`) |
| 5-Frame Step (-5f / +5f) | `Shift+←` / `Shift+→` |
| Mark Clip Start (In) / End (Out) | `I` / `O` |
| Jump (-1s / +1s) | `[` / `]` |
| Jump (-10s / +10s) | `Shift+[` / `Shift+]` |
| Previous / Next Keyframe (MP4/MOV) | `K` / `L` |
| Rotate Video 90° (Lossless Metadata) | `R` |
| Playback Speed (`0.5×` – `2.0×`) | `↑` / `↓` |
| Timeline Zoom / Horizontal Pan | `Mouse Wheel` / `Shift + Wheel` |
| Undo / Redo | `Ctrl+Z` / `Ctrl+Y` |
| Save (Same Folder, Prompts Normalize) | `Ctrl+S` or `Ctrl+E` |
| Save As... | `Ctrl+Shift+S` |
| Open File | `Ctrl+O` |

---

## Architecture

```text
├── .github/workflows/
│   └── build-minimal-ffmpeg.yml   # Cloud builder for minimal static Win64 FFmpeg (~1.5 MB zstd)
├── assets/
│   └── screenshot.jpg             # App UI preview
├── src-tauri/
│   ├── Cargo.toml                 # Size-optimized Rust release profile (opt-level="z", LTO)
│   ├── tauri.conf.json            # Tauri 2 window & asset config
│   └── src/
│       ├── main.rs                # Tauri commands, low-RAM WebView2 flags & session lifecycle
│       ├── media_engine.rs        # FFmpeg copy/normalize/silence/rotate/MOV preview engine
│       ├── mp4_keyframes.rs       # Zero-dependency <5ms MP4/MOV keyframe parser
│       ├── stream_server.rs       # Zero-RAM local HTTP 206 range server (Persian-path safe)
│       ├── workspace.rs           # Session temp isolation, zstd extraction & exit cleanup
│       └── models.rs              # IPC data models (compact u8 waveform peaks)
└── ui/
    ├── index.html                 # Studio layout, Razor/Select tools, Save modal & export banner
    ├── styles.css                 # Dark studio theme (zero GPU blur overhead)
    ├── timeline.js                # 60fps HTML5 Canvas waveform (Uint8Array), ruler & keyframes
    └── app.js                     # Event-driven loop, Premiere shortcuts, Razor tool & MOV/MKV fallback
```

---

## Building from Source

### Prerequisites
- Windows 10/11 (x64) with WebView2 Runtime (built-in on Windows 11 & updated Windows 10)
- [Rust Toolchain](https://rustup.rs/) + MSVC Build Tools
- Minimal `ffmpeg.exe.zst` (generated via the included GitHub Actions workflow) placed at `src-tauri/assets/ffmpeg.exe.zst`

### Build Single-File Release
```powershell
cd src-tauri
cargo build --release --features embedded-ffmpeg
```

The standalone `bcut.exe` will be generated in `src-tauri/target/release/bcut.exe`.

---

## License

- BCUT Pro source code is licensed under the **[MIT License](LICENSE)**.
- Release builds embed a minimal unmodified [FFmpeg](https://ffmpeg.org/) binary under its respective LGPL/GPL license.