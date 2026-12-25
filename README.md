# BCUT Pro

**A fast, single-file, lossless video & audio cutter for Windows.**

[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=flat-square)](#)
[![Framework](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square)](#)
[![Release](https://img.shields.io/github/v/release/brouzb/BCUT?style=flat-square&color=22C55E)](https://github.com/brouzb/BCUT/releases/latest)
[![License](https://img.shields.io/badge/License-MIT-blue?style=flat-square)](LICENSE)

BCUT Pro is built for everyday rapid trimming — cutting lecture clips, removing pauses, joining multiple segments, or rotating a sideways video in **under a second** without re-encoding, losing quality, or installing bloated video editors.


<p align="center">
  <img src="assets/screenshot.jpg" alt="BCUT Pro — Lossless Video & Audio Studio" width="100%" />
</p>
---

## Download

Download the standalone portable executable from the latest release:

- **[Download `BCUT.exe` (98.79 MB)](https://github.com/brouzb/BCUT/releases/latest)**

> **Zero installation · Zero leftover cache.** Double-click `BCUT.exe`, drop your media file, cut, and save. All session temp files are automatically removed when you close the app.

---

## Key Features

- **Lossless Stream-Copy Export (`-c copy`):** Cuts and joins clips directly in the original format and quality in a fraction of a second.
- **Multi-Clip Keep-Segments:** Mark as many segments as you want with `I` / `O` or slice active clips at the playhead with `S`. Everything between kept clips is automatically skipped in preview and removed on export.
- **Instant Same-Folder Save (`Ctrl+S`):** Saves immediately beside your original file with collision-free naming (`_cut`, `_3clips`, `_r90`, `_norm`) — no repetitive Save dialogs. (`Ctrl+Shift+S` is available when you want a custom location.)
- **Real Acoustic Waveform & Dynamic Time Ruler:** Extracts the real audio waveform in the background, scales dynamically as you zoom with the mouse wheel (`1x`–`20x`), and shows exact millisecond hover previews.
- **One-Click Auto Cut Silence:** Automatically detects pauses longer than `0.7s` and turns speech sections into editable clips.
- **Lossless 90° Rotation (`R`):** Rotates video via container display-matrix metadata with zero pixel re-encoding and zero speed penalty.
- **Optional Auto Peak Normalization (`-1.0 dB`):** Off by default for instant stream-copy exports; toggle on anytime to boost quiet recordings cleanly without clipping.
- **Broad Format Support:** Works natively with `MP4`, `MKV`, `MOV`, `M4V`, `WebM`, `AVI`, `TS`, `MP3`, `WAV`, `FLAC`, `M4A`, `AAC`, `OGG`, `WMA`, and `OPUS`.
- **Loop / Extend Mode:** Repeat selected clips `N` times losslessly.
- **Full Undo / Redo (`Ctrl+Z` / `Ctrl+Y`)** and **Admin-Safe Drag & Drop**.

---

## Keyboard Shortcuts

| Action | Shortcut |
|---|---|
| Play / Pause | `Space` |
| Mark Clip Start (In) / End (Out) | `I` / `O` |
| Split Active Clip at Playhead | `S` |
| Rotate Video 90° (Lossless Metadata) | `R` |
| Frame Step Back / Forward | `,` / `.` |
| Short Jump Back / Forward | `[` / `]` |
| Long Jump Back / Forward | `←` / `→` |
| Snap to Previous / Next Keyframe | `K` / `L` |
| Playback Speed (`0.5×` – `2.0×`) | `↑` / `↓` |
| Timeline Zoom / Horizontal Pan | `Mouse Wheel` / `Shift + Wheel` |
| Undo / Redo | `Ctrl+Z` / `Ctrl+Y` |
| Open File | `Ctrl+O` |
| Instant Save (Same Folder) | `Ctrl+S` or `Ctrl+E` |
| Save As... | `Ctrl+Shift+S` |

---

## Project Architecture

```text
├── MainWindow.xaml                 # Borderless WPF UI & timeline layout
├── MainWindow.xaml.cs              # UI orchestration & 60fps throttled scrubbing
├── Models/
│   └── MediaModels.cs              # Segment, snapshot, probe & export models
├── Services/
│   ├── MediaEngineService.cs       # Single-pass FFmpeg engine (no ffprobe dependency)
│   ├── SegmentTimelineManager.cs   # Multi-clip algebra, O(log N) keyframes, Undo/Redo
│   ├── Mp4StreamCopyEngine.cs      # Native C# MP4 box inspector & fallback remuxer
│   └── TempWorkspaceManager.cs     # Per-session temp isolation & exit cleanup
└── Helpers/
    ├── MediaPlayerController.cs    # Dynamic MediaElement lifecycle manager
    ├── WaveformRulerRenderer.cs    # Vector StreamGeometry waveform & time ruler
    └── Win32DragDropHelper.cs      # UIPI/WM_DROPFILES Admin drag-and-drop bridge
```

---

## Building from Source

### Prerequisites
- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A static x64 `ffmpeg.exe` binary (e.g., from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) or [BtbN](https://github.com/BtbN/FFmpeg-Builds/releases))

### Publish Single-File Executable
Place `ffmpeg.exe` in the project root directory next to `VideoCutter.csproj`, then run:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -o ./SingleExe
```

The standalone `BCUT.exe` will be generated in `./SingleExe/BCUT.exe`.

---

## Third-Party Notice & License

- BCUT Pro source code is licensed under the **[MIT License](LICENSE)**.
- Release builds bundle an unmodified [FFmpeg](https://ffmpeg.org/) executable, which is distributed under its respective LGPL/GPL license.