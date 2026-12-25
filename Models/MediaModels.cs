#nullable disable
using System;
using System.Collections.Generic;

namespace VideoCutter.Models
{
    public class KeepSegment
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public double Start { get; set; }
        public double End { get; set; }
        public double Duration => Math.Max(0, End - Start);

        public KeepSegment Clone() => new KeepSegment
        {
            Id = this.Id,
            Start = this.Start,
            End = this.End
        };
    }

    public class EditSnapshot
    {
        public List<KeepSegment> Segments { get; set; } = new List<KeepSegment>();
        public bool IsUntouchedDefault { get; set; }
    }

    public struct PacketMeta
    {
        public double Pts;
        public double Duration;
        public bool IsKeyframe;
    }

    public class MediaProbeInfo
    {
        public double Duration { get; set; }
        public string AudioCodec { get; set; } = "aac";
        public int AudioBitrateKbps { get; set; } = 192;
        public int AudioSampleRate { get; set; } = 44100;
        public double DetectedFps { get; set; } = 30.0;
        public List<PacketMeta> Packets { get; set; } = new List<PacketMeta>();
        public List<double> Keyframes { get; set; } = new List<double>();
    }

    public class ExportResult
    {
        public string OutputPath { get; set; }
        public double FinalDuration { get; set; }
        public double AppliedGainDb { get; set; }
        public long ElapsedMs { get; set; }
        public int SegmentCount { get; set; }
    }
}