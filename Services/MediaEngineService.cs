#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using VideoCutter.Models;

namespace VideoCutter.Services
{
    public class MediaEngineService
    {
        public static readonly HashSet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".wma", ".opus", ".aiff"
        };

        public string FfmpegPath { get; private set; }
        public bool HasFfmpeg => !string.IsNullOrEmpty(FfmpegPath);
        public double? LastWaveformPeakDb { get; private set; }

        public static bool IsAudioFile(string path)
            => !string.IsNullOrEmpty(path) && AudioExtensions.Contains(Path.GetExtension(path));

        public static string FormatTimecode(double sec)
        {
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) sec = 0;
            TimeSpan ts = TimeSpan.FromSeconds(sec);
            return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}:{2:D2}.{3:D3}",
                (int)ts.TotalHours, ts.Minutes, ts.Seconds, ts.Milliseconds);
        }

        public static string FormatShortTime(double sec)
        {
            if (double.IsNaN(sec) || sec < 0) sec = 0;
            int mins = (int)(sec / 60);
            double rem = sec % 60;
            return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:00.0}", mins, rem);
        }

        public static string FormatRulerLabel(double sec, bool showDecimals)
        {
            if (double.IsNaN(sec) || sec < 0) sec = 0;
            TimeSpan ts = TimeSpan.FromSeconds(sec);
            if (ts.TotalHours >= 1)
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:D2}:{2:D2}", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
            if (showDecimals)
                return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:00.0}", (int)ts.TotalMinutes, ts.Seconds + ts.Milliseconds / 1000.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}", (int)ts.TotalMinutes, ts.Seconds);
        }

        private static string FmtSec(double sec)
            => Math.Max(0, sec).ToString("0.###", CultureInfo.InvariantCulture);

        /* ====================================================================
           ZERO-LEFTOVER FFMPEG DETECTION / SESSION EXTRACTION (NO FFPROBE)
           ==================================================================== */
        public void DetectOrExtractBinaries()
        {
            string localFfmpeg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(localFfmpeg))
            {
                FfmpegPath = localFfmpeg;
                return;
            }

            string sessionFfmpeg = Path.Combine(TempWorkspaceManager.GetSessionDir(), "ffmpeg.exe");
            if (ExtractEmbeddedFfmpeg(sessionFfmpeg) && File.Exists(sessionFfmpeg))
            {
                FfmpegPath = sessionFfmpeg;
                return;
            }

            FfmpegPath = FindInPath("ffmpeg.exe");
        }

        public void CleanupSession() => TempWorkspaceManager.CleanupCurrentSession();

        private static bool ExtractEmbeddedFfmpeg(string targetPath)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                string manifestName = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
                if (manifestName == null) return false;

                using var stream = asm.GetManifestResourceStream(manifestName);
                if (stream == null) return false;

                if (File.Exists(targetPath) && new FileInfo(targetPath).Length == stream.Length)
                    return true;

                using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                stream.CopyTo(fs);
                return true;
            }
            catch { return false; }
        }

        private static string FindInPath(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string p in pathEnv.Split(Path.PathSeparator))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    string full = Path.Combine(p.Trim(), exeName);
                    if (File.Exists(full)) return full;
                }
                catch { }
            }
            return null;
        }

        public static string GenerateSmartOutputPath(
            string inputPath, int segmentCount, bool isExtendMode, int loopCount, bool normalized, int rotationDegrees = 0)
        {
            string dir = Path.GetDirectoryName(inputPath) ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string baseName = Path.GetFileNameWithoutExtension(inputPath);
            string ext = Path.GetExtension(inputPath);

            string modeTag = isExtendMode
                ? $"_loop{loopCount}x"
                : (segmentCount > 1 ? $"_{segmentCount}clips" : "_cut");
            string rotTag = rotationDegrees != 0 ? $"_r{rotationDegrees}" : "";
            string normTag = normalized ? "_norm" : "";
            string baseCandidate = $"{baseName}{modeTag}{rotTag}{normTag}";

            string fullPath = Path.Combine(dir, baseCandidate + ext);
            int counter = 2;
            while (File.Exists(fullPath))
            {
                fullPath = Path.Combine(dir, $"{baseCandidate}_{counter}{ext}");
                counter++;
            }
            return fullPath;
        }

        /* ====================================================================
           ULTRA-LIGHTWEIGHT PROBE VIA FFMPEG -i (ZERO FFPROBE, ZERO PACKET RAM)
           ==================================================================== */
        public async Task<MediaProbeInfo> ProbeMediaAsync(string path, bool isAudioFile, CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                var info = new MediaProbeInfo();

                if (HasFfmpeg)
                {
                    string stderr = ReadFfmpegProbeStderr(path);
                    ParseProbeStderr(stderr, info);
                }

                if (ct.IsCancellationRequested || isAudioFile) return info;

                // Instant keyframe-only scan for MP4/MOV/M4V via native C# box parser (no PacketMeta RAM bloat)
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".mp4" or ".mov" or ".m4v")
                {
                    try
                    {
                        var mp4Info = Mp4StreamCopyEngine.InspectVideoTrack(path);
                        if (mp4Info != null && mp4Info.SampleCount > 0)
                        {
                            for (int i = 0; i < mp4Info.SampleCount; i++)
                            {
                                if (mp4Info.IsKeyframe[i])
                                    info.Keyframes.Add((double)mp4Info.SampleDts[i] / mp4Info.Timescale);
                            }
                            if (mp4Info.DetectedFps >= 10 && mp4Info.DetectedFps <= 240)
                                info.DetectedFps = Math.Round(mp4Info.DetectedFps, 2);
                        }
                    }
                    catch { }
                }

                return info;
            }, ct);
        }

        private string ReadFfmpegProbeStderr(string path)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = FfmpegPath,
                    Arguments = $"-hide_banner -i \"{path}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(4000);
                return stderr ?? "";
            }
            catch { return ""; }
        }

        private static void ParseProbeStderr(string stderr, MediaProbeInfo info)
        {
            if (string.IsNullOrEmpty(stderr)) return;

            var durM = Regex.Match(stderr, @"Duration:\s*(\d+):(\d+):([\d\.]+)");
            if (durM.Success &&
                int.TryParse(durM.Groups[1].Value, out int h) &&
                int.TryParse(durM.Groups[2].Value, out int m) &&
                double.TryParse(durM.Groups[3].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double s))
            {
                info.Duration = h * 3600.0 + m * 60.0 + s;
            }

            var fpsM = Regex.Match(stderr, @"Stream[^\r\n]*Video:[^\r\n]*?(\d+(?:\.\d+)?)\s*fps");
            if (fpsM.Success && double.TryParse(fpsM.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double fps) && fps >= 10 && fps <= 240)
                info.DetectedFps = Math.Round(fps, 2);

            var audioLine = Regex.Match(stderr, @"Stream[^\r\n]*Audio:[^\r\n]+");
            if (audioLine.Success)
            {
                string line = audioLine.Value;
                var cM = Regex.Match(line, @"Audio:\s*([a-zA-Z0-9_]+)");
                if (cM.Success) info.AudioCodec = cM.Groups[1].Value.Trim();

                var srM = Regex.Match(line, @"(\d+)\s*Hz");
                if (srM.Success && int.TryParse(srM.Groups[1].Value, out int sr) && sr >= 8000)
                    info.AudioSampleRate = sr;

                var brM = Regex.Match(line, @"(\d+)\s*kb/s");
                if (brM.Success && int.TryParse(brM.Groups[1].Value, out int br) && br >= 32)
                    info.AudioBitrateKbps = Math.Clamp(br, 64, 512);
            }
        }

        /* ====================================================================
           SINGLE-PASS WAVEFORM + PEAK dB EXTRACTION (HALF CPU/IO, LOW RAM)
           ==================================================================== */
        public async Task<List<float>> ExtractWaveformPeaksAsync(string path, int peaksPerSec = 20, CancellationToken ct = default)
        {
            LastWaveformPeakDb = null;
            if (!HasFfmpeg) return new List<float>();

            return await Task.Run(() =>
            {
                var list = new List<float>(2048);
                int globalMaxAbs = 0;

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = FfmpegPath,
                        Arguments = $"-hide_banner -loglevel error -vn -sn -dn -i \"{path}\" -ac 1 -ar 2000 -f s16le pipe:1",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    };
                    using var p = Process.Start(psi);
                    var stdout = p.StandardOutput.BaseStream;
                    byte[] buffer = new byte[16384];
                    int samplesPerBin = Math.Max(1, 2000 / peaksPerSec);
                    int sampleCount = 0;
                    int binMax = 0;
                    bool hasLeftover = false;
                    byte leftoverByte = 0;

                    int bytesRead;
                    while ((bytesRead = stdout.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            try { p.Kill(); } catch { }
                            return list;
                        }

                        int offset = 0;
                        if (hasLeftover)
                        {
                            short s = (short)(leftoverByte | (buffer[0] << 8));
                            int abs = s == short.MinValue ? 32768 : Math.Abs(s);
                            if (abs > binMax) binMax = abs;
                            if (abs > globalMaxAbs) globalMaxAbs = abs;
                            sampleCount++;
                            if (sampleCount >= samplesPerBin) { list.Add(binMax / 32768f); binMax = 0; sampleCount = 0; }
                            offset = 1;
                            hasLeftover = false;
                        }

                        for (int i = offset; i + 1 < bytesRead; i += 2)
                        {
                            short s = (short)(buffer[i] | (buffer[i + 1] << 8));
                            int abs = s == short.MinValue ? 32768 : Math.Abs(s);
                            if (abs > binMax) binMax = abs;
                            if (abs > globalMaxAbs) globalMaxAbs = abs;
                            sampleCount++;
                            if (sampleCount >= samplesPerBin) { list.Add(binMax / 32768f); binMax = 0; sampleCount = 0; }
                        }

                        if ((bytesRead - offset) % 2 == 1)
                        {
                            leftoverByte = buffer[bytesRead - 1];
                            hasLeftover = true;
                        }
                    }

                    if (sampleCount > 0) list.Add(binMax / 32768f);
                    p.WaitForExit(3000);
                }
                catch { }

                if (globalMaxAbs > 0)
                    LastWaveformPeakDb = Math.Round(20.0 * Math.Log10(globalMaxAbs / 32768.0), 1);

                return list;
            }, ct);
        }

        public Task<double?> MeasureMaxVolumeDbAsync(string mediaFile, CancellationToken ct = default)
        {
            if (LastWaveformPeakDb.HasValue)
                return Task.FromResult(LastWaveformPeakDb);
            if (!HasFfmpeg) return Task.FromResult<double?>(null);
            return Task.Run(() => MeasureMaxVolumeDbSync(mediaFile), ct);
        }

        private double? MeasureMaxVolumeDbSync(string mediaFile)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = FfmpegPath,
                    Arguments = $"-hide_banner -vn -sn -dn -threads 0 -i \"{mediaFile}\" -af volumedetect -f null NUL",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(15000);

                var m = Regex.Match(stderr, @"max_volume:\s*([-\d\.]+)\s*dB");
                if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double maxDb))
                    return maxDb;
            }
            catch { }
            return null;
        }

        /* ====================================================================
           AUTO-SPEECH SEGMENT DETECTION
           ==================================================================== */
        public async Task<List<KeepSegment>> DetectSpeechSegmentsAsync(
            string path, double totalDuration, double noiseDb = -35.0, double minSilenceSec = 0.7, double speechPadSec = 0.12, CancellationToken ct = default)
        {
            if (!HasFfmpeg || totalDuration <= 0.1) return new List<KeepSegment>();

            return await Task.Run(() =>
            {
                var silences = new List<(double Start, double End)>();
                var psi = new ProcessStartInfo
                {
                    FileName = FfmpegPath,
                    Arguments = string.Format(CultureInfo.InvariantCulture,
                        "-hide_banner -vn -sn -dn -i \"{0}\" -af \"silencedetect=noise={1:0.#}dB:d={2:0.##}\" -f null NUL",
                        path, noiseDb, minSilenceSec),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit(30000);

                double? curStart = null;
                foreach (string line in stderr.Split('\n'))
                {
                    var ms = Regex.Match(line, @"silence_start:\s*([\d\.]+)");
                    if (ms.Success && double.TryParse(ms.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double s))
                    { curStart = s; continue; }

                    var me = Regex.Match(line, @"silence_end:\s*([\d\.]+)");
                    if (me.Success && curStart.HasValue && double.TryParse(me.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double en))
                    { silences.Add((curStart.Value, en)); curStart = null; }
                }

                if (curStart.HasValue && totalDuration > curStart.Value + 0.4)
                    silences.Add((curStart.Value, totalDuration));

                if (silences.Count == 0) return new List<KeepSegment>();

                var kept = new List<(double Start, double End)> { (0.0, totalDuration) };
                foreach (var sil in silences)
                {
                    double cutS = sil.Start <= 0.15 ? 0.0 : sil.Start + speechPadSec;
                    double cutE = (totalDuration - sil.End) <= 0.15 ? totalDuration : sil.End - speechPadSec;
                    if (cutE - cutS < 0.25) continue;

                    var next = new List<(double Start, double End)>();
                    foreach (var seg in kept)
                    {
                        if (cutE <= seg.Start || cutS >= seg.End) next.Add(seg);
                        else
                        {
                            if (cutS > seg.Start + 0.05) next.Add((seg.Start, cutS));
                            if (cutE < seg.End - 0.05) next.Add((cutE, seg.End));
                        }
                    }
                    kept = next;
                }

                return kept
                    .Where(k => k.End - k.Start >= 0.08)
                    .Select(k => new KeepSegment { Start = k.Start, End = k.End })
                    .ToList();
            }, ct);
        }

        /* ====================================================================
           ULTRA-FAST SINGLE-PASS EXPORT + LOSSLESS 90-DEGREE METADATA ROTATION
           ==================================================================== */
        public async Task<ExportResult> ExportSegmentsAsync(
            string inputPath,
            string outputPath,
            List<(double Start, double End)> intervals,
            bool isAudioFile,
            bool normalizeAudio,
            MediaProbeInfo sourceSpecs,
            CancellationToken ct = default,
            double? knownSourcePeakDb = null,
            int rotationDegrees = 0)
        {
            return await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();

                if (!HasFfmpeg)
                {
                    if (isAudioFile)
                        throw new InvalidOperationException("FFmpeg engine is required for audio editing.");
                    double nativeDur = Mp4StreamCopyEngine.ExportStreamCopy(inputPath, outputPath, intervals);
                    sw.Stop();
                    return new ExportResult { OutputPath = outputPath, FinalDuration = nativeDur, ElapsedMs = sw.ElapsedMilliseconds, SegmentCount = intervals.Count };
                }

                string ext = Path.GetExtension(inputPath);
                string extLower = ext.ToLowerInvariant();
                string mapArgs = isAudioFile ? "-vn -sn -dn" : "-map 0:v? -map 0:a? -sn -dn";

                // FFmpeg display_rotation is counter-clockwise: clockwise 90 => -90, 180 => 180, 270 => 90
                int normRot = ((rotationDegrees % 360) + 360) % 360;
                string rotInputArg = (!isAudioFile && normRot != 0)
                    ? $"-display_rotation:v:0 {(normRot == 90 ? -90 : (normRot == 270 ? 90 : 180))} "
                    : "";

                double appliedGainDb = 0.0;
                if (normalizeAudio)
                {
                    double? peakDb = knownSourcePeakDb ?? LastWaveformPeakDb ?? MeasureMaxVolumeDbSync(inputPath);
                    if (peakDb.HasValue && peakDb.Value < -1.2 && peakDb.Value > -85.0)
                        appliedGainDb = Math.Round(Math.Min(32.0, -1.0 - peakDb.Value), 2);
                }

                bool needAudioBoost = appliedGainDb >= 0.20;
                string audioFilterArgs = "";
                if (needAudioBoost)
                {
                    string gainStr = appliedGainDb.ToString("0.00", CultureInfo.InvariantCulture);
                    string encArgs = BuildFastSameFormatAudioEncodeArgs(extLower, sourceSpecs);
                    audioFilterArgs = isAudioFile
                        ? $"-af \"volume={gainStr}dB\" {encArgs}"
                        : $"-c:v copy -af \"volume={gainStr}dB\" {encArgs}";
                }

                if (intervals.Count == 1)
                {
                    string sSec = FmtSec(intervals[0].Start);
                    string dSec = FmtSec(Math.Max(0.03, intervals[0].End - intervals[0].Start));
                    string codecPart = needAudioBoost ? audioFilterArgs : "-c copy";

                    RunSilentProcess(FfmpegPath,
                        $"-hide_banner -loglevel error -y -threads 0 -ss {sSec} {rotInputArg}-i \"{inputPath}\" -t {dSec} {mapArgs} {codecPart} -avoid_negative_ts make_zero \"{outputPath}\"");
                }
                else
                {
                    string tempDir = TempWorkspaceManager.CreateSameDriveExportTemp(Path.GetDirectoryName(outputPath));
                    try
                    {
                        var listBuilder = new StringBuilder();
                        for (int i = 0; i < intervals.Count; i++)
                        {
                            string segFile = Path.Combine(tempDir, $"s{i}{ext}");
                            string sSec = FmtSec(intervals[i].Start);
                            string dSec = FmtSec(Math.Max(0.03, intervals[i].End - intervals[i].Start));

                            RunSilentProcess(FfmpegPath,
                                $"-hide_banner -loglevel error -y -ss {sSec} -i \"{inputPath}\" -t {dSec} {mapArgs} -c copy -avoid_negative_ts make_zero \"{segFile}\"");
                            listBuilder.AppendLine($"file '{segFile.Replace("'", "'\\''")}'");
                        }

                        string listFile = Path.Combine(tempDir, "concat.txt");
                        File.WriteAllText(listFile, listBuilder.ToString(), new UTF8Encoding(false));

                        string concatCodecPart = needAudioBoost ? audioFilterArgs : "-c copy";
                        RunSilentProcess(FfmpegPath,
                            $"-hide_banner -loglevel error -y -threads 0 -f concat -safe 0 {rotInputArg}-i \"{listFile}\" {mapArgs} {concatCodecPart} \"{outputPath}\"");
                    }
                    finally
                    {
                        try { Directory.Delete(tempDir, true); } catch { }
                    }
                }

                double finalDur = intervals.Sum(iv => Math.Max(0, iv.End - iv.Start));
                if (File.Exists(outputPath))
                {
                    var outProbe = new MediaProbeInfo();
                    ParseProbeStderr(ReadFfmpegProbeStderr(outputPath), outProbe);
                    if (outProbe.Duration > 0.01) finalDur = outProbe.Duration;
                }

                sw.Stop();
                return new ExportResult
                {
                    OutputPath = outputPath,
                    FinalDuration = finalDur,
                    AppliedGainDb = appliedGainDb,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    SegmentCount = intervals.Count
                };
            }, ct);
        }

        private static string BuildFastSameFormatAudioEncodeArgs(string extLower, MediaProbeInfo specs)
        {
            int br = Math.Clamp(specs?.AudioBitrateKbps ?? 192, 96, 320);
            int sr = (specs?.AudioSampleRate ?? 44100) >= 8000 ? (specs?.AudioSampleRate ?? 44100) : 44100;

            return extLower switch
            {
                ".mp3" => $"-c:a libmp3lame -b:a {br}k -ar {sr} -compression_level 2",
                ".wav" => "-c:a pcm_s16le",
                ".flac" => "-c:a flac -compression_level 1",
                ".ogg" => $"-c:a libvorbis -b:a {br}k",
                ".opus" => $"-c:a libopus -b:a {br}k",
                ".wma" => $"-c:a wmav2 -b:a {br}k",
                ".m4a" or ".aac" or ".mp4" or ".mov" or ".m4v" => $"-c:a aac -b:a {br}k -ar {sr}",
                ".webm" => $"-c:a libopus -b:a {br}k",
                _ => $"-c:a aac -b:a {br}k"
            };
        }

        private static void RunSilentProcess(string exe, string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0 && !string.IsNullOrWhiteSpace(err))
                throw new Exception(err.Trim());
        }
    }
}