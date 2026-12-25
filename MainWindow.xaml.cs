#nullable disable
#pragma warning disable CS8600, CS8602, CS8604, CS8618

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using VideoCutter.Helpers;
using VideoCutter.Models;
using VideoCutter.Services;
using IOPath = System.IO.Path;
using WpfRectangle = System.Windows.Shapes.Rectangle;

namespace VideoCutter
{
    public partial class MainWindow : Window
    {
        // Frozen brushes -> zero GC allocation during drag & redraws
        private static readonly Brush DarkGapBrush = FreezeBrush(Color.FromArgb(118, 12, 12, 18));
        private static readonly Brush ClipFillBrush = FreezeBrush(Color.FromArgb(26, 34, 197, 94));
        private static readonly Brush ClipBorderBrush = FreezeBrush(Color.FromRgb(34, 197, 94));
        private static readonly Brush ClipHandleBrush = FreezeBrush(Color.FromRgb(22, 163, 74));
        private static readonly Brush ClipBadgeBrush = FreezeBrush(Color.FromArgb(215, 22, 163, 74));
        private static readonly Brush ClipDelBrush = FreezeBrush(Color.FromArgb(215, 220, 38, 38));
        private static readonly Brush ClipDelTextBrush = FreezeBrush(Color.FromRgb(220, 38, 38));

        private static SolidColorBrush FreezeBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        private readonly MediaEngineService _mediaEngine = new MediaEngineService();
        private readonly SegmentTimelineManager _timeline = new SegmentTimelineManager();
        private readonly MediaPlayerController _player;
        private int _rotationDegrees = 0;

        private string _currentFilePath = null;
        private string _lastExportedFilePath = null;
        private bool _isAudioFile = false;
        private MediaProbeInfo _probeInfo = new MediaProbeInfo();
        private double? _detectedSourcePeakDb = null;
        private CancellationTokenSource _loadCts = null;

        private double _fps = 30.0;
        private bool _isExtendMode = false;
        private int _loopCount = 2;
        private bool _isPlaying = false;

        private double _zoomLevel = 1.0;
        private double _viewStart = 0.0;

        private const int WaveformPeaksPerSec = 20;
        private readonly List<float> _waveformPeaks = new List<float>();

        private readonly double[] _speedSteps = { 0.5, 1.0, 1.25, 1.5, 2.0 };
        private int _speedIndex = 1;

        private int _jumpFrames = 1;
        private double _jumpShortSec = 1.0;
        private double _jumpLongSec = 10.0;

        // Smooth 60fps Drag & Throttled Seek State
        private string _activeDrag = null;
        private Border _draggedClipBox = null;
        private double? _pendingDragSeekSec = null;
        private readonly Stopwatch _seekThrottleSw = Stopwatch.StartNew();
        private readonly DispatcherTimer _seekCommitTimer;

        private readonly DispatcherTimer _uiTimer;
        private readonly DispatcherTimer _toastTimer;
        private readonly DispatcherTimer _popoverCloseTimer;
        private readonly DispatcherTimer _dragOverlayTimer;

        public MainWindow()
        {
            InitializeComponent();
            this.Loaded += MainWindow_Loaded;
            _player = new MediaPlayerController(VideoStageHost);
            _player.MediaOpened += Player_MediaOpened;
            _player.MediaFailed += Player_MediaFailed;

            this.Icon = Win32DragDropHelper.CreateAppleStudioVectorIcon();
            _mediaEngine.DetectOrExtractBinaries();
            UpdateEngineStatusUI();

            NormalizeAudioToggle.Checked += (s, e) => UpdateNormalizeStatusUI(true);
            NormalizeAudioToggle.Unchecked += (s, e) => UpdateNormalizeStatusUI(true);

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            _seekCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(85) };
            _seekCommitTimer.Tick += (s, e) =>
            {
                _seekCommitTimer.Stop();
                if (_pendingDragSeekSec.HasValue && _currentFilePath != null)
                {
                    _player.PositionSeconds = _pendingDragSeekSec.Value;
                    _seekThrottleSw.Restart();
                }
            };

            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4500) };
            _toastTimer.Tick += (s, e) => { ToastBanner.Visibility = Visibility.Collapsed; _toastTimer.Stop(); };

            _popoverCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _popoverCloseTimer.Tick += PopoverCloseTimer_Tick;

            _dragOverlayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            _dragOverlayTimer.Tick += (s, e) => { DragDropActiveOverlay.Visibility = Visibility.Collapsed; _dragOverlayTimer.Stop(); };
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Win32DragDropHelper.AttachAdminBypass(this, LoadMediaFile);
        }

        private void UpdateEngineStatusUI()
        {
            if (_mediaEngine.HasFfmpeg)
            {
                EngineStatusText.Text = "Multi-Clip Video & Audio Studio";
                EngineStatusIndicator.Background = new SolidColorBrush(Color.FromRgb(34, 197, 94));
                EngineStatusIndicator.ToolTip = "FFmpeg Studio Core Ready";
            }
            else
            {
                EngineStatusText.Text = "Built-in MP4 Engine Mode";
                EngineStatusIndicator.Background = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                EngineStatusIndicator.ToolTip = "FFmpeg not found — using built-in MP4 remuxer";
            }
        }

        /* ====================================================================
           WINDOW CHROME & POPOVERS
           ==================================================================== */
        private void Window_StateChanged(object sender, EventArgs e)
        {
            bool isMax = this.WindowState == System.Windows.WindowState.Maximized;
            if (RootLayoutGrid != null)
                RootLayoutGrid.Margin = isMax ? new Thickness(8) : new Thickness(0);
            if (MaximizeBtnIconPath != null)
            {
                MaximizeBtnIconPath.Data = isMax
                    ? Geometry.Parse("M3,3 H11 V11 H3 Z M1,5 V13 H9")
                    : Geometry.Parse("M1,1 H11 V11 H1 Z");
            }
        }

        private void MinBtn_Click(object sender, RoutedEventArgs e) => this.WindowState = System.Windows.WindowState.Minimized;
        private void MaxBtn_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = this.WindowState == System.Windows.WindowState.Maximized
                ? System.Windows.WindowState.Normal
                : System.Windows.WindowState.Maximized;
        }
                private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _loadCts?.Cancel();
            _player?.DisposeCurrent();
            _mediaEngine.CleanupSession();
        }

        private void RotateBtn_Click(object sender, RoutedEventArgs e) => RotateVideo90();

        private void RotateVideo90()
        {
            if (_currentFilePath == null || _isAudioFile) return;
            _rotationDegrees = (_rotationDegrees + 90) % 360;
            _player.RotationDegrees = _rotationDegrees;
            RotateBtnLabel.Text = _rotationDegrees == 0 ? "Rotate (R)" : $"Rotate {_rotationDegrees}°";
            ShowToast(_rotationDegrees == 0 ? "Rotation reset (0°)" : $"Rotated {_rotationDegrees}° (lossless metadata)", "#0071E3");
        }
        private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
        private void ShortcutsBtn_Click(object sender, RoutedEventArgs e) => ShortcutsPopup.IsOpen = !ShortcutsPopup.IsOpen;

        /* ====================================================================
           HUD TOAST, NORMALIZE LABEL & OPEN FOLDER
           ==================================================================== */
        private void ShowToast(string message, string hexColor = "#22C55E", bool showOpenFolderAction = false)
        {
            ToastMessage.Text = message;
            ToastIndicator.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hexColor));
            if (ToastOpenFolderBtn != null)
                ToastOpenFolderBtn.Visibility = showOpenFolderAction ? Visibility.Visible : Visibility.Collapsed;
            ToastBanner.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(showOpenFolderAction ? 8500 : 3200);
            _toastTimer.Start();
        }

        private void UpdateNormalizeStatusUI(bool showToast = false)
        {
            if (!IsLoaded) return;
            bool isNorm = NormalizeAudioToggle.IsChecked == true;

            if (_detectedSourcePeakDb.HasValue)
            {
                double peak = _detectedSourcePeakDb.Value;
                if (peak < -1.2 && peak > -85.0)
                {
                    double gain = Math.Min(32.0, -1.0 - peak);
                    NormalizeAudioToggle.Content = $"Auto Peak (-1 dB) · +{gain:0.1} dB";
                }
                else
                {
                    NormalizeAudioToggle.Content = "Auto Peak (-1 dB) · Optimal";
                }
            }
            else
            {
                NormalizeAudioToggle.Content = "Auto Peak (-1 dB)";
            }

            if (AudioStageNormLabel != null)
            {
                AudioStageNormLabel.Text = isNorm
                    ? "Auto Peak Normalization (-1.0 dB Ceiling) Active"
                    : "Direct Bitstream Copy (Normalization Off)";
            }

            if (showToast)
            {
                ShowToast(isNorm
                    ? "Auto Peak Normalization ON (-1.0 dB ceiling)"
                    : "Auto Peak Normalization OFF (raw stream copy)",
                    isNorm ? "#22C55E" : "#F59E0B");
            }
        }

        private void OpenExportFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!string.IsNullOrEmpty(_lastExportedFilePath) && File.Exists(_lastExportedFilePath))
                {
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{_lastExportedFilePath}\"", UseShellExecute = true });
                }
                else if (!string.IsNullOrEmpty(_currentFilePath) && File.Exists(_currentFilePath))
                {
                    string dir = IOPath.GetDirectoryName(_currentFilePath);
                    if (Directory.Exists(dir))
                        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open folder: {ex.Message}", "Folder Info", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /* ====================================================================
           FILE LOADING (FULL RESET + PARALLEL BACKGROUND ANALYSIS)
           ==================================================================== */
        private void OpenVideoBtn_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select Video or Audio File",
                Filter = "All Media Files (*.mp4;*.mkv;*.mov;*.m4v;*.webm;*.avi;*.ts;*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.wma;*.opus)|*.mp4;*.mkv;*.mov;*.m4v;*.webm;*.avi;*.ts;*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg;*.wma;*.opus|Video Files (*.mp4;*.mkv;*.mov;*.webm;*.avi)|*.mp4;*.mkv;*.mov;*.webm;*.avi|Audio Files (*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg)|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.ogg|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true) LoadMediaFile(dlg.FileName);
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            bool hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
            if (hasFiles)
            {
                DragDropActiveOverlay.Visibility = Visibility.Visible;
                _dragOverlayTimer.Stop();
                _dragOverlayTimer.Start();
            }
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            _dragOverlayTimer.Stop();
            DragDropActiveOverlay.Visibility = Visibility.Collapsed;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                    LoadMediaFile(files[0]);
                e.Handled = true;
            }
        }

        private async void LoadMediaFile(string path)
        {
            if (!File.Exists(path)) return;

            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            var ct = _loadCts.Token;

            _dragOverlayTimer.Stop();
            DragDropActiveOverlay.Visibility = Visibility.Collapsed;
            _seekCommitTimer.Stop();
            _pendingDragSeekSec = null;
            _activeDrag = null;
            _draggedClipBox = null;

            PauseVideo();
            _player.DisposeCurrent();

            _currentFilePath = path;
            _isAudioFile = MediaEngineService.IsAudioFile(path);
            _probeInfo = new MediaProbeInfo();
            _detectedSourcePeakDb = null;

            _timeline.Reset(0);
            _rotationDegrees = 0;
            if (RotateBtnLabel != null) RotateBtnLabel.Text = "Rotate (R)";
            _zoomLevel = 1.0;
            _viewStart = 0.0;
            _speedIndex = 1;
            _player.SpeedRatio = 1.0;
            SpeedBtnText.Text = "1.0×";
            _waveformPeaks.Clear();

            _isExtendMode = false;
            ModeTrimBtn.Background = Brushes.White;
            ModeTrimBtn.Effect = (Effect)FindResource("PillShadow");
            ModeExtendBtn.Background = Brushes.Transparent;
            ModeExtendBtn.Effect = null;
            ExtendLoopPanel.Visibility = Visibility.Collapsed;

            TotalDurationText.Text = "00:00:00.000";
            CurrentTimecodeText.Text = "00:00:00.000";
            CurrentFrameText.Text = _isAudioFile ? "S: 0" : "F: 0";
            TimelineWaveformPath.Data = null;
            AudioWaveformPath.Data = null;
            AudioStagePlayhead.Visibility = Visibility.Collapsed;
            TimelineRulerCanvas.Children.Clear();
            KeyframeTicksCanvas.Children.Clear();
            GapMasksCanvas.Children.Clear();
            SegmentsCanvas.Children.Clear();
            ClipChipsPanel.Children.Clear();
            ClipChipsScrollRow.Visibility = Visibility.Collapsed;
            ZoomResetBtn.Visibility = Visibility.Collapsed;
            UpdateNormalizeStatusUI(false);

            var fi = new FileInfo(path);
            MetaFileName.Text = fi.Name;
            MetaFileSize.Text = (fi.Length / (1024.0 * 1024.0)).ToString("0.1", CultureInfo.InvariantCulture) + " MB";
            MediaTypeTagText.Text = _isAudioFile ? "AUDIO" : "VIDEO";
            MediaTypeTag.Background = _isAudioFile
                ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
                : new SolidColorBrush(Color.FromRgb(0, 113, 227));

            FileMetaPill.Visibility = Visibility.Visible;
            DropzoneOverlay.Visibility = Visibility.Collapsed;

            if (_isAudioFile)
            {
                AudioStudioOverlay.Visibility = Visibility.Visible;
                AudioStageTitleText.Text = fi.Name;
                FpsBadgeText.Text = "100 Hz";
                _fps = 100.0;
                TxtFps.Text = "100";
                KeyframeCountText.Text = "Sample-Exact";
                KeyframeGroupWell.Visibility = Visibility.Collapsed;
                RotateBtn.Visibility = Visibility.Collapsed;
                RotateBtnSep.Visibility = Visibility.Collapsed;
            }
            else
            {
                AudioStudioOverlay.Visibility = Visibility.Collapsed;
                KeyframeGroupWell.Visibility = Visibility.Visible;
                RotateBtn.Visibility = Visibility.Visible;
                RotateBtnSep.Visibility = Visibility.Visible;
                KeyframeCountText.Text = "Indexing...";
            }

            UpdateTimelineUI();

            SetPlayButtonState(false);
            _player.Load(path);

            var probeTask = _mediaEngine.ProbeMediaAsync(path, _isAudioFile, ct);
            var waveTask = _mediaEngine.ExtractWaveformPeaksAsync(path, WaveformPeaksPerSec, ct);

            try
            {
                var info = await probeTask;
                if (ct.IsCancellationRequested) return;
                _probeInfo = info;

                if (_isAudioFile)
                {
                    AudioStageSubText.Text = $"{IOPath.GetExtension(path).ToUpperInvariant().TrimStart('.')} · {info.AudioCodec.ToUpperInvariant()} · {info.AudioBitrateKbps} kbps · {info.AudioSampleRate} Hz";
                }
                else
                {
                    if (info.DetectedFps >= 10 && info.DetectedFps <= 240)
                    {
                        _fps = info.DetectedFps;
                        TxtFps.Text = _fps.ToString(CultureInfo.InvariantCulture);
                        FpsBadgeText.Text = $"{_fps} FPS";
                    }
                    KeyframeCountText.Text = $"{info.Keyframes.Count} KF";
                }

                if (info.Duration > 0.01)
                {
                    _timeline.SetDurationIfUnset(info.Duration);
                    TotalDurationText.Text = MediaEngineService.FormatTimecode(_timeline.Duration);
                }

                RenderAllTimelineLayers();

                var peaks = await waveTask;
                if (!ct.IsCancellationRequested && peaks.Count > 0)
                {
                    _waveformPeaks.Clear();
                    _waveformPeaks.AddRange(peaks);
                    RenderTimelineWaveform();
                    if (_isAudioFile) RenderAudioStageWaveform();
                }

                double? peakDb = _mediaEngine.LastWaveformPeakDb;
                if (!ct.IsCancellationRequested && peakDb.HasValue)
                {
                    _detectedSourcePeakDb = peakDb.Value;
                    UpdateNormalizeStatusUI(false);
                }
            }
            catch (OperationCanceledException) { }
        }

        private void Player_MediaOpened(double? naturalDurationSec)
        {
            double dur = naturalDurationSec ?? _probeInfo.Duration;
            _timeline.Reset(dur);
            _zoomLevel = 1.0;
            _viewStart = 0.0;
            TotalDurationText.Text = MediaEngineService.FormatTimecode(_timeline.Duration);

            RenderAllTimelineLayers();
            if (_isAudioFile)
            {
                RenderAudioStageWaveform();
                UpdateAudioStagePlayhead(0);
            }
            ShowToast($"Loaded: {IOPath.GetFileName(_currentFilePath)}");
        }

        private void Player_MediaFailed(string reason)
        {
            ShowToast($"Preview codec issue: {reason} (Save still works)", "#F59E0B");
        }

        /* ====================================================================
           WAVEFORM, RULER & ZOOM VIEWPORT
           ==================================================================== */
        private double ViewDuration => _timeline.Duration > 0 ? _timeline.Duration / _zoomLevel : 1.0;

        private double SecondsToX(double sec, double width)
        {
            if (width <= 0 || _timeline.Duration <= 0) return 0;
            return ((sec - _viewStart) / ViewDuration) * width;
        }

        private double XToSeconds(double x)
        {
            double w = SeekbarContainer.ActualWidth;
            if (w <= 0 || _timeline.Duration <= 0) return 0;
            return Math.Clamp(_viewStart + (x / w) * ViewDuration, 0, _timeline.Duration);
        }

        private void ClampViewStart()
        {
            double maxStart = Math.Max(0, _timeline.Duration - ViewDuration);
            _viewStart = Math.Clamp(_viewStart, 0, maxStart);
        }

        private void RenderAllTimelineLayers()
        {
            double w = SeekbarContainer.ActualWidth;
            WaveformRulerRenderer.RenderTimeRuler(TimelineRulerCanvas, w, _timeline.Duration, _viewStart, ViewDuration);
            RenderTimelineWaveform();
            WaveformRulerRenderer.RenderKeyframeTicks(KeyframeTicksCanvas, _probeInfo.Keyframes, w, 44, _timeline.Duration, _viewStart, ViewDuration);
            UpdateTimelineUI();
        }

        private void RenderTimelineWaveform()
        {
            WaveformRulerRenderer.RenderWaveform(
                TimelineWaveformPath, _waveformPeaks, WaveformPeaksPerSec,
                SeekbarContainer.ActualWidth, 44, _viewStart, _viewStart + ViewDuration, 3.5, 2.0);
        }

        private void RenderAudioStageWaveform()
        {
            if (_waveformPeaks.Count == 0 || _timeline.Duration <= 0) return;
            AudioStagePlayhead.Height = Math.Max(40, AudioWaveformHost.ActualHeight);
            WaveformRulerRenderer.RenderWaveform(
                AudioWaveformPath, _waveformPeaks, WaveformPeaksPerSec,
                AudioWaveformHost.ActualWidth, AudioWaveformHost.ActualHeight, 0, _timeline.Duration, 5.2, 3.0);
        }

        private void AudioWaveformHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isAudioFile)
            {
                RenderAudioStageWaveform();
                AudioStagePlayhead.Height = AudioWaveformHost.ActualHeight;
                if (_timeline.Duration > 0) UpdateAudioStagePlayhead(_player.PositionSeconds);
            }
        }

        private void UpdateAudioStagePlayhead(double curSec)
        {
            if (!_isAudioFile || _timeline.Duration <= 0 || AudioWaveformHost.ActualWidth <= 10)
            {
                AudioStagePlayhead.Visibility = Visibility.Collapsed;
                return;
            }
            double x = Math.Clamp(curSec / _timeline.Duration, 0, 1) * AudioWaveformHost.ActualWidth;
            AudioStagePlayhead.Visibility = Visibility.Visible;
            Canvas.SetLeft(AudioStagePlayhead, x);
        }

        private void SeekbarContainer_SizeChanged(object sender, SizeChangedEventArgs e) => RenderAllTimelineLayers();

        private void SeekbarContainer_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_currentFilePath == null || _timeline.Duration <= 0) return;
            e.Handled = true;
            double w = SeekbarContainer.ActualWidth;
            if (w <= 0) return;

            if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                _viewStart += ViewDuration * 0.18 * (e.Delta > 0 ? -1 : 1);
                ClampViewStart();
            }
            else
            {
                double mouseX = Math.Clamp(e.GetPosition(SeekbarContainer).X, 0, w);
                double anchorSec = XToSeconds(mouseX);
                double factor = e.Delta > 0 ? 1.32 : (1.0 / 1.32);
                _zoomLevel = Math.Clamp(_zoomLevel * factor, 1.0, 20.0);
                if (_zoomLevel < 1.04) _zoomLevel = 1.0;

                _viewStart = anchorSec - (mouseX / w) * ViewDuration;
                ClampViewStart();
            }

            ZoomResetBtn.Visibility = _zoomLevel > 1.01 ? Visibility.Visible : Visibility.Collapsed;
            if (_zoomLevel > 1.01) ZoomLevelText.Text = $"{_zoomLevel:0.0}× ✕";

            RenderAllTimelineLayers();
        }

        private void ZoomResetBtn_Click(object sender, RoutedEventArgs e)
        {
            _zoomLevel = 1.0;
            _viewStart = 0.0;
            ZoomResetBtn.Visibility = Visibility.Collapsed;
            RenderAllTimelineLayers();
        }

        /* ====================================================================
           MULTI-SEGMENT TIMELINE RENDERING (SPLIT FAST-PATH vs FULL-REBUILD)
           ==================================================================== */
        private void UpdatePlayheadPosition(double curSec)
        {
            double w = SeekbarContainer.ActualWidth;
            if (w <= 0 || _timeline.Duration <= 0) return;
            double x = SecondsToX(curSec, w);
            if (x < -4 || x > w + 4)
            {
                PlayheadNeedle.Visibility = Visibility.Collapsed;
            }
            else
            {
                PlayheadNeedle.Visibility = Visibility.Visible;
                Canvas.SetLeft(PlayheadNeedle, x - 5.5);
            }
        }

        private void UpdateDurationCounters()
        {
            var segs = _timeline.Segments;
            ClipCountBadgeText.Text = segs.Count.ToString();
            RemovedDurationText.Text = $"-{MediaEngineService.FormatTimecode(_timeline.TotalRemovedDuration())}";

            var exactInfo = _timeline.CalculateExactDuration(_probeInfo.Packets, _isAudioFile, _isExtendMode, _loopCount);
            string exactStr = MediaEngineService.FormatTimecode(exactInfo.ExactDuration);
            FinalDurationGreenText.Text = exactStr;
            ExportBtnTimePill.Text = exactStr;

            if (_isAudioFile)
                KeyframeExactBadgeText.Text = "Sample Exact";
            else if (exactInfo.IsSnapped)
            {
                double diff = exactInfo.ExactDuration - exactInfo.MathDuration;
                KeyframeExactBadgeText.Text = $"KF {(diff >= 0 ? "+" : "")}{diff:0.00}s";
            }
            else
                KeyframeExactBadgeText.Text = "Exact";
        }

        private void RenderGapMasks(double w, double dur, double vEnd)
        {
            GapMasksCanvas.Children.Clear();
            if (dur <= 0 || w <= 0) return;

            var segs = _timeline.Segments;
            void AddGapMask(double gStart, double gEnd)
            {
                if (gEnd <= _viewStart || gStart >= vEnd || gEnd <= gStart + 0.001) return;
                double x1 = Math.Clamp(SecondsToX(gStart, w), 0, w);
                double x2 = Math.Clamp(SecondsToX(gEnd, w), 0, w);
                if (x2 - x1 < 0.5) return;
                var rect = new WpfRectangle { Width = x2 - x1, Height = 44, Fill = DarkGapBrush };
                Canvas.SetLeft(rect, x1);
                GapMasksCanvas.Children.Add(rect);
            }

            if (segs.Count == 0)
            {
                AddGapMask(0, dur);
            }
            else
            {
                AddGapMask(0, segs[0].Start);
                for (int i = 0; i < segs.Count - 1; i++)
                    AddGapMask(segs[i].End, segs[i + 1].Start);
                AddGapMask(segs[^1].End, dur);
            }
        }

        private void UpdateTimelineUI()
        {
            if (!IsLoaded) return;

            UndoBtn.IsEnabled = _timeline.CanUndo;
            RedoBtn.IsEnabled = _timeline.CanRedo;

            double w = SeekbarContainer.ActualWidth;
            double dur = _timeline.Duration;
            double vEnd = _viewStart + ViewDuration;
            var segs = _timeline.Segments;

            UpdateDurationCounters();
            RenderGapMasks(w, dur, vEnd);

            SegmentsCanvas.Children.Clear();
            ClipChipsPanel.Children.Clear();
            ClipChipsScrollRow.Visibility = (segs.Count > 1 || (!_timeline.IsUntouchedDefault && segs.Count > 0))
                ? Visibility.Visible
                : Visibility.Collapsed;

            var chipStyle = (Style)FindResource("ClipChipBtn");

            for (int i = 0; i < segs.Count; i++)
            {
                var seg = segs[i];
                string segId = seg.Id;
                int clipNum = i + 1;

                if (dur > 0 && w > 0 && seg.End >= _viewStart && seg.Start <= vEnd)
                {
                    double rawX1 = SecondsToX(seg.Start, w);
                    double rawX2 = SecondsToX(seg.End, w);
                    double x1 = Math.Clamp(rawX1, 0, w);
                    double x2 = Math.Clamp(rawX2, 0, w);
                    double cw = Math.Max(10, x2 - x1);

                    var clipBox = new Border
                    {
                        Width = cw,
                        Height = 44,
                        Background = ClipFillBrush,
                        BorderBrush = ClipBorderBrush,
                        BorderThickness = new Thickness(0, 2.5, 0, 2.5),
                        ToolTip = $"Clip #{clipNum}: {MediaEngineService.FormatShortTime(seg.Start)} – {MediaEngineService.FormatShortTime(seg.End)} ({seg.Duration:0.1}s) · Drag edges to trim"
                    };

                    var innerGrid = new Grid();

                    if (rawX1 >= -6 && rawX1 <= w + 6)
                    {
                        var leftHandle = new Border
                        {
                            Width = 8,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Background = ClipHandleBrush,
                            CornerRadius = new CornerRadius(3, 0, 0, 3),
                            Cursor = Cursors.SizeWE,
                            Child = new Border { Width = 2, Height = 14, Background = Brushes.White, CornerRadius = new CornerRadius(1) }
                        };
                        leftHandle.MouseLeftButtonDown += (s, ev) =>
                        {
                            ev.Handled = true;
                            PauseVideo();
                            _timeline.PushUndo();
                            _activeDrag = "seg_start:" + segId;
                            _draggedClipBox = clipBox;
                            SeekbarContainer.CaptureMouse();
                        };
                        innerGrid.Children.Add(leftHandle);
                    }

                    if (rawX2 >= -6 && rawX2 <= w + 6)
                    {
                        var rightHandle = new Border
                        {
                            Width = 8,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Background = ClipHandleBrush,
                            CornerRadius = new CornerRadius(0, 3, 3, 0),
                            Cursor = Cursors.SizeWE,
                            Child = new Border { Width = 2, Height = 14, Background = Brushes.White, CornerRadius = new CornerRadius(1) }
                        };
                        rightHandle.MouseLeftButtonDown += (s, ev) =>
                        {
                            ev.Handled = true;
                            PauseVideo();
                            _timeline.PushUndo();
                            _activeDrag = "seg_end:" + segId;
                            _draggedClipBox = clipBox;
                            SeekbarContainer.CaptureMouse();
                        };
                        innerGrid.Children.Add(rightHandle);
                    }

                    if (cw >= 38)
                    {
                        var badge = new Border
                        {
                            Background = ClipBadgeBrush,
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(5, 1, 5, 1),
                            HorizontalAlignment = HorizontalAlignment.Left,
                            VerticalAlignment = VerticalAlignment.Top,
                            Margin = new Thickness(11, 3, 0, 0),
                            IsHitTestVisible = false,
                            Child = new TextBlock { Text = $"#{clipNum}", Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeights.Bold }
                        };
                        innerGrid.Children.Add(badge);
                    }

                    if (cw >= 52 && (segs.Count > 1 || !_timeline.IsUntouchedDefault))
                    {
                        var delBtn = new Border
                        {
                            Width = 15,
                            Height = 15,
                            CornerRadius = new CornerRadius(4),
                            Background = ClipDelBrush,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            VerticalAlignment = VerticalAlignment.Top,
                            Margin = new Thickness(0, 3, 11, 0),
                            Cursor = Cursors.Hand,
                            ToolTip = $"Remove Clip #{clipNum}",
                            Child = new TextBlock
                            {
                                Text = "✕", Foreground = Brushes.White, FontSize = 8.5, FontWeight = FontWeights.Bold,
                                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                            }
                        };
                        delBtn.MouseLeftButtonDown += (s, ev) =>
                        {
                            ev.Handled = true;
                            _timeline.RemoveSegment(segId);
                            UpdateTimelineUI();
                            ShowToast($"Removed Clip #{clipNum}", "#EF4444");
                        };
                        innerGrid.Children.Add(delBtn);
                    }

                    clipBox.Child = innerGrid;
                    Canvas.SetLeft(clipBox, x1);
                    SegmentsCanvas.Children.Add(clipBox);
                }

                var chipGrid = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var jumpText = new TextBlock
                {
                    Text = $"Clip #{clipNum}: {MediaEngineService.FormatShortTime(seg.Start)}–{MediaEngineService.FormatShortTime(seg.End)}",
                    VerticalAlignment = VerticalAlignment.Center
                };
                var delChip = new TextBlock
                {
                    Text = "  ✕", Foreground = ClipDelTextBrush, FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center, ToolTip = "Delete this clip"
                };
                delChip.MouseLeftButtonDown += (s, ev) =>
                {
                    ev.Handled = true;
                    _timeline.RemoveSegment(segId);
                    UpdateTimelineUI();
                    ShowToast($"Removed Clip #{clipNum}", "#EF4444");
                };
                chipGrid.Children.Add(jumpText);
                chipGrid.Children.Add(delChip);

                double segStart = seg.Start;
                var chipBtn = new Button
                {
                    Content = chipGrid, Style = chipStyle, Margin = new Thickness(0, 0, 5, 0),
                    ToolTip = "Click to jump to start of clip · Click ✕ to delete"
                };
                chipBtn.Click += (s, ev) => { PauseVideo(); SeekTo(segStart); };
                ClipChipsPanel.Children.Add(chipBtn);
            }

            if (_timeline.PendingInTime.HasValue && dur > 0)
            {
                double px = SecondsToX(_timeline.PendingInTime.Value, w);
                if (px >= 0 && px <= w)
                {
                    PendingInLine.X1 = px;
                    PendingInLine.X2 = px;
                    PendingInLine.Visibility = Visibility.Visible;
                }
                else PendingInLine.Visibility = Visibility.Collapsed;
                SetInBtnLabel.Text = $"In @ {MediaEngineService.FormatShortTime(_timeline.PendingInTime.Value)}";
            }
            else
            {
                PendingInLine.Visibility = Visibility.Collapsed;
                SetInBtnLabel.Text = "[ Clip In (I)";
            }

            if (_currentFilePath != null && dur > 0)
                UpdatePlayheadPosition(_pendingDragSeekSec ?? _player.PositionSeconds);
            else
                Canvas.SetLeft(PlayheadNeedle, -5.5);
        }

        /* ====================================================================
           60 FPS SCRUBBING & ZERO-REBUILD HANDLE DRAGGING
           ==================================================================== */
        private void SeekbarContainer_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_currentFilePath == null || _timeline.Duration <= 0) return;
            _activeDrag = "playhead";
            _draggedClipBox = null;
            SeekToDuringDrag(XToSeconds(e.GetPosition(SeekbarContainer).X));
            SeekbarContainer.CaptureMouse();
        }

        private void SeekbarContainer_MouseMove(object sender, MouseEventArgs e)
        {
            if (_currentFilePath == null || _timeline.Duration <= 0) return;

            double w = SeekbarContainer.ActualWidth;
            double mouseX = Math.Clamp(e.GetPosition(SeekbarContainer).X, 0, w);
            double hoverSec = XToSeconds(mouseX);

            HoverCursorLine.X1 = mouseX;
            HoverCursorLine.X2 = mouseX;
            HoverCursorLine.Visibility = Visibility.Visible;
            HoverTimeText.Text = MediaEngineService.FormatTimecode(hoverSec);
            HoverTimeTooltip.Visibility = Visibility.Visible;
            double tipW = HoverTimeTooltip.ActualWidth > 10 ? HoverTimeTooltip.ActualWidth : 88;
            Canvas.SetLeft(HoverTimeTooltip, Math.Clamp(mouseX - tipW / 2.0, 2, Math.Max(2, w - tipW - 2)));

            if (_activeDrag == null) return;
            double minGap = Math.Max(0.04, 1.0 / _fps);

            if (_activeDrag == "playhead")
            {
                SeekToDuringDrag(hoverSec);
            }
            else if (_activeDrag.StartsWith("seg_start:") || _activeDrag.StartsWith("seg_end:"))
            {
                bool isStart = _activeDrag.StartsWith("seg_start:");
                string id = _activeDrag.Substring(isStart ? 10 : 8);

                if (isStart) _timeline.UpdateSegmentStart(id, hoverSec, minGap);
                else _timeline.UpdateSegmentEnd(id, hoverSec, minGap);

                var seg = _timeline.FindById(id);
                if (seg != null)
                {
                    // Zero-allocation direct coordinate update on the active Border!
                    if (_draggedClipBox != null)
                    {
                        double x1 = Math.Clamp(SecondsToX(seg.Start, w), 0, w);
                        double x2 = Math.Clamp(SecondsToX(seg.End, w), 0, w);
                        Canvas.SetLeft(_draggedClipBox, x1);
                        _draggedClipBox.Width = Math.Max(10, x2 - x1);
                    }

                    RenderGapMasks(w, _timeline.Duration, _viewStart + ViewDuration);
                    UpdateDurationCounters();
                    SeekToDuringDrag(isStart ? seg.Start : seg.End);
                }
            }
        }

        private void SeekbarContainer_MouseLeave(object sender, MouseEventArgs e)
        {
            HoverCursorLine.Visibility = Visibility.Collapsed;
            HoverTimeTooltip.Visibility = Visibility.Collapsed;
        }

        private void SeekbarContainer_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_activeDrag != null)
            {
                bool wasSegDrag = _activeDrag.StartsWith("seg_");
                _activeDrag = null;
                _draggedClipBox = null;
                SeekbarContainer.ReleaseMouseCapture();

                _seekCommitTimer.Stop();
                if (_pendingDragSeekSec.HasValue)
                {
                    double finalSec = _pendingDragSeekSec.Value;
                    _pendingDragSeekSec = null;
                    _player.PositionSeconds = finalSec;
                }

                if (wasSegDrag)
                {
                    _timeline.NormalizeSegments();
                    UpdateTimelineUI();
                }
            }
        }

        private void SeekToDuringDrag(double seconds)
        {
            if (_currentFilePath == null || _timeline.Duration <= 0) return;
            double clamped = Math.Clamp(seconds, 0, _timeline.Duration);
            _pendingDragSeekSec = clamped;

            CurrentTimecodeText.Text = MediaEngineService.FormatTimecode(clamped);
            CurrentFrameText.Text = _isAudioFile
                ? $"S: {(int)Math.Round(clamped * 100)}"
                : $"F: {(int)Math.Round(clamped * _fps)}";
            UpdatePlayheadPosition(clamped);
            if (_isAudioFile) UpdateAudioStagePlayhead(clamped);

            if (_seekThrottleSw.ElapsedMilliseconds >= 90)
            {
                _seekThrottleSw.Restart();
                _seekCommitTimer.Stop();
                _player.PositionSeconds = clamped;
            }
            else
            {
                _seekCommitTimer.Stop();
                _seekCommitTimer.Start();
            }
        }

        private void SeekTo(double seconds)
        {
            if (_currentFilePath == null || _timeline.Duration <= 0) return;
            double clamped = Math.Clamp(seconds, 0, _timeline.Duration);
            _pendingDragSeekSec = null;
            _seekCommitTimer.Stop();
            _player.PositionSeconds = clamped;
            CurrentTimecodeText.Text = MediaEngineService.FormatTimecode(clamped);
            CurrentFrameText.Text = _isAudioFile
                ? $"S: {(int)Math.Round(clamped * 100)}"
                : $"F: {(int)Math.Round(clamped * _fps)}";
            UpdatePlayheadPosition(clamped);
            if (_isAudioFile) UpdateAudioStagePlayhead(clamped);
        }

        /* ====================================================================
           MULTI-CLIP ACTIONS
           ==================================================================== */
        private void SetInBtn_Click(object sender, RoutedEventArgs e) => MarkClipIn();
        private void SetOutBtn_Click(object sender, RoutedEventArgs e) => MarkClipOut();
        private void SplitBtn_Click(object sender, RoutedEventArgs e) => SplitClipAtPlayhead();

        private void MarkClipIn()
        {
            var res = _timeline.MarkIn(_player.PositionSeconds);
            UpdateTimelineUI();
            ShowToast(res.Message, res.Success ? "#16A34A" : "#F59E0B");
        }

        private void MarkClipOut()
        {
            var res = _timeline.MarkOut(_player.PositionSeconds);
            UpdateTimelineUI();
            ShowToast(res.Message, res.Success ? "#22C55E" : "#EF4444");
        }

        private void SplitClipAtPlayhead()
        {
            var res = _timeline.SplitAt(_player.PositionSeconds);
            UpdateTimelineUI();
            ShowToast(res.Message, res.Success ? "#F59E0B" : "#EF4444");
        }

        private async void AutoSilenceBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_currentFilePath == null || !_mediaEngine.HasFfmpeg)
            {
                ShowToast("Open a video or audio file first", "#F59E0B");
                return;
            }

            AutoSilenceBtn.IsEnabled = false;
            AutoSilenceBtnLabel.Text = "Scanning...";
            try
            {
                var speechSegs = await _mediaEngine.DetectSpeechSegmentsAsync(_currentFilePath, _timeline.Duration);
                if (speechSegs.Count == 0)
                {
                    ShowToast("No pauses longer than 0.7s found", "#F59E0B");
                }
                else
                {
                    _timeline.ReplaceSegments(speechSegs);
                    UpdateTimelineUI();
                    ShowToast($"Created {speechSegs.Count} speech clips (Ctrl+Z to undo)", "#0071E3");
                }
            }
            catch (Exception ex)
            {
                ShowToast($"Silence scan failed: {ex.Message}", "#EF4444");
            }
            finally
            {
                AutoSilenceBtnLabel.Text = "Auto Cut Silence";
                AutoSilenceBtn.IsEnabled = true;
            }
        }

        private void UndoBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_timeline.Undo()) { UpdateTimelineUI(); ShowToast("Undo applied", "#0071E3"); }
        }

        private void RedoBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_timeline.Redo()) { UpdateTimelineUI(); ShowToast("Redo applied", "#0071E3"); }
        }

        private void ClearClipsBtn_Click(object sender, RoutedEventArgs e)
        {
            _timeline.ClearAllSegments();
            UpdateTimelineUI();
            ShowToast("Cleared all clips — mark new clips with I & O");
        }

        private void ResetAllBtn_Click(object sender, RoutedEventArgs e)
        {
            _timeline.ResetToFullRange();
            UpdateTimelineUI();
            ShowToast("Reset to full range");
        }

        /* ====================================================================
           PLAYBACK, KEYFRAMES, SPEED & JUMP CONTROLS
           ==================================================================== */
        private void SetPlayButtonState(bool playing)
        {
            _isPlaying = playing;
            if (PlayIconPath != null) PlayIconPath.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
            if (PauseIconPath != null) PauseIconPath.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            if (_activeDrag != null || _currentFilePath == null || _timeline.Duration <= 0) return;

            double cur = _player.PositionSeconds;

            if (_isPlaying)
            {
                var nav = _timeline.EvaluatePlayback(cur, SkipGapsCheckBox.IsChecked == true, LoopRangeCheckBox.IsChecked == true);
                if (nav.ShouldPause) PauseVideo();
                if (nav.ShouldSeek)
                {
                    _player.PositionSeconds = nav.TargetTime;
                    cur = nav.TargetTime;
                }

                if (_zoomLevel > 1.01)
                {
                    double vEnd = _viewStart + ViewDuration;
                    if (cur > vEnd || cur < _viewStart)
                    {
                        _viewStart = cur - ViewDuration * 0.15;
                        ClampViewStart();
                        RenderAllTimelineLayers();
                    }
                }
            }

            CurrentTimecodeText.Text = MediaEngineService.FormatTimecode(cur);
            CurrentFrameText.Text = _isAudioFile
                ? $"S: {(int)Math.Round(cur * 100)}"
                : $"F: {(int)Math.Round(cur * _fps)}";
            UpdatePlayheadPosition(cur);
            if (_isAudioFile) UpdateAudioStagePlayhead(cur);
        }

        private void TogglePlay()
        {
            if (_currentFilePath == null) return;
            if (_isPlaying)
            {
                PauseVideo();
            }
            else
            {
                double startAt = _timeline.GetPlayStartPosition(_player.PositionSeconds);
                if (Math.Abs(startAt - _player.PositionSeconds) > 0.04)
                    _player.PositionSeconds = startAt;
                _player.Play();
                _player.SpeedRatio = _speedSteps[_speedIndex];
                SetPlayButtonState(true);
            }
        }

        private void PauseVideo()
        {
            _player.Pause();
            SetPlayButtonState(false);
        }

        private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => TogglePlay();

        private void ChangeSpeed(int delta)
        {
            _speedIndex = Math.Clamp(_speedIndex + delta, 0, _speedSteps.Length - 1);
            ApplySpeed();
        }

        private void SpeedBtn_Click(object sender, RoutedEventArgs e)
        {
            _speedIndex = (_speedIndex + 1) % _speedSteps.Length;
            ApplySpeed();
        }

        private void ApplySpeed()
        {
            double rate = _speedSteps[_speedIndex];
            _player.SpeedRatio = rate;
            SpeedBtnText.Text = $"{rate:0.##}×";
            ShowToast($"Speed: {rate:0.##}×", "#0071E3");
        }

        private void JumpToNearestKeyframe(int direction)
        {
            var kfs = _probeInfo.Keyframes;
            if (_currentFilePath == null || kfs == null || kfs.Count == 0) return;
            PauseVideo();
            double cur = _player.PositionSeconds;

            double target = direction < 0
                ? kfs.LastOrDefault(k => k < cur - 0.04)
                : kfs.FirstOrDefault(k => k > cur + 0.04);

            if (direction > 0 && target <= 0 && cur > 0) target = kfs.Last();
            SeekTo(target);
            ShowToast($"Keyframe @ {MediaEngineService.FormatTimecode(target)}", "#15803D");
        }

        private void PrevKeyframeBtn_Click(object sender, RoutedEventArgs e) => JumpToNearestKeyframe(-1);
        private void NextKeyframeBtn_Click(object sender, RoutedEventArgs e) => JumpToNearestKeyframe(1);

        private void StepFrames(int dir)
        {
            if (_currentFilePath == null) return;
            PauseVideo();
            int curFrame = (int)Math.Round(_player.PositionSeconds * _fps);
            int targetFrame = Math.Max(0, curFrame + dir * _jumpFrames);
            SeekTo((targetFrame / _fps) + 0.0001);
        }

        private void BtnFrameBack_Click(object sender, RoutedEventArgs e) => StepFrames(-1);
        private void BtnFrameFwd_Click(object sender, RoutedEventArgs e) => StepFrames(1);
        private void BtnShortBack_Click(object sender, RoutedEventArgs e) => SeekTo(_player.PositionSeconds - _jumpShortSec);
        private void BtnShortFwd_Click(object sender, RoutedEventArgs e) => SeekTo(_player.PositionSeconds + _jumpShortSec);
        private void BtnLongBack_Click(object sender, RoutedEventArgs e) => SeekTo(_player.PositionSeconds - _jumpLongSec);
        private void BtnLongFwd_Click(object sender, RoutedEventArgs e) => SeekTo(_player.PositionSeconds + _jumpLongSec);

        private void StepLongJump_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && double.TryParse(b.Tag?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                TxtLongBack.Text = Math.Max(0.5, Math.Round((_jumpLongSec + d) * 10) / 10.0).ToString(CultureInfo.InvariantCulture);
        }
        private void PresetLongJump_Click(object sender, RoutedEventArgs e) { if (sender is Button b && b.Tag != null) TxtLongBack.Text = b.Tag.ToString(); }

        private void StepShortJump_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && double.TryParse(b.Tag?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                TxtShortBack.Text = Math.Max(0.1, Math.Round((_jumpShortSec + d) * 10) / 10.0).ToString(CultureInfo.InvariantCulture);
        }
        private void PresetShortJump_Click(object sender, RoutedEventArgs e) { if (sender is Button b && b.Tag != null) TxtShortBack.Text = b.Tag.ToString(); }

        private void StepFrameJump_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int d))
                TxtFrameBack.Text = Math.Max(1, _jumpFrames + d).ToString();
        }
        private void PresetFrameJump_Click(object sender, RoutedEventArgs e) { if (sender is Button b && b.Tag != null) TxtFrameBack.Text = b.Tag.ToString(); }

        private void JumpWrap_MouseEnter(object sender, MouseEventArgs e)
        {
            _popoverCloseTimer.Stop();
            PopLongBack.IsOpen = PopShortBack.IsOpen = PopFrameBack.IsOpen =
            PopFrameFwd.IsOpen = PopShortFwd.IsOpen = PopLongFwd.IsOpen = false;

            if (sender == WrapLongBack) PopLongBack.IsOpen = true;
            else if (sender == WrapShortBack) PopShortBack.IsOpen = true;
            else if (sender == WrapFrameBack) PopFrameBack.IsOpen = true;
            else if (sender == WrapFrameFwd) PopFrameFwd.IsOpen = true;
            else if (sender == WrapShortFwd) PopShortFwd.IsOpen = true;
            else if (sender == WrapLongFwd) PopLongFwd.IsOpen = true;
        }

        private void JumpWrap_MouseLeave(object sender, MouseEventArgs e) { _popoverCloseTimer.Stop(); _popoverCloseTimer.Start(); }

        private void PopoverCloseTimer_Tick(object sender, EventArgs e)
        {
            _popoverCloseTimer.Stop();
            if (!WrapLongBack.IsMouseOver && !(PopLongBack.Child?.IsMouseOver ?? false)) PopLongBack.IsOpen = false;
            if (!WrapShortBack.IsMouseOver && !(PopShortBack.Child?.IsMouseOver ?? false)) PopShortBack.IsOpen = false;
            if (!WrapFrameBack.IsMouseOver && !(PopFrameBack.Child?.IsMouseOver ?? false)) PopFrameBack.IsOpen = false;
            if (!WrapFrameFwd.IsMouseOver && !(PopFrameFwd.Child?.IsMouseOver ?? false)) PopFrameFwd.IsOpen = false;
            if (!WrapShortFwd.IsMouseOver && !(PopShortFwd.Child?.IsMouseOver ?? false)) PopShortFwd.IsOpen = false;
            if (!WrapLongFwd.IsMouseOver && !(PopLongFwd.Child?.IsMouseOver ?? false)) PopLongFwd.IsOpen = false;
        }

        private void TxtFrame_TextChanged(object sender, TextChangedEventArgs e) => SyncFrameText(TxtFrameBack.Text, true);
        private void TxtFrameFwd_TextChanged(object sender, TextChangedEventArgs e) => SyncFrameText(TxtFrameFwd.Text, false);
        private void SyncFrameText(string val, bool fromBack)
        {
            if (!IsLoaded) return;
            if (int.TryParse(val, out int v) && v > 0)
            {
                _jumpFrames = v;
                LblFrameBack.Text = $"-{v}f";
                LblFrameFwd.Text = $"+{v}f";
                if (fromBack && TxtFrameFwd != null && TxtFrameFwd.Text != v.ToString()) TxtFrameFwd.Text = v.ToString();
                if (!fromBack && TxtFrameBack != null && TxtFrameBack.Text != v.ToString()) TxtFrameBack.Text = v.ToString();
            }
        }

        private void TxtShort_TextChanged(object sender, TextChangedEventArgs e) => SyncShortText(TxtShortBack.Text, true);
        private void TxtShortFwd_TextChanged(object sender, TextChangedEventArgs e) => SyncShortText(TxtShortFwd.Text, false);
        private void SyncShortText(string val, bool fromBack)
        {
            if (!IsLoaded) return;
            if (double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && v > 0)
            {
                _jumpShortSec = v;
                LblShortBack.Text = $"-{v}s";
                LblShortFwd.Text = $"+{v}s";
                if (fromBack && TxtShortFwd != null && TxtShortFwd.Text != val) TxtShortFwd.Text = val;
                if (!fromBack && TxtShortBack != null && TxtShortBack.Text != val) TxtShortBack.Text = val;
            }
        }

        private void TxtLong_TextChanged(object sender, TextChangedEventArgs e) => SyncLongText(TxtLongBack.Text, true);
        private void TxtLongFwd_TextChanged(object sender, TextChangedEventArgs e) => SyncLongText(TxtLongFwd.Text, false);
        private void SyncLongText(string val, bool fromBack)
        {
            if (!IsLoaded) return;
            if (double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && v > 0)
            {
                _jumpLongSec = v;
                LblLongBack.Text = $"-{v}s";
                LblLongFwd.Text = $"+{v}s";
                if (fromBack && TxtLongFwd != null && TxtLongFwd.Text != val) TxtLongFwd.Text = val;
                if (!fromBack && TxtLongBack != null && TxtLongBack.Text != val) TxtLongBack.Text = val;
            }
        }

        private void TxtFps_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            if (double.TryParse(TxtFps.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && v >= 1)
            {
                _fps = v;
                FpsBadgeText.Text = $"{_fps} FPS";
            }
        }

        /* ====================================================================
           MODE, VOLUME & KEYBOARD SHORTCUTS
           ==================================================================== */
        private void ModeTrimBtn_Click(object sender, RoutedEventArgs e)
        {
            _isExtendMode = false;
            ModeTrimBtn.Background = Brushes.White;
            ModeTrimBtn.Effect = (Effect)FindResource("PillShadow");
            ModeExtendBtn.Background = Brushes.Transparent;
            ModeExtendBtn.Effect = null;
            ExtendLoopPanel.Visibility = Visibility.Collapsed;
            UpdateTimelineUI();
        }

        private void ModeExtendBtn_Click(object sender, RoutedEventArgs e)
        {
            _isExtendMode = true;
            ModeExtendBtn.Background = Brushes.White;
            ModeExtendBtn.Effect = (Effect)FindResource("PillShadow");
            ModeTrimBtn.Background = Brushes.Transparent;
            ModeTrimBtn.Effect = null;
            ExtendLoopPanel.Visibility = Visibility.Visible;
            UpdateTimelineUI();
        }

        private void LoopCountTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            if (int.TryParse(LoopCountTextBox.Text, out int v) && v >= 2)
            {
                _loopCount = Math.Min(50, v);
                UpdateTimelineUI();
            }
        }

        private void MuteBtn_Click(object sender, RoutedEventArgs e)
        {
            _player.IsMuted = !_player.IsMuted;
            VolumeOnPath.Visibility = _player.IsMuted ? Visibility.Collapsed : Visibility.Visible;
            VolumeOffPath.Visibility = _player.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        }

        private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (IsLoaded && _player != null) _player.Volume = e.NewValue;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBox) return;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

            if (ctrl)
            {
                switch (e.Key)
                {
                    case Key.Z:
                        e.Handled = true;
                        if (shift) RedoBtn_Click(null, null); else UndoBtn_Click(null, null);
                        return;
                    case Key.Y:
                        e.Handled = true;
                        RedoBtn_Click(null, null);
                        return;
                    case Key.S:
                        e.Handled = true;
                        if (shift) SaveAsBtn_Click(null, null); else DirectExportBtn_Click(null, null);
                        return;
                    case Key.E:
                        e.Handled = true;
                        DirectExportBtn_Click(null, null);
                        return;
                    case Key.O:
                        e.Handled = true;
                        OpenVideoBtn_Click(null, null);
                        return;
                }
            }

            switch (e.Key)
            {
                case Key.OemComma: e.Handled = true; StepFrames(-1); break;
                case Key.OemPeriod: e.Handled = true; StepFrames(1); break;
                case Key.OemOpenBrackets: e.Handled = true; SeekTo(_player.PositionSeconds - _jumpShortSec); break;
                case Key.OemCloseBrackets: e.Handled = true; SeekTo(_player.PositionSeconds + _jumpShortSec); break;
                case Key.Left: e.Handled = true; SeekTo(_player.PositionSeconds - _jumpLongSec); break;
                case Key.Right: e.Handled = true; SeekTo(_player.PositionSeconds + _jumpLongSec); break;
                case Key.Up: e.Handled = true; ChangeSpeed(1); break;
                case Key.Down: e.Handled = true; ChangeSpeed(-1); break;
                case Key.K: e.Handled = true; JumpToNearestKeyframe(-1); break;
                case Key.L: e.Handled = true; JumpToNearestKeyframe(1); break;
                case Key.Space: e.Handled = true; TogglePlay(); break;
                case Key.I: e.Handled = true; MarkClipIn(); break;
                case Key.O: e.Handled = true; MarkClipOut(); break;
                case Key.S: e.Handled = true; SplitClipAtPlayhead(); break;
                case Key.R: e.Handled = true; RotateVideo90(); break;
            }
        }

        /* ====================================================================
           ULTRA-FAST INSTANT SAVE (USES CACHED PEAK & SINGLE-PASS ENGINE)
           ==================================================================== */
        private async void DirectExportBtn_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteExportAsync(askSaveLocation: false);
        }

        private async void SaveAsBtn_Click(object sender, RoutedEventArgs e)
        {
            await ExecuteExportAsync(askSaveLocation: true);
        }

        private async Task ExecuteExportAsync(bool askSaveLocation)
        {
            if (_currentFilePath == null)
            {
                ShowToast("Open a video or audio file first", "#F59E0B");
                return;
            }

            var intervals = _timeline.ComputeExportIntervals(_isExtendMode, _loopCount);
            if (intervals.Count == 0)
            {
                ShowToast("No clips selected! Mark at least one clip with I & O", "#EF4444");
                return;
            }

            bool applyNormalize = NormalizeAudioToggle.IsChecked == true;
            string autoPath = MediaEngineService.GenerateSmartOutputPath(
                _currentFilePath, _timeline.Segments.Count, _isExtendMode, _loopCount, applyNormalize, _rotationDegrees);
            string targetPath = autoPath;

            if (askSaveLocation)
            {
                string ext = IOPath.GetExtension(_currentFilePath);
                var sfd = new SaveFileDialog
                {
                    Title = "Save Studio Media (Same Format & Settings)",
                    InitialDirectory = IOPath.GetDirectoryName(autoPath),
                    FileName = IOPath.GetFileName(autoPath),
                    Filter = $"Same Format (*{ext})|*{ext}|All Files (*.*)|*.*"
                };
                if (sfd.ShowDialog() != true) return;
                targetPath = sfd.FileName;
            }

            DirectExportBtn.IsEnabled = false;
            SaveAsBtn.IsEnabled = false;
            string origLabel = ExportBtnLabelText.Text;
            ExportBtnLabelText.Text = applyNormalize ? "Mastering..." : "Saving...";

            try
            {
                var result = await _mediaEngine.ExportSegmentsAsync(
                    _currentFilePath,
                    targetPath,
                    intervals,
                    _isAudioFile,
                    applyNormalize,
                    _probeInfo,
                    knownSourcePeakDb: _detectedSourcePeakDb, rotationDegrees: _rotationDegrees);

                _lastExportedFilePath = result.OutputPath;
                OpenExportFolderBtn.Visibility = Visibility.Visible;

                string durStr = MediaEngineService.FormatTimecode(result.FinalDuration);
                FinalDurationGreenText.Text = durStr;
                ExportBtnTimePill.Text = durStr;

                string boostNote = result.AppliedGainDb > 0.15
                    ? $" · +{result.AppliedGainDb:0.1} dB"
                    : (applyNormalize ? " · Optimal" : "");

                ShowToast($"Saved {IOPath.GetFileName(result.OutputPath)} ({result.ElapsedMs}ms{boostNote})", "#22C55E", showOpenFolderAction: true);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Export error: {ex.Message}", "Export Info", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                ExportBtnLabelText.Text = origLabel;
                DirectExportBtn.IsEnabled = true;
                SaveAsBtn.IsEnabled = true;
            }
        }
    }
}