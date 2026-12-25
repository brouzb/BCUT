#nullable disable
#pragma warning disable CA2022
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace VideoCutter.Services
{
    public class Mp4BoxMeta
    {
        public string Type;
        public long Offset;
        public long Size;
        public int HeaderSize;
        public byte[] Data;
        public int BodyOffset => HeaderSize;
        public int BodyLength => Data != null ? Data.Length - HeaderSize : 0;
    }

    public class Mp4TrackTable
    {
        public Mp4BoxMeta TrakBox;
        public List<Mp4BoxMeta> TrakChildren;
        public Mp4BoxMeta Tkhd, Mdia, Mdhd, Hdlr, Minf, Stbl;
        public List<Mp4BoxMeta> MdiaChildren, MinfChildren, StblChildren;
        public uint Timescale;
        public string HandlerType;
        public int SampleCount;
        public uint[] SampleSizes;
        public long[] SampleOffsets;
        public uint[] SampleDescIdx;
        public uint[] SampleDeltas;
        public long[] SampleDts;
        public int[] SampleCto;
        public byte CttsVersion;
        public bool HasStss;
        public bool[] IsKeyframe;
        public double DetectedFps;
    }

    public class MdatSliceChunk
    {
        public long OrigStart;
        public long ByteLength;
        public int SampleCount;
        public uint DescIdx;
        public uint NewFileOffset;
    }

    public static class Mp4StreamCopyEngine
    {
        private static uint ReadU32(byte[] b, int off) => (uint)((b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3]);
        private static int ReadI32(byte[] b, int off) => (int)ReadU32(b, off);
        private static long ReadU64(byte[] b, int off) => ((long)ReadU32(b, off) << 32) | ReadU32(b, off + 4);
        private static void WriteU32(byte[] b, int off, uint v) { b[off] = (byte)(v >> 24); b[off + 1] = (byte)(v >> 16); b[off + 2] = (byte)(v >> 8); b[off + 3] = (byte)v; }
        private static string ReadFourCC(byte[] b, int off) => Encoding.ASCII.GetString(b, off, 4);

        private static byte[] MakeBox(string type, IEnumerable<byte[]> payloads)
        {
            int total = 8 + payloads.Sum(p => p.Length);
            byte[] res = new byte[total];
            WriteU32(res, 0, (uint)total);
            Encoding.ASCII.GetBytes(type, 0, 4, res, 4);
            int pos = 8;
            foreach (var p in payloads) { Buffer.BlockCopy(p, 0, res, pos, p.Length); pos += p.Length; }
            return res;
        }

        public static List<Mp4BoxMeta> ScanTopBoxes(FileStream fs)
        {
            var list = new List<Mp4BoxMeta>();
            long offset = 0;
            byte[] hdr = new byte[16];
            while (offset + 8 <= fs.Length)
            {
                fs.Position = offset;
                int r = fs.Read(hdr, 0, (int)Math.Min(16, fs.Length - offset));
                if (r < 8) break;
                long sz = ReadU32(hdr, 0);
                string type = ReadFourCC(hdr, 4);
                int hSize = 8;
                if (sz == 1) { if (r < 16) break; sz = ReadU64(hdr, 8); hSize = 16; }
                else if (sz == 0) sz = fs.Length - offset;
                if (sz < hSize || offset + sz > fs.Length) break;
                list.Add(new Mp4BoxMeta { Type = type, Offset = offset, Size = sz, HeaderSize = hSize });
                offset += sz;
            }
            return list;
        }

        public static List<Mp4BoxMeta> ParseChildren(byte[] buf, int start, int end)
        {
            var list = new List<Mp4BoxMeta>();
            int pos = start;
            while (pos + 8 <= end)
            {
                long sz = ReadU32(buf, pos);
                string type = ReadFourCC(buf, pos + 4);
                int h = 8;
                if (sz == 1) { sz = ReadU64(buf, pos + 8); h = 16; }
                else if (sz == 0) sz = end - pos;
                if (sz < h || pos + sz > end) break;
                byte[] slice = new byte[sz];
                Buffer.BlockCopy(buf, pos, slice, 0, (int)sz);
                list.Add(new Mp4BoxMeta { Type = type, Offset = pos, Size = sz, HeaderSize = h, Data = slice });
                pos += (int)sz;
            }
            return list;
        }

        public static Mp4TrackTable InspectVideoTrack(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var top = ScanTopBoxes(fs);
            var moovMeta = top.FirstOrDefault(b => b.Type == "moov");
            if (moovMeta == null || moovMeta.Size > 100 * 1024 * 1024) return null;

            byte[] moovBuf = new byte[moovMeta.Size];
            fs.Position = moovMeta.Offset;
            fs.Read(moovBuf, 0, moovBuf.Length);

            var children = ParseChildren(moovBuf, moovMeta.HeaderSize, moovBuf.Length);
            foreach (var ch in children.Where(c => c.Type == "trak"))
            {
                var pt = ParseTrack(ch);
                if (pt != null && pt.HandlerType == "vide")
                {
                    long totalDelta = 0;
                    for (int i = 0; i < pt.SampleDeltas.Length; i++) totalDelta += pt.SampleDeltas[i];
                    pt.DetectedFps = totalDelta > 0 ? (double)pt.SampleCount * pt.Timescale / totalDelta : 30.0;
                    return pt;
                }
            }
            return null;
        }

        public static Mp4TrackTable ParseTrack(Mp4BoxMeta trak)
        {
            var trakCh = ParseChildren(trak.Data, trak.HeaderSize, trak.Data.Length);
            var tkhd = trakCh.FirstOrDefault(x => x.Type == "tkhd");
            var mdia = trakCh.FirstOrDefault(x => x.Type == "mdia");
            if (tkhd == null || mdia == null) return null;

            var mdiaCh = ParseChildren(mdia.Data, mdia.HeaderSize, mdia.Data.Length);
            var mdhd = mdiaCh.FirstOrDefault(x => x.Type == "mdhd");
            var hdlr = mdiaCh.FirstOrDefault(x => x.Type == "hdlr");
            var minf = mdiaCh.FirstOrDefault(x => x.Type == "minf");
            if (mdhd == null || hdlr == null || minf == null) return null;

            int mdhdVer = mdhd.Data[mdhd.BodyOffset];
            uint timescale = mdhdVer == 1 ? ReadU32(mdhd.Data, mdhd.BodyOffset + 20) : ReadU32(mdhd.Data, mdhd.BodyOffset + 12);
            string handlerType = ReadFourCC(hdlr.Data, hdlr.BodyOffset + 8);

            var minfCh = ParseChildren(minf.Data, minf.HeaderSize, minf.Data.Length);
            var stbl = minfCh.FirstOrDefault(x => x.Type == "stbl");
            if (stbl == null) return null;

            var stblCh = ParseChildren(stbl.Data, stbl.HeaderSize, stbl.Data.Length);
            var stts = stblCh.FirstOrDefault(x => x.Type == "stts");
            var ctts = stblCh.FirstOrDefault(x => x.Type == "ctts");
            var stss = stblCh.FirstOrDefault(x => x.Type == "stss");
            var stsc = stblCh.FirstOrDefault(x => x.Type == "stsc");
            var stsz = stblCh.FirstOrDefault(x => x.Type == "stsz");
            var stco = stblCh.FirstOrDefault(x => x.Type == "stco");
            var co64 = stblCh.FirstOrDefault(x => x.Type == "co64");
            if (stts == null || stsc == null || stsz == null || (stco == null && co64 == null)) return null;

            uint uniformSize = ReadU32(stsz.Data, stsz.BodyOffset + 4);
            int sampleCount = (int)ReadU32(stsz.Data, stsz.BodyOffset + 8);
            uint[] sampleSizes = new uint[sampleCount];
            if (uniformSize != 0) for (int i = 0; i < sampleCount; i++) sampleSizes[i] = uniformSize;
            else for (int i = 0; i < sampleCount; i++) sampleSizes[i] = ReadU32(stsz.Data, stsz.BodyOffset + 12 + i * 4);

            long[] chunkOffsets;
            if (stco != null)
            {
                int cnt = (int)ReadU32(stco.Data, stco.BodyOffset + 4);
                chunkOffsets = new long[cnt];
                for (int i = 0; i < cnt; i++) chunkOffsets[i] = ReadU32(stco.Data, stco.BodyOffset + 8 + i * 4);
            }
            else
            {
                int cnt = (int)ReadU32(co64.Data, co64.BodyOffset + 4);
                chunkOffsets = new long[cnt];
                for (int i = 0; i < cnt; i++) chunkOffsets[i] = (long)ReadU64(co64.Data, co64.BodyOffset + 8 + i * 8);
            }

            int stscCount = (int)ReadU32(stsc.Data, stsc.BodyOffset + 4);
            var stscList = new List<(uint FirstChunk, uint SamplesPerChunk, uint DescIdx)>();
            for (int i = 0; i < stscCount; i++)
            {
                int o = stsc.BodyOffset + 8 + i * 12;
                stscList.Add((ReadU32(stsc.Data, o), ReadU32(stsc.Data, o + 4), ReadU32(stsc.Data, o + 8)));
            }

            long[] sampleOffsets = new long[sampleCount];
            uint[] sampleDesc = new uint[sampleCount];
            int sIdx = 0;
            for (int c = 0; c < chunkOffsets.Length && sIdx < sampleCount; c++)
            {
                uint cNum = (uint)(c + 1);
                var active = stscList[0];
                for (int e = 0; e < stscList.Count; e++) { if (stscList[e].FirstChunk <= cNum) active = stscList[e]; else break; }
                long curOff = chunkOffsets[c];
                for (int s = 0; s < active.SamplesPerChunk && sIdx < sampleCount; s++)
                {
                    sampleOffsets[sIdx] = curOff;
                    sampleDesc[sIdx] = active.DescIdx;
                    curOff += sampleSizes[sIdx];
                    sIdx++;
                }
            }

            int sttsCount = (int)ReadU32(stts.Data, stts.BodyOffset + 4);
            uint[] sampleDeltas = new uint[sampleCount];
            long[] sampleDts = new long[sampleCount];
            int ptr = 0;
            long curDts = 0;
            for (int i = 0; i < sttsCount; i++)
            {
                uint cnt = ReadU32(stts.Data, stts.BodyOffset + 8 + i * 8);
                uint d = ReadU32(stts.Data, stts.BodyOffset + 12 + i * 8);
                for (int k = 0; k < cnt && ptr < sampleCount; k++) { sampleDts[ptr] = curDts; sampleDeltas[ptr] = d; curDts += d; ptr++; }
            }

            int[] sampleCto = null;
            byte cttsVer = 0;
            if (ctts != null)
            {
                cttsVer = ctts.Data[ctts.BodyOffset];
                int cttsCnt = (int)ReadU32(ctts.Data, ctts.BodyOffset + 4);
                sampleCto = new int[sampleCount];
                int cPtr = 0;
                for (int i = 0; i < cttsCnt; i++)
                {
                    uint cnt = ReadU32(ctts.Data, ctts.BodyOffset + 8 + i * 8);
                    int off = ReadI32(ctts.Data, ctts.BodyOffset + 12 + i * 8);
                    for (int k = 0; k < cnt && cPtr < sampleCount; k++) sampleCto[cPtr++] = off;
                }
            }

            bool[] isKf = new bool[sampleCount];
            if (stss != null)
            {
                int syncCnt = (int)ReadU32(stss.Data, stss.BodyOffset + 4);
                for (int i = 0; i < syncCnt; i++)
                {
                    uint idx1 = ReadU32(stss.Data, stss.BodyOffset + 8 + i * 4);
                    if (idx1 >= 1 && idx1 <= sampleCount) isKf[idx1 - 1] = true;
                }
            }
            else for (int i = 0; i < sampleCount; i++) isKf[i] = true;

            return new Mp4TrackTable
            {
                TrakBox = trak, TrakChildren = trakCh, Tkhd = tkhd, Mdia = mdia, Mdhd = mdhd, Hdlr = hdlr, Minf = minf, Stbl = stbl,
                MdiaChildren = mdiaCh, MinfChildren = minfCh, StblChildren = stblCh,
                Timescale = timescale, HandlerType = handlerType, SampleCount = sampleCount,
                SampleSizes = sampleSizes, SampleOffsets = sampleOffsets, SampleDescIdx = sampleDesc,
                SampleDeltas = sampleDeltas, SampleDts = sampleDts, SampleCto = sampleCto,
                CttsVersion = cttsVer, HasStss = stss != null, IsKeyframe = isKf
            };
        }

        public static (int StartIdx, int EndIdx, double ActualStartSec) SelectTrackRange(Mp4TrackTable t, double startSec, double endSec, bool snapKeyframe)
        {
            if (t.SampleCount == 0) return (0, -1, startSec);
            double sTicks = startSec * t.Timescale;
            double eTicks = endSec * t.Timescale;

            int sIdx = 0;
            for (int i = 0; i < t.SampleCount; i++) { if (t.SampleDts[i] <= sTicks + 0.5) sIdx = i; else break; }
            if (snapKeyframe && t.HasStss) while (sIdx > 0 && !t.IsKeyframe[sIdx]) sIdx--;

            int eIdx = sIdx;
            for (int i = sIdx; i < t.SampleCount; i++) { if (t.SampleDts[i] + t.SampleDeltas[i] <= eTicks + 0.5 || i == sIdx) eIdx = i; else break; }
            return (sIdx, eIdx, (double)t.SampleDts[sIdx] / t.Timescale);
        }

        public static double ExportStreamCopy(string inputPath, string outputPath, List<(double Start, double End)> intervals)
        {
            using var fsIn = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var top = ScanTopBoxes(fsIn);
            var ftypMeta = top.FirstOrDefault(b => b.Type == "ftyp");
            var moovMeta = top.FirstOrDefault(b => b.Type == "moov");
            if (ftypMeta == null || moovMeta == null) throw new InvalidOperationException("Unsupported container format.");

            byte[] ftypBuf = new byte[ftypMeta.Size];
            fsIn.Position = ftypMeta.Offset;
            fsIn.Read(ftypBuf, 0, ftypBuf.Length);

            byte[] moovBuf = new byte[moovMeta.Size];
            fsIn.Position = moovMeta.Offset;
            fsIn.Read(moovBuf, 0, moovBuf.Length);

            var moovChildren = ParseChildren(moovBuf, moovMeta.HeaderSize, moovBuf.Length);
            var mvhd = moovChildren.FirstOrDefault(x => x.Type == "mvhd");
            int mvhdVer = mvhd.Data[mvhd.BodyOffset];
            uint movieTimescale = mvhdVer == 1 ? ReadU32(mvhd.Data, mvhd.BodyOffset + 20) : ReadU32(mvhd.Data, mvhd.BodyOffset + 12);

            var tracks = moovChildren.Where(c => c.Type == "trak").Select(ParseTrack).Where(t => t != null).ToList();
            var videoTrack = tracks.FirstOrDefault(t => t.HandlerType == "vide") ?? tracks[0];

            var aligned = intervals.Select(iv =>
            {
                var sel = SelectTrackRange(videoTrack, iv.Start, iv.End, true);
                double actualEnd = (double)(videoTrack.SampleDts[sel.EndIdx] + videoTrack.SampleDeltas[sel.EndIdx]) / videoTrack.Timescale;
                return (StartSec: sel.ActualStartSec, EndSec: actualEnd, VideoRange: sel);
            }).ToList();

            var allChunks = new List<MdatSliceChunk>();
            var rebuilds = new List<(Mp4TrackTable Trk, List<uint> Sizes, List<uint> Deltas, List<int> Ctos, List<bool> Keyframes, List<MdatSliceChunk> Chunks, long TotalTicks)>();

            foreach (var trk in tracks)
            {
                var outSizes = new List<uint>();
                var outDeltas = new List<uint>();
                var outCtos = new List<int>();
                var outKf = new List<bool>();
                var trkChunks = new List<MdatSliceChunk>();
                long totalTicks = 0;

                foreach (var iv in aligned)
                {
                    var range = trk == videoTrack ? iv.VideoRange : SelectTrackRange(trk, iv.StartSec, iv.EndSec, false);
                    MdatSliceChunk curChunk = null;
                    for (int s = range.StartIdx; s <= range.EndIdx; s++)
                    {
                        uint sz = trk.SampleSizes[s];
                        long off = trk.SampleOffsets[s];
                        uint dIdx = trk.SampleDescIdx[s];
                        uint delta = trk.SampleDeltas[s];

                        outSizes.Add(sz);
                        outDeltas.Add(delta);
                        totalTicks += delta;
                        if (trk.SampleCto != null) outCtos.Add(trk.SampleCto[s]);
                        outKf.Add(trk.IsKeyframe[s]);

                        if (curChunk != null && curChunk.DescIdx == dIdx && curChunk.OrigStart + curChunk.ByteLength == off && curChunk.ByteLength + sz <= 2 * 1024 * 1024)
                        {
                            curChunk.ByteLength += sz;
                            curChunk.SampleCount++;
                        }
                        else
                        {
                            curChunk = new MdatSliceChunk { OrigStart = off, ByteLength = sz, SampleCount = 1, DescIdx = dIdx };
                            trkChunks.Add(curChunk);
                            allChunks.Add(curChunk);
                        }
                    }
                }
                rebuilds.Add((trk, outSizes, outDeltas, outCtos, outKf, trkChunks, totalTicks));
            }

            var vidRebuild = rebuilds.First(r => r.Trk == videoTrack);
            uint exactMovieTicks = (uint)Math.Round(((double)vidRebuild.TotalTicks / vidRebuild.Trk.Timescale) * movieTimescale);

            byte[] BuildMoov()
            {
                var payloads = new List<byte[]>();
                foreach (var ch in moovChildren)
                {
                    if (ch.Type == "mvhd")
                    {
                        byte[] copy = new byte[ch.BodyLength];
                        Buffer.BlockCopy(ch.Data, ch.BodyOffset, copy, 0, copy.Length);
                        if (copy[0] == 1) WriteU32(copy, 28, exactMovieTicks);
                        else WriteU32(copy, 16, exactMovieTicks);
                        payloads.Add(MakeBox("mvhd", new[] { copy }));
                    }
                    else if (ch.Type == "trak")
                    {
                        var tr = rebuilds.FirstOrDefault(x => x.Trk.TrakBox == ch);
                        if (tr.Trk == null || tr.Sizes.Count == 0) continue;

                        var stblParts = tr.Trk.StblChildren
                            .Where(sc => !new[] { "stts", "ctts", "stss", "stsc", "stsz", "stco", "co64" }.Contains(sc.Type))
                            .Select(sc => sc.Data).ToList();

                        stblParts.Add(BuildStts(tr.Deltas));
                        if (tr.Trk.SampleCto != null) stblParts.Add(BuildCtts(tr.Ctos, tr.Trk.CttsVersion));
                        if (tr.Trk.HasStss) stblParts.Add(BuildStss(tr.Keyframes));
                        stblParts.Add(BuildStsc(tr.Chunks));
                        stblParts.Add(BuildStsz(tr.Sizes));
                        stblParts.Add(BuildStco(tr.Chunks));

                        byte[] newStbl = MakeBox("stbl", stblParts);
                        byte[] newMinf = MakeBox("minf", tr.Trk.MinfChildren.Select(mc => mc.Type == "stbl" ? newStbl : mc.Data));

                        byte[] mdhdBody = new byte[tr.Trk.Mdhd.BodyLength];
                        Buffer.BlockCopy(tr.Trk.Mdhd.Data, tr.Trk.Mdhd.BodyOffset, mdhdBody, 0, mdhdBody.Length);
                        if (mdhdBody[0] == 1) WriteU32(mdhdBody, 28, (uint)tr.TotalTicks);
                        else WriteU32(mdhdBody, 16, (uint)tr.TotalTicks);
                        byte[] newMdhd = MakeBox("mdhd", new[] { mdhdBody });

                        byte[] newMdia = MakeBox("mdia", tr.Trk.MdiaChildren.Select(m => m.Type == "mdhd" ? newMdhd : (m.Type == "minf" ? newMinf : m.Data)));

                        byte[] tkhdBody = new byte[tr.Trk.Tkhd.BodyLength];
                        Buffer.BlockCopy(tr.Trk.Tkhd.Data, tr.Trk.Tkhd.BodyOffset, tkhdBody, 0, tkhdBody.Length);
                        uint tkhdDur = (uint)Math.Round(((double)tr.TotalTicks / tr.Trk.Timescale) * movieTimescale);
                        if (tkhdBody[0] == 1) WriteU32(tkhdBody, 32, tkhdDur);
                        else WriteU32(tkhdBody, 20, tkhdDur);
                        byte[] newTkhd = MakeBox("tkhd", new[] { tkhdBody });

                        var trakParts = tr.Trk.TrakChildren.Where(tc => tc.Type != "edts")
                            .Select(tc => tc.Type == "tkhd" ? newTkhd : (tc.Type == "mdia" ? newMdia : tc.Data));
                        payloads.Add(MakeBox("trak", trakParts));
                    }
                    else if (ch.Type != "mvex") payloads.Add(ch.Data);
                }
                return MakeBox("moov", payloads);
            }

            byte[] dummyMoov = BuildMoov();
            long runningOff = ftypBuf.Length + dummyMoov.Length + 8;
            long totalMdatPayload = 0;
            foreach (var c in allChunks) { c.NewFileOffset = (uint)runningOff; runningOff += c.ByteLength; totalMdatPayload += c.ByteLength; }

            byte[] finalMoov = BuildMoov();
            byte[] mdatHdr = new byte[8];
            WriteU32(mdatHdr, 0, (uint)(8 + totalMdatPayload));
            Encoding.ASCII.GetBytes("mdat", 0, 4, mdatHdr, 4);

            using var fsOut = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 2 * 1024 * 1024);
            fsOut.Write(ftypBuf, 0, ftypBuf.Length);
            fsOut.Write(finalMoov, 0, finalMoov.Length);
            fsOut.Write(mdatHdr, 0, mdatHdr.Length);

            byte[] copyBuf = new byte[2 * 1024 * 1024];
            foreach (var c in allChunks)
            {
                fsIn.Position = c.OrigStart;
                long rem = c.ByteLength;
                while (rem > 0)
                {
                    int toRead = (int)Math.Min(copyBuf.Length, rem);
                    int r = fsIn.Read(copyBuf, 0, toRead);
                    if (r <= 0) break;
                    fsOut.Write(copyBuf, 0, r);
                    rem -= r;
                }
            }

            return (double)vidRebuild.TotalTicks / vidRebuild.Trk.Timescale;
        }

        private static byte[] BuildStts(List<uint> deltas)
        {
            var runs = new List<(uint Cnt, uint Delta)>();
            foreach (var d in deltas) { if (runs.Count > 0 && runs[^1].Delta == d) runs[^1] = (runs[^1].Cnt + 1, d); else runs.Add((1, d)); }
            byte[] b = new byte[8 + runs.Count * 8];
            WriteU32(b, 4, (uint)runs.Count);
            for (int i = 0; i < runs.Count; i++) { WriteU32(b, 8 + i * 8, runs[i].Cnt); WriteU32(b, 12 + i * 8, runs[i].Delta); }
            return MakeBox("stts", new[] { b });
        }

        private static byte[] BuildCtts(List<int> ctos, byte ver)
        {
            var runs = new List<(uint Cnt, int Off)>();
            foreach (var c in ctos) { if (runs.Count > 0 && runs[^1].Off == c) runs[^1] = (runs[^1].Cnt + 1, c); else runs.Add((1, c)); }
            byte[] b = new byte[8 + runs.Count * 8];
            b[0] = ver;
            WriteU32(b, 4, (uint)runs.Count);
            for (int i = 0; i < runs.Count; i++) { WriteU32(b, 8 + i * 8, runs[i].Cnt); WriteU32(b, 12 + i * 8, (uint)runs[i].Off); }
            return MakeBox("ctts", new[] { b });
        }

        private static byte[] BuildStss(List<bool> kf)
        {
            var idx = new List<uint>();
            for (int i = 0; i < kf.Count; i++) if (kf[i]) idx.Add((uint)(i + 1));
            byte[] b = new byte[8 + idx.Count * 4];
            WriteU32(b, 4, (uint)idx.Count);
            for (int i = 0; i < idx.Count; i++) WriteU32(b, 8 + i * 4, idx[i]);
            return MakeBox("stss", new[] { b });
        }

        private static byte[] BuildStsz(List<uint> sizes)
        {
            byte[] b = new byte[12 + sizes.Count * 4];
            WriteU32(b, 8, (uint)sizes.Count);
            for (int i = 0; i < sizes.Count; i++) WriteU32(b, 12 + i * 4, sizes[i]);
            return MakeBox("stsz", new[] { b });
        }

        private static byte[] BuildStsc(List<MdatSliceChunk> chunks)
        {
            byte[] b = new byte[8 + chunks.Count * 12];
            WriteU32(b, 4, (uint)chunks.Count);
            for (int i = 0; i < chunks.Count; i++) { WriteU32(b, 8 + i * 12, (uint)(i + 1)); WriteU32(b, 12 + i * 12, (uint)chunks[i].SampleCount); WriteU32(b, 16 + i * 12, chunks[i].DescIdx); }
            return MakeBox("stsc", new[] { b });
        }

        private static byte[] BuildStco(List<MdatSliceChunk> chunks)
        {
            byte[] b = new byte[8 + chunks.Count * 4];
            WriteU32(b, 4, (uint)chunks.Count);
            for (int i = 0; i < chunks.Count; i++) WriteU32(b, 8 + i * 4, chunks[i].NewFileOffset);
            return MakeBox("stco", new[] { b });
        }
    }
}