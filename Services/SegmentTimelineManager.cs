#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using VideoCutter.Models;

namespace VideoCutter.Services
{
    public class SegmentTimelineManager
    {
        private readonly List<KeepSegment> _segments = new List<KeepSegment>();
        private readonly Stack<EditSnapshot> _undoStack = new Stack<EditSnapshot>();
        private readonly Stack<EditSnapshot> _redoStack = new Stack<EditSnapshot>();

        public double Duration { get; private set; }
        public double? PendingInTime { get; private set; }
        public bool IsUntouchedDefault { get; private set; } = true;

        public IReadOnlyList<KeepSegment> Segments => _segments;
        public bool CanUndo => _undoStack.Count > 0;
        public bool CanRedo => _redoStack.Count > 0;

        public void Reset(double duration)
        {
            Duration = Math.Max(0, duration);
            PendingInTime = null;
            IsUntouchedDefault = true;
            _undoStack.Clear();
            _redoStack.Clear();
            _segments.Clear();

            if (Duration > 0.01)
                _segments.Add(new KeepSegment { Start = 0, End = Duration });
        }

        public void SetDurationIfUnset(double duration)
        {
            if (Duration <= 0.01 && duration > 0.01)
            {
                Duration = duration;
                if (_segments.Count == 0 && IsUntouchedDefault)
                    _segments.Add(new KeepSegment { Start = 0, End = Duration });
            }
        }

        private EditSnapshot CaptureSnapshot() => new EditSnapshot
        {
            IsUntouchedDefault = IsUntouchedDefault,
            Segments = _segments.Select(s => s.Clone()).ToList()
        };

        private void RestoreSnapshot(EditSnapshot snap)
        {
            IsUntouchedDefault = snap.IsUntouchedDefault;
            _segments.Clear();
            _segments.AddRange(snap.Segments.Select(s => s.Clone()));
            PendingInTime = null;
        }

        public void PushUndo()
        {
            _undoStack.Push(CaptureSnapshot());
            _redoStack.Clear();
        }

        public bool Undo()
        {
            if (_undoStack.Count == 0) return false;
            _redoStack.Push(CaptureSnapshot());
            RestoreSnapshot(_undoStack.Pop());
            return true;
        }

        public bool Redo()
        {
            if (_redoStack.Count == 0) return false;
            _undoStack.Push(CaptureSnapshot());
            RestoreSnapshot(_redoStack.Pop());
            return true;
        }

        public (bool Success, string Message) MarkIn(double time)
        {
            if (Duration <= 0.01) return (false, "Load a video or audio file first");
            double t = Math.Clamp(time, 0, Duration);
            PendingInTime = t;
            return (true, $"Clip Start (In) @ {MediaEngineService.FormatTimecode(t)} · Seek & press O");
        }

        public (bool Success, string Message) MarkOut(double time)
        {
            if (Duration <= 0.01) return (false, "Load a video or audio file first");
            double t = Math.Clamp(time, 0, Duration);

            if (PendingInTime.HasValue)
            {
                double s = Math.Min(PendingInTime.Value, t);
                double e = Math.Max(PendingInTime.Value, t);
                if (e - s < 0.04)
                    return (false, "Clip range is too short. Move playhead first.");

                PushUndo();
                if (IsUntouchedDefault)
                {
                    _segments.Clear();
                    IsUntouchedDefault = false;
                }

                _segments.Add(new KeepSegment { Start = s, End = e });
                PendingInTime = null;
                NormalizeSegments();
                return (true, $"Added Clip ({MediaEngineService.FormatShortTime(s)}–{MediaEngineService.FormatShortTime(e)}) · Total {_segments.Count}");
            }

            // Quick trim end on untouched default clip: [0 .. t]
            if (IsUntouchedDefault)
            {
                if (t < 0.04) return (false, "Move playhead forward before marking Out (O)");
                PushUndo();
                IsUntouchedDefault = false;
                _segments.Clear();
                _segments.Add(new KeepSegment { Start = 0, End = t });
                return (true, $"Clip #1 set to 00:00.0–{MediaEngineService.FormatShortTime(t)}");
            }

            // If playhead is inside an existing clip, trim that clip's end to playhead
            var inside = _segments.FirstOrDefault(s => t > s.Start + 0.04 && t < s.End - 0.01);
            if (inside != null)
            {
                PushUndo();
                inside.End = t;
                NormalizeSegments();
                return (true, $"Trimmed clip end to {MediaEngineService.FormatShortTime(t)}");
            }

            return (false, "First mark Clip Start (I), then press Out (O)");
        }

        public (bool Success, string Message) SplitAt(double time)
        {
            if (Duration <= 0.01) return (false, "Load a video or audio file first");
            double t = Math.Clamp(time, 0, Duration);

            int idx = _segments.FindIndex(s => t > s.Start + 0.08 && t < s.End - 0.08);
            if (idx < 0)
                return (false, "Place playhead inside an active clip to split (S)");

            PushUndo();
            IsUntouchedDefault = false;
            var target = _segments[idx];
            double origEnd = target.End;
            target.End = t;
            _segments.Insert(idx + 1, new KeepSegment { Start = t, End = origEnd });
            return (true, $"Split @ {MediaEngineService.FormatShortTime(t)} · {_segments.Count} clips");
        }

        public bool RemoveSegment(string id)
        {
            if (!_segments.Any(s => s.Id == id)) return false;
            PushUndo();
            IsUntouchedDefault = false;
            _segments.RemoveAll(s => s.Id == id);
            return true;
        }

        public void ClearAllSegments()
        {
            if (_segments.Count == 0 && !PendingInTime.HasValue) return;
            PushUndo();
            IsUntouchedDefault = false;
            PendingInTime = null;
            _segments.Clear();
        }

        public void ResetToFullRange()
        {
            PushUndo();
            PendingInTime = null;
            IsUntouchedDefault = true;
            _segments.Clear();
            if (Duration > 0.01)
                _segments.Add(new KeepSegment { Start = 0, End = Duration });
        }

        public void ReplaceSegments(List<KeepSegment> newSegments)
        {
            PushUndo();
            IsUntouchedDefault = false;
            PendingInTime = null;
            _segments.Clear();
            _segments.AddRange(newSegments);
            NormalizeSegments();
        }

        public KeepSegment FindById(string id) => _segments.FirstOrDefault(s => s.Id == id);

        public void UpdateSegmentStart(string id, double newStart, double minGap)
        {
            var seg = FindById(id);
            if (seg == null) return;
            IsUntouchedDefault = false;
            seg.Start = Math.Clamp(newStart, 0, Math.Max(0, seg.End - minGap));
        }

        public void UpdateSegmentEnd(string id, double newEnd, double minGap)
        {
            var seg = FindById(id);
            if (seg == null) return;
            IsUntouchedDefault = false;
            seg.End = Math.Clamp(newEnd, Math.Min(Duration, seg.Start + minGap), Duration);
        }

        public void NormalizeSegments()
        {
            var ordered = _segments
                .Select(s => new KeepSegment
                {
                    Id = s.Id,
                    Start = Math.Clamp(Math.Min(s.Start, s.End), 0, Duration),
                    End = Math.Clamp(Math.Max(s.Start, s.End), 0, Duration)
                })
                .Where(s => s.End - s.Start >= 0.03)
                .OrderBy(s => s.Start)
                .ToList();

            _segments.Clear();
            foreach (var seg in ordered)
            {
                // Merge ONLY true overlaps; preserve adjacent split clips
                if (_segments.Count > 0 && seg.Start < _segments[^1].End - 0.005)
                    _segments[^1].End = Math.Max(_segments[^1].End, seg.End);
                else
                    _segments.Add(seg);
            }
        }

        public double TotalKeptSinglePassDuration() => _segments.Sum(s => s.Duration);

        public double TotalRemovedDuration() => Math.Max(0, Duration - TotalKeptSinglePassDuration());

        public List<(double Start, double End)> ComputeExportIntervals(bool isExtendMode, int loopCount)
        {
            var baseList = _segments
                .Where(s => s.Duration >= 0.03)
                .OrderBy(s => s.Start)
                .Select(s => (s.Start, s.End))
                .ToList();

            if (!isExtendMode || baseList.Count == 0) return baseList;

            int loops = Math.Max(2, loopCount);
            var extended = new List<(double Start, double End)>(baseList.Count * loops);
            for (int i = 0; i < loops; i++) extended.AddRange(baseList);
            return extended;
        }

        public (double ExactDuration, double MathDuration, bool IsSnapped) CalculateExactDuration(
            IReadOnlyList<PacketMeta> packets, bool isAudio, bool isExtendMode, int loopCount)
        {
            var intervals = ComputeExportIntervals(isExtendMode, loopCount);
            if (intervals.Count == 0) return (0, 0, false);

            double mathDur = 0;
            for (int i = 0; i < intervals.Count; i++)
                mathDur += Math.Max(0, intervals[i].End - intervals[i].Start);

            if (isAudio || packets == null || packets.Count == 0)
                return (mathDur, mathDur, false);

            int n = packets.Count;
            double exactTotal = 0;

            for (int idx = 0; idx < intervals.Count; idx++)
            {
                var iv = intervals[idx];

                int lo = 0, hi = n - 1, sIdx = 0;
                double sTarget = iv.Start + 0.0005;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (packets[mid].Pts <= sTarget) { sIdx = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                while (sIdx > 0 && !packets[sIdx].IsKeyframe) sIdx--;

                lo = sIdx; hi = n - 1;
                int eIdx = sIdx;
                double eTarget = iv.End + 0.0005;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (packets[mid].Pts + packets[mid].Duration <= eTarget) { eIdx = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }

                double segExact = (packets[eIdx].Pts + packets[eIdx].Duration) - packets[sIdx].Pts;
                if (segExact > 0) exactTotal += segExact;
            }

            bool snapped = Math.Abs(exactTotal - mathDur) > 0.03;
            return (exactTotal, mathDur, snapped);
        }
        public double GetPlayStartPosition(double currentPos)
        {
            if (_segments.Count == 0) return currentPos;
            var inside = _segments.FirstOrDefault(s => currentPos >= s.Start - 0.04 && currentPos < s.End - 0.05);
            if (inside != null) return currentPos;
            var next = _segments.FirstOrDefault(s => s.Start > currentPos);
            return next != null ? next.Start : _segments[0].Start;
        }

        public (bool ShouldSeek, double TargetTime, bool ShouldPause) EvaluatePlayback(double curSec, bool skipGaps, bool loopPlayback)
        {
            if (_segments.Count == 0) return (false, curSec, false);

            var first = _segments[0];
            var last = _segments[^1];

            if (curSec >= last.End - 0.02)
            {
                return loopPlayback
                    ? (true, first.Start, false)
                    : (true, last.End, true);
            }

            if (skipGaps)
            {
                bool inAny = _segments.Any(s => curSec >= s.Start - 0.04 && curSec < s.End - 0.01);
                if (!inAny)
                {
                    var next = _segments.FirstOrDefault(s => s.Start > curSec + 0.01);
                    if (next != null) return (true, next.Start, false);
                    return loopPlayback ? (true, first.Start, false) : (true, last.End, true);
                }
            }

            return (false, curSec, false);
        }
    }
}