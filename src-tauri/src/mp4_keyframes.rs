use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

fn read_u32_be(f: &mut File) -> Option<u32> {
    let mut b = [0u8; 4];
    f.read_exact(&mut b).ok()?;
    Some(u32::from_be_bytes(b))
}

fn read_u64_be(f: &mut File) -> Option<u64> {
    let mut b = [0u8; 8];
    f.read_exact(&mut b).ok()?;
    Some(u64::from_be_bytes(b))
}

fn read_box_header(f: &mut File, limit: u64) -> Option<(u64, u64, [u8; 4])> {
    let pos = f.stream_position().ok()?;
    if pos + 8 > limit {
        return None;
    }
    let size32 = read_u32_be(f)?;
    let mut typ = [0u8; 4];
    f.read_exact(&mut typ).ok()?;

    let (content_start, box_end) = if size32 == 1 {
        if pos + 16 > limit {
            return None;
        }
        let size64 = read_u64_be(f)?;
        if size64 < 16 {
            return None;
        }
        (pos + 16, pos.saturating_add(size64).min(limit))
    } else if size32 == 0 {
        (pos + 8, limit)
    } else {
        if size32 < 8 {
            return None;
        }
        (pos + 8, pos.saturating_add(size32 as u64).min(limit))
    };

    if box_end <= pos {
        return None;
    }
    Some((content_start, box_end, typ))
}

fn find_child_box(f: &mut File, start: u64, end: u64, target: &[u8; 4]) -> Option<(u64, u64)> {
    let mut pos = start;
    while pos + 8 <= end {
        f.seek(SeekFrom::Start(pos)).ok()?;
        let (c_start, b_end, typ) = read_box_header(f, end)?;
        if &typ == target {
            return Some((c_start, b_end));
        }
        pos = b_end;
    }
    None
}

pub fn extract_mp4_keyframes(path: &Path) -> Vec<f64> {
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if !matches!(ext.as_str(), "mp4" | "mov" | "m4v") {
        return Vec::new();
    }

    extract_inner(path).unwrap_or_default()
}

fn extract_inner(path: &Path) -> Option<Vec<f64>> {
    let mut f = File::open(path).ok()?;
    let file_len = f.metadata().ok()?.len();

    let (moov_start, moov_end) = find_child_box(&mut f, 0, file_len, b"moov")?;

    let mut pos = moov_start;
    while pos + 8 <= moov_end {
        f.seek(SeekFrom::Start(pos)).ok()?;
        let (trak_start, trak_end, typ) = read_box_header(&mut f, moov_end)?;
        pos = trak_end;
        if &typ != b"trak" {
            continue;
        }

        let Some((mdia_start, mdia_end)) = find_child_box(&mut f, trak_start, trak_end, b"mdia") else {
            continue;
        };

        let mut is_video = false;
        let mut timescale: u32 = 0;
        let mut minf_bounds: Option<(u64, u64)> = None;

        let mut mpos = mdia_start;
        while mpos + 8 <= mdia_end {
            f.seek(SeekFrom::Start(mpos)).ok()?;
            let (c_start, b_end, mtyp) = read_box_header(&mut f, mdia_end)?;
            mpos = b_end;

            if &mtyp == b"hdlr" && c_start + 12 <= b_end {
                f.seek(SeekFrom::Start(c_start + 8)).ok()?;
                let mut h = [0u8; 4];
                if f.read_exact(&mut h).is_ok() && &h == b"vide" {
                    is_video = true;
                }
            } else if &mtyp == b"mdhd" && c_start + 16 <= b_end {
                f.seek(SeekFrom::Start(c_start)).ok()?;
                let mut vf = [0u8; 4];
                if f.read_exact(&mut vf).is_ok() {
                    let ts_offset = if vf[0] == 1 { c_start + 20 } else { c_start + 12 };
                    if ts_offset + 4 <= b_end {
                        f.seek(SeekFrom::Start(ts_offset)).ok()?;
                        timescale = read_u32_be(&mut f).unwrap_or(0);
                    }
                }
            } else if &mtyp == b"minf" {
                minf_bounds = Some((c_start, b_end));
            }
        }

        if !is_video || timescale == 0 {
            continue;
        }
        let Some((minf_start, minf_end)) = minf_bounds else {
            continue;
        };
        let Some((stbl_start, stbl_end)) = find_child_box(&mut f, minf_start, minf_end, b"stbl") else {
            continue;
        };

        let mut stts: Vec<(u32, u32)> = Vec::new();
        let mut stss: Vec<u32> = Vec::new();

        if let Some((s_start, s_end)) = find_child_box(&mut f, stbl_start, stbl_end, b"stts") {
            if s_start + 8 <= s_end {
                f.seek(SeekFrom::Start(s_start + 4)).ok()?;
                let count = read_u32_be(&mut f)?.min(2_000_000) as usize;
                stts.reserve(count);
                for _ in 0..count {
                    let sc = read_u32_be(&mut f)?;
                    let sd = read_u32_be(&mut f)?;
                    stts.push((sc, sd));
                }
            }
        }

        if let Some((s_start, s_end)) = find_child_box(&mut f, stbl_start, stbl_end, b"stss") {
            if s_start + 8 <= s_end {
                f.seek(SeekFrom::Start(s_start + 4)).ok()?;
                let count = read_u32_be(&mut f)?.min(500_000) as usize;
                stss.reserve(count);
                for _ in 0..count {
                    stss.push(read_u32_be(&mut f)?);
                }
            }
        }

        if stts.is_empty() || stss.is_empty() {
            return Some(Vec::new());
        }

        stss.sort_unstable();
        let mut keyframes = Vec::with_capacity(stss.len());
        let mut cur_sample: u64 = 1;
        let mut cur_dts: u64 = 0;
        let mut stts_idx: usize = 0;

        for &target_u32 in &stss {
            let target = target_u32 as u64;
            while stts_idx < stts.len() {
                let (cnt, delta) = (stts[stts_idx].0 as u64, stts[stts_idx].1 as u64);
                if target < cur_sample + cnt {
                    let dts = cur_dts + (target - cur_sample) * delta;
                    keyframes.push(dts as f64 / timescale as f64);
                    break;
                }
                cur_sample += cnt;
                cur_dts += cnt * delta;
                stts_idx += 1;
            }
        }

        return Some(keyframes);
    }

    None
}