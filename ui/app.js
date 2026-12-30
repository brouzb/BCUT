(() => {
  const { invoke } = window.__TAURI__.core;
  const { listen } = window.__TAURI__.event;
  const { TimelineCanvas, drawAudioStage, fmtTimecode, fmtShort } = window.BCUTTimeline;

  const $ = (id) => document.getElementById(id);

  const state = {
    media: null,
    duration: 0,
    fps: 30,
    isAudio: false,
    useAudioStage: false,
    hevcFallbackTried: false,
    segments: [],
    isUntouchedDefault: true,
    pendingIn: null,
    toolMode: 'select',
    undoStack: [],
    redoStack: [],
    rotation: 0,
    isExtendMode: false,
    loopCount: 2,
    lastExportPath: null,
    pendingSaveAs: null,
    speedSteps: [0.5, 1.0, 1.25, 1.5, 2.0],
    speedIdx: 1,
    loadToken: 0,
    toastTimer: null,
    seekThrottleAt: 0,
    pendingSeekTimer: null,
    blackCheckTimer: null,
    exportTickTimer: null
  };

  const video = $('videoPlayer');

  function setStageLoader(text) {
    if (text) {
      $('stageLoaderText').textContent = text;
      $('stageLoader').classList.remove('hidden');
    } else {
      $('stageLoader').classList.add('hidden');
    }
  }

  function syncPlayBtn() {
    const isPlaying = Boolean(state.media) && !video.paused && !video.ended;
    $('playBtn').textContent = isPlaying ? '⏸' : '▶';
  }

  function showToast(msg, kind = 'ok') {
    $('toastMsg').textContent = msg;
    $('toastDot').className = `dot dot-${kind}`;
    $('toast').classList.remove('hidden');
    clearTimeout(state.toastTimer);
    state.toastTimer = setTimeout(() => $('toast').classList.add('hidden'), 3200);
  }

  function showExportBanner(text) {
    $('exportBannerText').textContent = text;
    $('exportBanner').classList.remove('hidden');
  }

  function hideExportBanner() {
    $('exportBanner').classList.add('hidden');
  }

  const timeline = new TimelineCanvas($('timelineCanvas'), $('hoverTip'), {
    onDragStart: () => {
      video.pause();
      syncPlayBtn();
      pushUndo();
      state.isUntouchedDefault = false;
    },
    onSeek: (sec, throttled) => seekTo(sec, throttled),
    onSegmentDrag: (idx, edge, sec) => {
      const seg = state.segments[idx];
      if (!seg) return;
      const minGap = Math.max(0.04, 1 / state.fps);
      if (edge === 'start') {
        seg.start = Math.max(0, Math.min(seg.end - minGap, sec));
        seekTo(seg.start, true);
      } else {
        seg.end = Math.min(state.duration, Math.max(seg.start + minGap, sec));
        seekTo(seg.end, true);
      }
      updateInspectorOnly();
    },
    onDragEnd: (drag) => {
      if (drag.type !== 'playhead') {
        normalizeSegments();
        refreshAllUI();
      }
    },
    onZoomChange: (z) => {
      const btn = $('zoomResetBtn');
      if (z > 1.01) {
        btn.classList.remove('hidden');
        btn.textContent = `${z.toFixed(1)}× ✕`;
      } else {
        btn.classList.add('hidden');
      }
    }
  });

  /* ================= UNDO / REDO & SEGMENT ALGEBRA ================= */
  function snapshot() {
    return {
      isUntouchedDefault: state.isUntouchedDefault,
      segments: state.segments.map((s) => ({ start: s.start, end: s.end }))
    };
  }

  function restore(snap) {
    state.isUntouchedDefault = snap.isUntouchedDefault;
    state.segments = snap.segments.map((s) => ({ start: s.start, end: s.end }));
    state.pendingIn = null;
  }

  function pushUndo() {
    state.undoStack.push(snapshot());
    if (state.undoStack.length > 60) state.undoStack.shift();
    state.redoStack = [];
  }

  function undo() {
    if (!state.undoStack.length) return;
    state.redoStack.push(snapshot());
    restore(state.undoStack.pop());
    refreshAllUI();
    showToast('Undo applied', 'ok');
  }

  function redo() {
    if (!state.redoStack.length) return;
    state.undoStack.push(snapshot());
    restore(state.redoStack.pop());
    refreshAllUI();
    showToast('Redo applied', 'ok');
  }

  function normalizeSegments() {
    const ordered = state.segments
      .map((s) => ({
        start: Math.max(0, Math.min(state.duration, Math.min(s.start, s.end))),
        end: Math.max(0, Math.min(state.duration, Math.max(s.start, s.end)))
      }))
      .filter((s) => s.end - s.start >= 0.03)
      .sort((a, b) => a.start - b.start);

    const out = [];
    for (const seg of ordered) {
      if (out.length && seg.start < out[out.length - 1].end - 0.005) {
        out[out.length - 1].end = Math.max(out[out.length - 1].end, seg.end);
      } else {
        out.push(seg);
      }
    }
    state.segments = out;
  }

  function markIn() {
    if (!state.media || state.duration <= 0.01) return showToast('Load a file first', 'warn');
    state.pendingIn = Math.max(0, Math.min(state.duration, getCurrentTime()));
    refreshAllUI();
    showToast(`Clip In @ ${fmtTimecode(state.pendingIn)} · Seek & press O`, 'ok');
  }

  function markOut() {
    if (!state.media || state.duration <= 0.01) return showToast('Load a file first', 'warn');
    const t = Math.max(0, Math.min(state.duration, getCurrentTime()));

    if (state.pendingIn !== null) {
      const s = Math.min(state.pendingIn, t);
      const e = Math.max(state.pendingIn, t);
      if (e - s < 0.04) return showToast('Clip range is too short', 'warn');
      pushUndo();
      if (state.isUntouchedDefault) {
        state.segments = [];
        state.isUntouchedDefault = false;
      }
      state.segments.push({ start: s, end: e });
      state.pendingIn = null;
      normalizeSegments();
      refreshAllUI();
      return showToast(`Added Clip (${fmtShort(s)}–${fmtShort(e)}) · Total ${state.segments.length}`, 'ok');
    }

    if (state.isUntouchedDefault) {
      if (t < 0.04) return showToast('Move playhead forward before Out (O)', 'warn');
      pushUndo();
      state.isUntouchedDefault = false;
      state.segments = [{ start: 0, end: t }];
      refreshAllUI();
      return showToast(`Clip #1 set to 00:00.0–${fmtShort(t)}`, 'ok');
    }

    const inside = state.segments.find((s) => t > s.start + 0.04 && t < s.end - 0.01);
    if (inside) {
      pushUndo();
      inside.end = t;
      normalizeSegments();
      refreshAllUI();
      return showToast(`Trimmed clip end to ${fmtShort(t)}`, 'ok');
    }
    showToast('Mark Clip In (I) first, then press Out (O)', 'warn');
  }

  function splitAtTime(rawTime, fromRazor = false) {
    if (!state.media || state.duration <= 0.01) return showToast('Load a file first', 'warn');
    const t = Math.max(0, Math.min(state.duration, rawTime));
    const idx = state.segments.findIndex((s) => t > s.start + 0.08 && t < s.end - 0.08);
    if (idx < 0) {
      return showToast(
        fromRazor
          ? 'Click inside an active green clip to cut with Razor (C)'
          : 'Place playhead inside an active clip to cut (Ctrl+K)',
        'warn'
      );
    }

    pushUndo();
    state.isUntouchedDefault = false;
    const origEnd = state.segments[idx].end;
    state.segments[idx].end = t;
    state.segments.splice(idx + 1, 0, { start: t, end: origEnd });
    refreshAllUI();
    showToast(`Cut @ ${fmtShort(t)} · ${state.segments.length} clips`, 'ok');
  }

  function splitAtPlayhead() {
    splitAtTime(getCurrentTime(), false);
  }

  function rotate90() {
    if (!state.media || state.isAudio) return;
    state.rotation = (state.rotation + 90) % 360;
    $('rotateBtn').textContent = state.rotation === 0 ? 'Rotate (R)' : `Rotate ${state.rotation}°`;
    applyVideoRotation();
    showToast(state.rotation === 0 ? 'Rotation reset (0°)' : `Rotated ${state.rotation}° (lossless metadata)`, 'ok');
  }

  function applyVideoRotation() {
    if (state.rotation === 90 || state.rotation === 270) {
      const wrap = $('videoWrap');
      const scale = Math.min(
        wrap.clientWidth / Math.max(1, video.clientHeight),
        wrap.clientHeight / Math.max(1, video.clientWidth),
        1
      );
      video.style.transform = `rotate(${state.rotation}deg) scale(${scale.toFixed(3)})`;
    } else {
      video.style.transform = state.rotation === 180 ? 'rotate(180deg)' : 'none';
    }
  }

  /* ================= MEDIA LOADING & MOV/MKV FALLBACK ================= */
  function switchToWaveformPreview(subtitleNote) {
    setStageLoader(null);
    state.useAudioStage = true;
    $('videoWrap').classList.add('hidden');
    $('audioStage').classList.remove('hidden');
    $('audioStageModeBadge').textContent = 'VIDEO · WAVEFORM PREVIEW';
    $('audioStageInfoBadge').textContent = subtitleNote || 'Video track preserved 100% on Save (no external codec needed)';
    $('codecText').textContent = `${(state.media.videoCodec || 'VIDEO').toUpperCase()} · Video Ready`;
    $('audioStageTitle').textContent = state.media.fileName;
    $('audioStageSub').textContent = `${state.media.container} Video · ${(state.media.videoCodec || 'VIDEO').toUpperCase()} · Full video & audio exported losslessly`;
    drawAudioStage($('audioStageCanvas'), timeline.peaks, timeline.peaksPerSec, state.duration, getCurrentTime());
  }

  async function handleUnplayableVideo(myToken, reasonText = null) {
    if (myToken !== state.loadToken || !state.media || state.isAudio) return;
    clearTimeout(state.blackCheckTimer);

    const canTryRemux = !state.hevcFallbackTried
      && (state.media.isHevc || state.media.container === 'MKV' || state.media.container === 'MOV')
      && state.media.fileSizeBytes <= 1600 * 1024 * 1024;

    if (canTryRemux) {
      state.hevcFallbackTried = true;
      setStageLoader(reasonText || `Preparing ${state.media.container || 'video'} preview (lossless remux)...`);
      try {
        const preview = await invoke('create_compatible_preview', { path: state.media.filePath });
        if (myToken !== state.loadToken) return;
        if (preview.audioOnly) {
          switchToWaveformPreview('Video track preserved 100% on Save · Audio preview active');
          showToast(`${state.media.container} video codec uses Waveform mode (Audio & Lossless Save active)`, 'warn');
        }
        video.src = preview.streamUrl;
        video.load();
        syncPlayBtn();
        return;
      } catch (_) {}
    }

    switchToWaveformPreview();
    showToast('Preview codec unsupported — Waveform mode active (Lossless Save works)', 'warn');
  }

  async function loadMediaFile(path) {
    if (!path) return;
    const myToken = ++state.loadToken;
    clearTimeout(state.blackCheckTimer);
    clearTimeout(state.pendingSeekTimer);
    stopPlaybackLoop();
    hideExportBanner();
    closeSavePrompt();

    video.pause();
    video.removeAttribute('src');
    video.load();

    state.media = null;
    state.duration = 0;
    state.segments = [];
    state.isUntouchedDefault = true;
    state.pendingIn = null;
    setToolMode('select', false);
    state.undoStack = [];
    state.redoStack = [];
    state.rotation = 0;
    state.hevcFallbackTried = false;
    state.useAudioStage = false;
    state.speedIdx = 1;
    timeline.zoom = 1.0;
    timeline.viewStart = 0;
    timeline.peaks = new Uint8Array(0);
    timeline.keyframes = [];
    $('kfGroup').classList.add('hidden');
    $('zoomResetBtn').classList.add('hidden');
    $('waveformBadge').classList.add('hidden');
    $('rotateBtn').textContent = 'Rotate (R)';
    $('speedBtn').textContent = '1.0×';
    video.style.transform = 'none';
    syncPlayBtn();

    $('dropzone').classList.add('hidden');
    setStageLoader('Opening file...');

    try {
      const info = await invoke('load_media', { path });
      if (myToken !== state.loadToken) return;

      state.media = info;
      state.isAudio = info.isAudio;
      state.useAudioStage = info.isAudio;
      state.fps = info.fps || 30;
      state.duration = info.duration || 0;

      if (state.duration > 0.01) {
        state.segments = [{ start: 0, end: state.duration }];
      }

      $('filePill').classList.remove('hidden');
      $('fileNameText').textContent = info.fileName;
      $('fileSizeText').textContent = `${(info.fileSizeBytes / (1024 * 1024)).toFixed(1)} MB`;
      const tag = $('mediaTypeTag');
      tag.textContent = info.isAudio ? 'AUDIO' : (info.container || 'VIDEO');
      tag.classList.toggle('audio', info.isAudio);

      $('fpsText').textContent = info.isAudio ? '100 Hz' : `${state.fps} FPS`;
      $('codecText').textContent = info.isAudio
        ? `${info.audioCodec.toUpperCase()} · ${info.audioBitrateKbps}k`
        : `${(info.videoCodec || 'video').toUpperCase()} · Loading`;
      $('rotateBtn').classList.toggle('hidden', info.isAudio);

      if (info.isAudio) {
        $('videoWrap').classList.add('hidden');
        $('audioStage').classList.remove('hidden');
        $('audioStageModeBadge').textContent = 'AUDIO MASTERING';
        $('audioStageInfoBadge').textContent = 'Direct Bitstream Copy';
        $('audioStageTitle').textContent = info.fileName;
        $('audioStageSub').textContent = `${info.container} · ${info.audioCodec.toUpperCase()} · ${info.audioBitrateKbps} kbps · ${info.audioSampleRate} Hz`;
        setStageLoader(null);
      } else {
        $('audioStage').classList.add('hidden');
        const ac = $('audioStageCanvas');
        ac.width = 1;
        ac.height = 1;
        $('videoWrap').classList.remove('hidden');
        setStageLoader('Buffering video preview...');
      }

      video.playbackRate = 1.0;
      video.volume = parseFloat($('volumeSlider').value);

      const webAudioCodecs = new Set(['aac', 'mp3', 'opus', 'vorbis', 'flac', '']);
      const needsMovMkvPreview = !info.isAudio
        && (info.container === 'MOV' || info.container === 'MKV')
        && !webAudioCodecs.has((info.audioCodec || '').toLowerCase())
        && info.fileSizeBytes <= 1600 * 1024 * 1024;

      if (needsMovMkvPreview) {
        handleUnplayableVideo(myToken, `Preparing ${info.container} audio preview...`);
      } else {
        video.src = info.streamUrl;
        video.load();
        syncPlayBtn();
      }

      timeline.duration = state.duration;
      timeline.keyframes = info.keyframes || [];
      $('kfGroup').classList.toggle('hidden', timeline.keyframes.length === 0);
      timeline.currentTime = 0;
      refreshAllUI();

      $('waveformBadge').classList.remove('hidden');
      invoke('extract_waveform', { path }).then((wf) => {
        if (myToken !== state.loadToken) return;
        $('waveformBadge').classList.add('hidden');
        timeline.peaks = new Uint8Array(wf.peaks || []);
        timeline.peaksPerSec = wf.peaksPerSec || 20;
        timeline.requestDraw();
        if (state.useAudioStage) {
          drawAudioStage($('audioStageCanvas'), timeline.peaks, timeline.peaksPerSec, state.duration, getCurrentTime());
        }
      }).catch(() => {
        if (myToken === state.loadToken) $('waveformBadge').classList.add('hidden');
      });
    } catch (err) {
      setStageLoader(null);
      showToast(`Load error: ${err}`, 'err');
    }
  }

  video.addEventListener('loadedmetadata', () => {
    if (!state.media) return;
    const myToken = state.loadToken;
    if (Number.isFinite(video.duration) && video.duration > 0.01) {
      if (Math.abs(state.duration - video.duration) > 0.2 || state.duration <= 0.01) {
        state.duration = video.duration;
        timeline.duration = state.duration;
        if (state.isUntouchedDefault) {
          state.segments = [{ start: 0, end: state.duration }];
        }
        refreshAllUI();
      }
    }

    if (!state.isAudio && !state.useAudioStage && (video.videoWidth === 0 || video.videoHeight === 0)) {
      clearTimeout(state.blackCheckTimer);
      state.blackCheckTimer = setTimeout(() => {
        if (myToken === state.loadToken && !state.isAudio && !state.useAudioStage && (video.videoWidth === 0 || video.videoHeight === 0)) {
          handleUnplayableVideo(myToken);
        }
      }, 450);
    }
    syncPlayBtn();
  });

  video.addEventListener('loadeddata', () => {
    if (!state.media) return;
    const myToken = state.loadToken;
    if (!state.isAudio && !state.useAudioStage) {
      if (video.videoWidth > 0 && video.videoHeight > 0) {
        clearTimeout(state.blackCheckTimer);
        setStageLoader(null);
        $('codecText').textContent = `${(state.media.videoCodec || 'video').toUpperCase()} · Ready`;
        showToast(`Ready: ${state.media.fileName}`, 'ok');
      } else {
        handleUnplayableVideo(myToken);
      }
    } else {
      setStageLoader(null);
      if (state.isAudio) {
        showToast(`Ready: ${state.media.fileName}`, 'ok');
      }
    }
    syncPlayBtn();
  });

  video.addEventListener('canplay', () => {
    if (state.media && (state.isAudio || state.useAudioStage || video.videoWidth > 0)) {
      setStageLoader(null);
    }
  });

  video.addEventListener('error', () => {
    if (!state.media || state.isAudio || state.useAudioStage) return;
    handleUnplayableVideo(state.loadToken);
  });

  video.addEventListener('play', () => { syncPlayBtn(); startPlaybackLoop(); });
  video.addEventListener('playing', () => { syncPlayBtn(); startPlaybackLoop(); });
  video.addEventListener('pause', () => { stopPlaybackLoop(); syncPlayBtn(); });
  video.addEventListener('ended', () => { stopPlaybackLoop(); syncPlayBtn(); });
  video.addEventListener('emptied', () => { stopPlaybackLoop(); syncPlayBtn(); });

  /* ================= EVENT-DRIVEN PLAYBACK LOOP (0% IDLE CPU) ================= */
  function getCurrentTime() {
    return Number.isFinite(video.currentTime) ? video.currentTime : timeline.currentTime;
  }

  function seekTo(sec, throttled = false) {
    if (!state.media || state.duration <= 0) return;
    const clamped = Math.max(0, Math.min(state.duration, sec));
    timeline.currentTime = clamped;
    updateTimeReadout(clamped);
    timeline.requestDraw();
    if (state.useAudioStage) {
      drawAudioStage($('audioStageCanvas'), timeline.peaks, timeline.peaksPerSec, state.duration, clamped);
    }

    if (!throttled) {
      clearTimeout(state.pendingSeekTimer);
      video.currentTime = clamped;
      return;
    }

    const now = performance.now();
    if (now - state.seekThrottleAt >= 70) {
      state.seekThrottleAt = now;
      clearTimeout(state.pendingSeekTimer);
      video.currentTime = clamped;
    } else {
      clearTimeout(state.pendingSeekTimer);
      state.pendingSeekTimer = setTimeout(() => {
        video.currentTime = clamped;
        state.seekThrottleAt = performance.now();
      }, 75);
    }
  }

  function updateTimeReadout(sec) {
    $('currentTimeText').textContent = fmtTimecode(sec);
    $('currentFrameText').textContent = state.isAudio
      ? `S: ${Math.round(sec * 100)}`
      : `F: ${Math.round(sec * state.fps)}`;
  }

  function togglePlay() {
    if (!state.media) return;
    if (!video.paused && !video.ended) {
      video.pause();
      syncPlayBtn();
      return;
    }
    if (state.segments.length > 0) {
      const cur = getCurrentTime();
      const inAny = state.segments.some((s) => cur >= s.start - 0.04 && cur < s.end - 0.05);
      if (!inAny) {
        const next = state.segments.find((s) => s.start > cur) || state.segments[0];
        video.currentTime = next.start;
      }
    }
    video.playbackRate = state.speedSteps[state.speedIdx];
    const playPromise = video.play();
    if (playPromise && typeof playPromise.then === 'function') {
      playPromise.then(() => syncPlayBtn()).catch(() => syncPlayBtn());
    }
    syncPlayBtn();
  }

  let playbackRafId = 0;

  function stopPlaybackLoop() {
    if (playbackRafId) {
      cancelAnimationFrame(playbackRafId);
      playbackRafId = 0;
    }
  }

  function startPlaybackLoop() {
    if (playbackRafId || !state.media || video.paused || video.ended || document.hidden) return;
    playbackRafId = requestAnimationFrame(playbackTick);
  }

  function playbackTick() {
    playbackRafId = 0;
    if (!state.media || video.paused || video.ended || document.hidden) return;

    if (!timeline.drag) {
      let cur = getCurrentTime();
      const segs = state.segments;
      if (segs.length > 0) {
        const first = segs[0];
        const last = segs[segs.length - 1];
        if (cur >= last.end - 0.025) {
          if ($('loopChk').checked) {
            video.currentTime = first.start;
            cur = first.start;
          } else {
            video.pause();
            video.currentTime = last.end;
            cur = last.end;
            timeline.currentTime = cur;
            updateTimeReadout(cur);
            timeline.requestDraw();
            syncPlayBtn();
            return;
          }
        } else if ($('skipGapsChk').checked) {
          const inAny = segs.some((s) => cur >= s.start - 0.04 && cur < s.end - 0.01);
          if (!inAny) {
            const next = segs.find((s) => s.start > cur + 0.01);
            if (next) {
              video.currentTime = next.start;
              cur = next.start;
            } else if ($('loopChk').checked) {
              video.currentTime = first.start;
              cur = first.start;
            } else {
              video.pause();
              syncPlayBtn();
              return;
            }
          }
        }
      }

      if (timeline.zoom > 1.01) {
        const vEnd = timeline.viewStart + timeline.viewDur;
        if (cur > vEnd || cur < timeline.viewStart) {
          timeline.viewStart = cur - timeline.viewDur * 0.15;
          timeline.clampView();
        }
      }

      timeline.currentTime = cur;
      updateTimeReadout(cur);
      timeline.requestDraw();
      if (state.useAudioStage) {
        drawAudioStage($('audioStageCanvas'), timeline.peaks, timeline.peaksPerSec, state.duration, cur);
      }
    }

    if (!video.paused && !video.ended && !document.hidden) {
      playbackRafId = requestAnimationFrame(playbackTick);
    }
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      stopPlaybackLoop();
    } else if (state.media && !video.paused && !video.ended) {
      startPlaybackLoop();
    }
  });

  /* ================= UI RENDER & CHIPS ================= */
  function updateInspectorOnly() {
    const keptSingle = state.segments.reduce((acc, s) => acc + Math.max(0, s.end - s.start), 0);
    const removed = Math.max(0, state.duration - keptSingle);
    const outDur = state.isExtendMode ? keptSingle * Math.max(2, state.loopCount) : keptSingle;

    $('clipCountText').textContent = String(state.segments.length);
    $('removedDurText').textContent = `-${fmtTimecode(removed)}`;
    const outStr = fmtTimecode(outDur);
    $('outputDurText').textContent = outStr;
    $('saveBtnTime').textContent = outStr;
  }

  function refreshAllUI() {
    $('undoBtn').disabled = state.undoStack.length === 0;
    $('redoBtn').disabled = state.redoStack.length === 0;
    $('totalDurText').textContent = fmtTimecode(state.duration);
    $('setInBtn').textContent = state.pendingIn !== null ? `In @ ${fmtShort(state.pendingIn)}` : '[ Clip In (I)';

    timeline.segments = state.segments;
    timeline.pendingIn = state.pendingIn;
    timeline.requestDraw();
    updateInspectorOnly();

    const chipsBar = $('clipChipsBar');
    chipsBar.innerHTML = '';
    const showChips = state.segments.length > 1 || (!state.isUntouchedDefault && state.segments.length > 0);
    chipsBar.classList.toggle('hidden', !showChips);

    if (showChips) {
      state.segments.forEach((seg, idx) => {
        const chip = document.createElement('div');
        chip.className = 'clip-chip mono';
        chip.innerHTML = `<span>Clip #${idx + 1}: ${fmtShort(seg.start)}–${fmtShort(seg.end)}</span><span class="chip-del" title="Remove clip">✕</span>`;
        chip.addEventListener('click', (e) => {
          if (e.target.classList.contains('chip-del')) {
            pushUndo();
            state.isUntouchedDefault = false;
            state.segments.splice(idx, 1);
            refreshAllUI();
            showToast(`Removed Clip #${idx + 1}`, 'warn');
          } else {
            video.pause();
            syncPlayBtn();
            seekTo(seg.start);
          }
        });
        chipsBar.appendChild(chip);
      });
    }
  }

  /* ================= SAVE PROMPT MODAL & EXPORT ================= */
  function openSavePrompt(askSaveAs) {
    if (!state.media) return showToast('Open a video or audio file first', 'warn');
    if (state.segments.length === 0) return showToast('No clips selected! Mark clips with I & O', 'err');
    if ($('saveBtn').disabled) return;

    state.pendingSaveAs = askSaveAs;
    const outStr = $('outputDurText').textContent;
    $('saveChoiceTitle').textContent = askSaveAs ? 'Save As — Normalize Audio?' : 'Save — Normalize Audio?';
    $('saveChoiceSub').textContent = `${state.segments.length} clip(s) · Output ${outStr} · Applies to exported clip(s) only`;
    $('saveChoiceModal').classList.remove('hidden');
  }

  function closeSavePrompt() {
    state.pendingSaveAs = null;
    $('saveChoiceModal').classList.add('hidden');
  }

  async function executeExport(askSaveAs, normalizeAudio) {
    closeSavePrompt();
    hideExportBanner();

    let customOutputPath = null;
    if (askSaveAs) {
      customOutputPath = await invoke('pick_save_path', {
        inputPath: state.media.filePath,
        segmentCount: state.segments.length,
        isExtendMode: state.isExtendMode,
        loopCount: state.loopCount,
        normalizeAudio,
        rotationDegrees: state.rotation
      });
      if (!customOutputPath) return;
    }

    $('saveBtn').disabled = true;
    $('saveAsBtn').disabled = true;
    $('cancelExportBtn').classList.remove('hidden');
    $('waveformBadge').classList.add('hidden');
    const startedAt = performance.now();
    const baseVerb = normalizeAudio ? 'Normalizing' : 'Saving';
    $('saveBtnLabel').textContent = `${baseVerb}...`;
    clearInterval(state.exportTickTimer);
    state.exportTickTimer = setInterval(() => {
      const sec = ((performance.now() - startedAt) / 1000).toFixed(1);
      $('saveBtnLabel').textContent = `${baseVerb} ${sec}s`;
    }, 150);

    try {
      const res = await invoke('export_media', {
        req: {
          inputPath: state.media.filePath,
          outputPath: customOutputPath,
          segments: state.segments,
          isAudio: state.isAudio,
          normalizeAudio,
          rotationDegrees: state.rotation,
          isExtendMode: state.isExtendMode,
          loopCount: state.loopCount,
          audioBitrateKbps: state.media.audioBitrateKbps || 192,
          audioSampleRate: state.media.audioSampleRate || 44100
        }
      });

      state.lastExportPath = res.outputPath;
      $('openFolderBtn').classList.remove('hidden');
      const fileName = res.outputPath.split(/[\\/]/).pop();
      const gainNote = res.appliedGainDb > 0.2
        ? ` · +${res.appliedGainDb.toFixed(1)} dB → -1 dB`
        : (normalizeAudio ? ' · Peak Optimal (Copy)' : ' · Stream Copy');
      showExportBanner(`Saved ${fileName} (${res.elapsedMs}ms${gainNote})`);
    } catch (err) {
      if (String(err).includes('EXPORT_CANCELLED')) {
        showToast('Export cancelled', 'warn');
      } else {
        showToast(`Export failed: ${err}`, 'err');
      }
    } finally {
      clearInterval(state.exportTickTimer);
      $('saveBtnLabel').textContent = 'Save';
      $('saveBtn').disabled = false;
      $('saveAsBtn').disabled = false;
      $('cancelExportBtn').classList.add('hidden');
    }
  }

  async function runAutoSilence() {
    if (!state.media || state.duration <= 0.1) return showToast('Open a file first', 'warn');
    $('autoSilenceBtn').disabled = true;
    $('autoSilenceBtn').textContent = 'Scanning...';
    try {
      const segs = await invoke('detect_silence', { path: state.media.filePath, totalDuration: state.duration });
      if (!segs || segs.length === 0) {
        showToast('No pauses longer than 0.7s found', 'warn');
      } else {
        pushUndo();
        state.isUntouchedDefault = false;
        state.pendingIn = null;
        state.segments = segs;
        normalizeSegments();
        refreshAllUI();
        showToast(`Created ${state.segments.length} speech clips (Ctrl+Z to undo)`, 'ok');
      }
    } catch (err) {
      showToast(`Silence scan failed: ${err}`, 'err');
    } finally {
      $('autoSilenceBtn').textContent = 'Auto Cut Silence';
      $('autoSilenceBtn').disabled = false;
    }
  }

  function jumpKeyframe(dir) {
    const kfs = timeline.keyframes;
    if (!state.media || !kfs || kfs.length === 0) return;
    video.pause();
    syncPlayBtn();
    const cur = getCurrentTime();
    let target = cur;
    if (dir < 0) {
      let lo = 0;
      let hi = kfs.length - 1;
      let found = 0;
      while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        if (kfs[mid] < cur - 0.04) { found = mid; lo = mid + 1; } else { hi = mid - 1; }
      }
      target = kfs[found];
    } else {
      let lo = 0;
      let hi = kfs.length - 1;
      let found = kfs.length - 1;
      while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        if (kfs[mid] > cur + 0.04) { found = mid; hi = mid - 1; } else { lo = mid + 1; }
      }
      target = kfs[found];
    }
    seekTo(target, false);
    showToast(`Keyframe @ ${fmtTimecode(target)}`, 'ok');
  }

  function stepFrame(deltaFrames) {
    if (!state.media) return;
    video.pause();
    syncPlayBtn();
    const frameDur = 1 / Math.max(1, state.fps);
    const nudge = deltaFrames > 0 ? 0.0005 : -0.0005;
    seekTo(getCurrentTime() + deltaFrames * frameDur + nudge, false);
  }

  /* ================= RAZOR & SELECT TOOL (PREMIERE STYLE) ================= */
  function setToolMode(mode, notify = true) {
    const next = mode === 'razor' ? 'razor' : 'select';
    if (state.toolMode === next) return;
    state.toolMode = next;
    const isRazor = next === 'razor';
    $('selectToolBtn').classList.toggle('active', !isRazor);
    $('razorToolBtn').classList.toggle('razor-active', isRazor);
    $('timelineWrap').classList.toggle('razor-mode', isRazor);
    if (!isRazor) $('razorGuide').classList.add('hidden');
    if (notify) {
      showToast(
        isRazor ? 'Razor Tool (C) — Click active clip to cut · V for Select' : 'Select Tool (V)',
        'ok'
      );
    }
  }

  function clientXToTimelineSec(clientX) {
    const canvas = $('timelineCanvas');
    const rect = canvas.getBoundingClientRect();
    const w = rect.width;
    if (w <= 0 || state.duration <= 0) return null;
    const relX = Math.max(0, Math.min(w, clientX - rect.left));
    const vStart = timeline.viewStart || 0;
    const vDur = timeline.viewDur || state.duration;
    if (typeof timeline.secToX === 'function') {
      const x0 = timeline.secToX(vStart, w);
      const x1 = timeline.secToX(vStart + vDur, w);
      if (x1 > x0 + 1) {
        return Math.max(0, Math.min(state.duration, vStart + ((relX - x0) / (x1 - x0)) * vDur));
      }
    }
    return Math.max(0, Math.min(state.duration, vStart + (relX / w) * vDur));
  }

  /* ================= BUTTONS, SHORTCUTS & TAURI DRAG-DROP ================= */
  async function openDialog() {
    const p = await invoke('pick_media_file');
    if (p) loadMediaFile(p);
  }

  $('openBtn').onclick = openDialog;
  $('dropzoneOpenBtn').onclick = (e) => { e.stopPropagation(); openDialog(); };
  $('dropzone').onclick = openDialog;

  $('setInBtn').onclick = markIn;
  $('setOutBtn').onclick = markOut;
  $('splitBtn').onclick = splitAtPlayhead;
  $('selectToolBtn').onclick = () => setToolMode('select', true);
  $('razorToolBtn').onclick = () => setToolMode('razor', true);

  const tlWrapEl = $('timelineWrap');
  const razorGuideEl = $('razorGuide');
  tlWrapEl.addEventListener('pointermove', (e) => {
    if (state.toolMode !== 'razor' || !state.media) {
      razorGuideEl.classList.add('hidden');
      return;
    }
    const wrapRect = tlWrapEl.getBoundingClientRect();
    const x = Math.max(0, Math.min(wrapRect.width, e.clientX - wrapRect.left));
    razorGuideEl.style.left = `${x}px`;
    razorGuideEl.classList.remove('hidden');
  });
  tlWrapEl.addEventListener('pointerleave', () => razorGuideEl.classList.add('hidden'));

  $('timelineCanvas').addEventListener('pointerdown', (e) => {
    if (state.toolMode !== 'razor' || e.button !== 0 || !state.media) return;
    e.preventDefault();
    e.stopPropagation();
    const sec = clientXToTimelineSec(e.clientX);
    if (sec !== null) splitAtTime(sec, true);
  }, true);

  $('timelineCanvas').addEventListener('mousedown', (e) => {
    if (state.toolMode !== 'razor' || e.button !== 0 || !state.media) return;
    e.preventDefault();
    e.stopPropagation();
  }, true);

  $('autoSilenceBtn').onclick = runAutoSilence;
  $('rotateBtn').onclick = rotate90;
  $('prevKfBtn').onclick = () => jumpKeyframe(-1);
  $('nextKfBtn').onclick = () => jumpKeyframe(1);
  $('undoBtn').onclick = undo;
  $('redoBtn').onclick = redo;
  $('clearBtn').onclick = () => {
    if (!state.media) return;
    pushUndo();
    state.isUntouchedDefault = false;
    state.pendingIn = null;
    state.segments = [];
    refreshAllUI();
    showToast('Cleared all clips — mark new clips with I & O', 'ok');
  };
  $('resetBtn').onclick = () => {
    if (!state.media) return;
    pushUndo();
    state.isUntouchedDefault = true;
    state.pendingIn = null;
    state.segments = state.duration > 0 ? [{ start: 0, end: state.duration }] : [];
    refreshAllUI();
    showToast('Reset to full range', 'ok');
  };

  $('zoomResetBtn').onclick = () => {
    timeline.zoom = 1.0;
    timeline.viewStart = 0;
    $('zoomResetBtn').classList.add('hidden');
    timeline.requestDraw();
  };

  $('modeTrimBtn').onclick = () => {
    state.isExtendMode = false;
    $('modeTrimBtn').classList.add('active');
    $('modeExtendBtn').classList.remove('active');
    $('loopCountWrap').classList.add('hidden');
    updateInspectorOnly();
  };
  $('modeExtendBtn').onclick = () => {
    state.isExtendMode = true;
    $('modeExtendBtn').classList.add('active');
    $('modeTrimBtn').classList.remove('active');
    $('loopCountWrap').classList.remove('hidden');
    updateInspectorOnly();
  };
  $('loopCountInput').oninput = (e) => {
    const v = parseInt(e.target.value, 10);
    if (v >= 2 && v <= 50) { state.loopCount = v; updateInspectorOnly(); }
  };

  $('playBtn').onclick = togglePlay;
  $('frameBackBtn').onclick = () => stepFrame(-1);
  $('frameFwdBtn').onclick = () => stepFrame(1);
  $('shortBackBtn').onclick = () => seekTo(getCurrentTime() - 1);
  $('shortFwdBtn').onclick = () => seekTo(getCurrentTime() + 1);
  $('longBackBtn').onclick = () => seekTo(getCurrentTime() - 10);
  $('longFwdBtn').onclick = () => seekTo(getCurrentTime() + 10);

  $('speedBtn').onclick = () => {
    state.speedIdx = (state.speedIdx + 1) % state.speedSteps.length;
    const rate = state.speedSteps[state.speedIdx];
    video.playbackRate = rate;
    $('speedBtn').textContent = `${rate}×`;
    showToast(`Speed: ${rate}×`, 'ok');
  };

  $('muteBtn').onclick = () => {
    video.muted = !video.muted;
    $('muteBtn').textContent = video.muted ? '🔇' : '🔊';
  };
  $('volumeSlider').oninput = (e) => { video.volume = parseFloat(e.target.value); };

  $('saveBtn').onclick = () => openSavePrompt(false);
  $('saveAsBtn').onclick = () => openSavePrompt(true);
  $('saveCopyChoiceBtn').onclick = () => executeExport(Boolean(state.pendingSaveAs), false);
  $('saveNormChoiceBtn').onclick = () => executeExport(Boolean(state.pendingSaveAs), true);
  $('closeSaveChoiceBtn').onclick = closeSavePrompt;
  $('saveChoiceModal').onclick = (e) => { if (e.target === $('saveChoiceModal')) closeSavePrompt(); };

  $('cancelExportBtn').onclick = () => {
    $('cancelExportBtn').disabled = true;
    invoke('cancel_export').catch(() => {}).finally(() => { $('cancelExportBtn').disabled = false; });
  };

  const openExportFolder = () => {
    if (state.lastExportPath) {
      invoke('open_in_explorer', { path: state.lastExportPath }).catch((err) => showToast(`Explorer error: ${err}`, 'err'));
    }
  };
  $('openFolderBtn').onclick = openExportFolder;
  $('exportBannerOpenBtn').onclick = openExportFolder;
  $('exportBannerCloseBtn').onclick = hideExportBanner;

  $('helpBtn').onclick = () => $('helpModal').classList.remove('hidden');
  $('closeHelpBtn').onclick = () => $('helpModal').classList.add('hidden');
  $('helpModal').onclick = (e) => { if (e.target === $('helpModal')) $('helpModal').classList.add('hidden'); };

  window.addEventListener('keydown', (e) => {
    if (!$('saveChoiceModal').classList.contains('hidden')) {
      if (e.key === 'Escape') { e.preventDefault(); closeSavePrompt(); return; }
      if (e.key === 'Enter') { e.preventDefault(); executeExport(Boolean(state.pendingSaveAs), false); return; }
      if (e.code === 'KeyN') { e.preventDefault(); executeExport(Boolean(state.pendingSaveAs), true); return; }
      return;
    }

    if (e.target.tagName === 'INPUT' || e.target.tagName === 'TEXTAREA') return;
    const ctrl = e.ctrlKey || e.metaKey;

    if (ctrl) {
      const k = e.key.toLowerCase();
      if (k === 'z' || e.code === 'KeyZ') { e.preventDefault(); e.shiftKey ? redo() : undo(); return; }
      if (k === 'y' || e.code === 'KeyY') { e.preventDefault(); redo(); return; }
      if (k === 's' || e.code === 'KeyS') { e.preventDefault(); openSavePrompt(e.shiftKey); return; }
      if (k === 'e' || e.code === 'KeyE') { e.preventDefault(); openSavePrompt(false); return; }
      if (k === 'k' || e.code === 'KeyK') { e.preventDefault(); splitAtPlayhead(); return; }
      if (k === 'o' || e.code === 'KeyO') { e.preventDefault(); openDialog(); return; }
      return;
    }
    if (e.altKey) return;

    switch (e.code) {
      case 'Space': e.preventDefault(); togglePlay(); break;
      case 'Escape': if (state.toolMode === 'razor') { e.preventDefault(); setToolMode('select', true); } break;
      case 'KeyI': e.preventDefault(); markIn(); break;
      case 'KeyO': e.preventDefault(); markOut(); break;
      case 'KeyC': e.preventDefault(); setToolMode('razor', true); break;
      case 'KeyV': e.preventDefault(); setToolMode('select', true); break;
      case 'KeyR': e.preventDefault(); rotate90(); break;
      case 'KeyK': e.preventDefault(); jumpKeyframe(-1); break;
      case 'KeyL': e.preventDefault(); jumpKeyframe(1); break;
      case 'ArrowLeft':
      case 'KeyS':
      case 'Comma': e.preventDefault(); stepFrame(e.shiftKey ? -5 : -1); break;
      case 'ArrowRight':
      case 'KeyD':
      case 'Period': e.preventDefault(); stepFrame(e.shiftKey ? 5 : 1); break;
      case 'BracketLeft': e.preventDefault(); seekTo(getCurrentTime() - (e.shiftKey ? 10 : 1)); break;
      case 'BracketRight': e.preventDefault(); seekTo(getCurrentTime() + (e.shiftKey ? 10 : 1)); break;
      case 'ArrowUp':
        e.preventDefault();
        state.speedIdx = Math.min(state.speedSteps.length - 1, state.speedIdx + 1);
        video.playbackRate = state.speedSteps[state.speedIdx];
        $('speedBtn').textContent = `${video.playbackRate}×`;
        break;
      case 'ArrowDown':
        e.preventDefault();
        state.speedIdx = Math.max(0, state.speedIdx - 1);
        video.playbackRate = state.speedSteps[state.speedIdx];
        $('speedBtn').textContent = `${video.playbackRate}×`;
        break;
    }
  });

  // Native Tauri 2 Drag & Drop (100% Persian path safe)
  listen('tauri://drag-enter', () => $('dragOverlay').classList.remove('hidden'));
  listen('tauri://drag-leave', () => $('dragOverlay').classList.add('hidden'));
  listen('tauri://drag-drop', (event) => {
    $('dragOverlay').classList.add('hidden');
    const paths = event.payload?.paths;
    if (Array.isArray(paths) && paths.length > 0) loadMediaFile(paths[0]);
  });
})();