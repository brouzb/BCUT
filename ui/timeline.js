window.BCUTTimeline = (() => {
  const RULER_H = 20;
  const TRACK_Y = 24;
  const TRACK_H = 48;
  const HANDLE_W = 8;

  function fmtTimecode(sec) {
    if (!Number.isFinite(sec) || sec < 0) sec = 0;
    const h = Math.floor(sec / 3600);
    const m = Math.floor((sec % 3600) / 60);
    const s = Math.floor(sec % 60);
    const ms = Math.floor((sec - Math.floor(sec)) * 1000);
    return `${String(h).padStart(2,'0')}:${String(m).padStart(2,'0')}:${String(s).padStart(2,'0')}.${String(ms).padStart(3,'0')}`;
  }

  function fmtShort(sec) {
    if (!Number.isFinite(sec) || sec < 0) sec = 0;
    const m = Math.floor(sec / 60);
    const rem = sec % 60;
    return `${String(m).padStart(2,'0')}:${rem.toFixed(1).padStart(4,'0')}`;
  }

  function fmtRuler(sec, decimals) {
    if (!Number.isFinite(sec) || sec < 0) sec = 0;
    const h = Math.floor(sec / 3600);
    const m = Math.floor((sec % 3600) / 60);
    const s = sec % 60;
    if (h >= 1) return `${h}:${String(m).padStart(2,'0')}:${String(Math.floor(s)).padStart(2,'0')}`;
    if (decimals) return `${String(m).padStart(2,'0')}:${s.toFixed(1).padStart(4,'0')}`;
    return `${String(m).padStart(2,'0')}:${String(Math.floor(s)).padStart(2,'0')}`;
  }

  class TimelineCanvas {
    constructor(canvas, hoverTip, callbacks) {
      this.canvas = canvas;
      this.ctx = canvas.getContext('2d');
      this.hoverTip = hoverTip;
      this.cb = callbacks;

      this.duration = 0;
      this.currentTime = 0;
      this.zoom = 1.0;
      this.viewStart = 0;
      this.segments = [];
      this.pendingIn = null;
      this.peaks = new Uint8Array(0);
      this.keyframes = [];
      this.peaksPerSec = 20;

      this.hoverX = null;
      this.drag = null; // { type: 'playhead'|'start'|'end', segIdx }
      this._rafPending = false;

      this._bindEvents();
      this.resize();
    }

    get viewDur() { return this.duration > 0 ? this.duration / this.zoom : 1; }
    secToX(sec, w) { return this.duration > 0 ? ((sec - this.viewStart) / this.viewDur) * w : 0; }
    xToSec(x, w) {
      if (w <= 0 || this.duration <= 0) return 0;
      return Math.max(0, Math.min(this.duration, this.viewStart + (x / w) * this.viewDur));
    }

    clampView() {
      const maxStart = Math.max(0, this.duration - this.viewDur);
      this.viewStart = Math.max(0, Math.min(maxStart, this.viewStart));
    }

    resize() {
      const dpr = window.devicePixelRatio || 1;
      const rect = this.canvas.getBoundingClientRect();
      this.cssW = Math.max(10, rect.width);
      this.cssH = Math.max(10, rect.height);
      this.canvas.width = Math.floor(this.cssW * dpr);
      this.canvas.height = Math.floor(this.cssH * dpr);
      this.ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
      this.requestDraw();
    }

    requestDraw() {
      if (this._rafPending) return;
      this._rafPending = true;
      requestAnimationFrame(() => {
        this._rafPending = false;
        this.draw();
      });
    }

    _hitTestHandle(x) {
      const w = this.cssW;
      for (let i = 0; i < this.segments.length; i++) {
        const s = this.segments[i];
        const x1 = this.secToX(s.start, w);
        const x2 = this.secToX(s.end, w);
        if (Math.abs(x - x1) <= 9) return { type: 'start', segIdx: i };
        if (Math.abs(x - x2) <= 9) return { type: 'end', segIdx: i };
      }
      return null;
    }

    _bindEvents() {
      window.addEventListener('resize', () => this.resize());

      this.canvas.addEventListener('pointerdown', (e) => {
        if (this.duration <= 0) return;
        const rect = this.canvas.getBoundingClientRect();
        const x = Math.max(0, Math.min(this.cssW, e.clientX - rect.left));
        const hit = this._hitTestHandle(x);

        this.canvas.setPointerCapture(e.pointerId);
        if (hit) {
          this.drag = hit;
          this.cb.onDragStart?.(hit);
        } else {
          this.drag = { type: 'playhead' };
          this.cb.onSeek?.(this.xToSec(x, this.cssW), true);
        }
      });

      this.canvas.addEventListener('pointermove', (e) => {
        if (this.duration <= 0) return;
        const rect = this.canvas.getBoundingClientRect();
        const x = Math.max(0, Math.min(this.cssW, e.clientX - rect.left));
        this.hoverX = x;

        const sec = this.xToSec(x, this.cssW);
        this.hoverTip.textContent = fmtTimecode(sec);
        this.hoverTip.classList.remove('hidden');
        const tipW = this.hoverTip.offsetWidth || 84;
        this.hoverTip.style.left = `${Math.max(2, Math.min(this.cssW - tipW - 2, x - tipW / 2))}px`;

        if (!this.drag) {
          this.canvas.style.cursor = this._hitTestHandle(x) ? 'ew-resize' : 'pointer';
          this.requestDraw();
          return;
        }

        if (this.drag.type === 'playhead') {
          this.cb.onSeek?.(sec, true);
        } else {
          this.cb.onSegmentDrag?.(this.drag.segIdx, this.drag.type, sec);
        }
        this.requestDraw();
      });

      const endDrag = () => {
        if (!this.drag) return;
        const finished = this.drag;
        this.drag = null;
        this.cb.onDragEnd?.(finished);
      };
      this.canvas.addEventListener('pointerup', endDrag);
      this.canvas.addEventListener('pointercancel', endDrag);
      this.canvas.addEventListener('pointerleave', () => {
        this.hoverX = null;
        this.hoverTip.classList.add('hidden');
        this.requestDraw();
      });

      this.canvas.addEventListener('wheel', (e) => {
        if (this.duration <= 0) return;
        e.preventDefault();
        const rect = this.canvas.getBoundingClientRect();
        const mx = Math.max(0, Math.min(this.cssW, e.clientX - rect.left));
        if (e.shiftKey) {
          this.viewStart += this.viewDur * 0.18 * (e.deltaY > 0 ? 1 : -1);
          this.clampView();
        } else {
          const anchor = this.xToSec(mx, this.cssW);
          const factor = e.deltaY < 0 ? 1.32 : 1 / 1.32;
          this.zoom = Math.max(1.0, Math.min(20.0, this.zoom * factor));
          if (this.zoom < 1.04) this.zoom = 1.0;
          this.viewStart = anchor - (mx / this.cssW) * this.viewDur;
          this.clampView();
        }
        this.cb.onZoomChange?.(this.zoom);
        this.requestDraw();
      }, { passive: false });
    }

    draw() {
      const ctx = this.ctx;
      const w = this.cssW;
      const h = this.cssH;
      ctx.clearRect(0, 0, w, h);

      // 1. Track Background
      ctx.fillStyle = '#11131a';
      ctx.strokeStyle = '#2a2e3a';
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.roundRect(0.5, TRACK_Y + 0.5, w - 1, TRACK_H - 1, 7);
      ctx.fill();
      ctx.stroke();

      if (this.duration <= 0) return;

      const vStart = this.viewStart;
      const vDur = this.viewDur;
      const vEnd = vStart + vDur;

      // 2. Dynamic Time Ruler
      const niceSteps = [0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600];
      const targetTicks = Math.max(4, w / 100);
      const rawStep = vDur / targetTicks;
      const majorStep = niceSteps.find(s => s >= rawStep) || 3600;
      const showDec = majorStep < 1.0;
      const firstTick = Math.floor(vStart / majorStep) * majorStep;

      ctx.font = '10px "Cascadia Mono", Consolas, monospace';
      ctx.fillStyle = '#8b92a5';
      for (let t = firstTick; t <= vEnd + majorStep * 0.5; t += majorStep) {
        if (t >= vStart - 0.001 && t <= vEnd + 0.001 && t <= this.duration + 0.001) {
          const x = this.secToX(t, w);
          ctx.strokeStyle = '#4b5563';
          ctx.beginPath();
          ctx.moveTo(x, 11); ctx.lineTo(x, RULER_H);
          ctx.stroke();
          if (x < w - 36) ctx.fillText(fmtRuler(t, showDec), x + 3, 10);
        }
        const mid = t + majorStep * 0.5;
        if (mid > vStart && mid < vEnd && mid < this.duration) {
          const mx = this.secToX(mid, w);
          ctx.strokeStyle = '#2d3240';
          ctx.beginPath();
          ctx.moveTo(mx, 15); ctx.lineTo(mx, RULER_H);
          ctx.stroke();
        }
      }

      // 3. Acoustic Waveform
      if (this.peaks.length > 0) {
        const stepPx = 3.2;
        const barW = 2.0;
        const barCount = Math.max(24, Math.floor(w / stepPx));
        const midY = TRACK_Y + TRACK_H / 2;
        const maxHalf = TRACK_H * 0.42;
        ctx.fillStyle = 'rgba(59, 130, 246, 0.52)';

        for (let i = 0; i < barCount; i++) {
          const t0 = vStart + (i / barCount) * vDur;
          const t1 = vStart + ((i + 1) / barCount) * vDur;
          const idx0 = Math.max(0, Math.min(this.peaks.length - 1, Math.floor(t0 * this.peaksPerSec)));
          const idx1 = Math.max(idx0, Math.min(this.peaks.length - 1, Math.floor(t1 * this.peaksPerSec)));
          let pk = 0;
          for (let k = idx0; k <= idx1; k++) if (this.peaks[k] > pk) pk = this.peaks[k];
          const halfH = Math.max(1.2, Math.pow(pk / 255, 0.72) * maxHalf);
          ctx.fillRect(i * stepPx, midY - halfH, barW, halfH * 2);
        }
      }

      // 3b. Subtle Keyframe Ticks (MP4/MOV/M4V — zero clutter auto-skip when dense)
      if (this.keyframes.length > 0) {
        ctx.fillStyle = 'rgba(251, 191, 36, 0.72)';
        let lastX = -10;
        for (let i = 0; i < this.keyframes.length; i++) {
          const kf = this.keyframes[i];
          if (kf < vStart) continue;
          if (kf > vEnd) break;
          const kx = this.secToX(kf, w);
          if (kx - lastX >= 4.5) {
            ctx.fillRect(kx - 0.6, TRACK_Y + TRACK_H - 7, 1.2, 6);
            lastX = kx;
          }
        }
      }

      // 4. Dark Masks for Removed Gaps
      ctx.fillStyle = 'rgba(7, 8, 12, 0.68)';
      const drawGap = (gs, ge) => {
        if (ge <= vStart || gs >= vEnd || ge <= gs + 0.001) return;
        const x1 = Math.max(0, Math.min(w, this.secToX(gs, w)));
        const x2 = Math.max(0, Math.min(w, this.secToX(ge, w)));
        if (x2 - x1 > 0.5) ctx.fillRect(x1, TRACK_Y + 1, x2 - x1, TRACK_H - 2);
      };
      if (this.segments.length === 0) {
        drawGap(0, this.duration);
      } else {
        drawGap(0, this.segments[0].start);
        for (let i = 0; i < this.segments.length - 1; i++) drawGap(this.segments[i].end, this.segments[i + 1].start);
        drawGap(this.segments[this.segments.length - 1].end, this.duration);
      }

      // 5. Kept Clip Boxes & Draggable Handles
      for (let i = 0; i < this.segments.length; i++) {
        const s = this.segments[i];
        if (s.end < vStart || s.start > vEnd) continue;
        const rawX1 = this.secToX(s.start, w);
        const rawX2 = this.secToX(s.end, w);
        const x1 = Math.max(0, Math.min(w, rawX1));
        const x2 = Math.max(0, Math.min(w, rawX2));
        const cw = Math.max(6, x2 - x1);

        ctx.fillStyle = 'rgba(34, 197, 94, 0.14)';
        ctx.fillRect(x1, TRACK_Y + 1, cw, TRACK_H - 2);

        ctx.fillStyle = '#22c55e';
        ctx.fillRect(x1, TRACK_Y + 1, cw, 2.5);
        ctx.fillRect(x1, TRACK_Y + TRACK_H - 3.5, cw, 2.5);

        if (rawX1 >= -4 && rawX1 <= w + 4) {
          ctx.fillStyle = '#16a34a';
          ctx.fillRect(x1, TRACK_Y + 1, HANDLE_W, TRACK_H - 2);
          ctx.fillStyle = '#fff';
          ctx.fillRect(x1 + 3, TRACK_Y + 16, 2, 16);
        }
        if (rawX2 >= -4 && rawX2 <= w + 4) {
          ctx.fillStyle = '#16a34a';
          ctx.fillRect(x2 - HANDLE_W, TRACK_Y + 1, HANDLE_W, TRACK_H - 2);
          ctx.fillStyle = '#fff';
          ctx.fillRect(x2 - HANDLE_W + 3, TRACK_Y + 16, 2, 16);
        }
        if (cw >= 36) {
          ctx.fillStyle = 'rgba(22, 163, 74, 0.9)';
          ctx.fillRect(x1 + 11, TRACK_Y + 5, 22, 14);
          ctx.fillStyle = '#fff';
          ctx.font = 'bold 9.5px "Cascadia Mono", Consolas, monospace';
          ctx.fillText(`#${i + 1}`, x1 + 14, TRACK_Y + 15);
        }
      }

      // 6. Pending In Marker
      if (this.pendingIn !== null) {
        const px = this.secToX(this.pendingIn, w);
        if (px >= 0 && px <= w) {
          ctx.save();
          ctx.strokeStyle = '#22c55e';
          ctx.lineWidth = 2;
          ctx.setLineDash([4, 3]);
          ctx.beginPath(); ctx.moveTo(px, TRACK_Y); ctx.lineTo(px, TRACK_Y + TRACK_H); ctx.stroke();
          ctx.restore();
        }
      }

      // 7. Hover Cursor
      if (this.hoverX !== null) {
        ctx.save();
        ctx.strokeStyle = 'rgba(255,255,255,0.35)';
        ctx.lineWidth = 1;
        ctx.setLineDash([3, 3]);
        ctx.beginPath(); ctx.moveTo(this.hoverX, TRACK_Y); ctx.lineTo(this.hoverX, TRACK_Y + TRACK_H); ctx.stroke();
        ctx.restore();
      }

      // 8. Playhead Needle
      const phX = this.secToX(this.currentTime, w);
      if (phX >= -2 && phX <= w + 2) {
        ctx.fillStyle = '#3b82f6';
        ctx.fillRect(phX - 4.5, TRACK_Y - 5, 9, 6);
        ctx.fillRect(phX - 1.2, TRACK_Y, 2.4, TRACK_H + 3);
      }
    }
  }

  function drawAudioStage(canvas, peaks, peaksPerSec, duration, currentTime) {
    if (!canvas || canvas.offsetWidth <= 10) return;
    const dpr = window.devicePixelRatio || 1;
    const w = canvas.offsetWidth;
    const h = canvas.offsetHeight;
    if (canvas.width !== Math.floor(w * dpr) || canvas.height !== Math.floor(h * dpr)) {
      canvas.width = Math.floor(w * dpr);
      canvas.height = Math.floor(h * dpr);
    }
    const ctx = canvas.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const midY = h / 2;
    ctx.strokeStyle = '#232734';
    ctx.beginPath(); ctx.moveTo(0, midY); ctx.lineTo(w, midY); ctx.stroke();

    if (peaks.length > 0 && duration > 0) {
      const grad = ctx.createLinearGradient(0, 0, 0, h);
      grad.addColorStop(0, '#4ade80');
      grad.addColorStop(0.5, '#3b82f6');
      grad.addColorStop(1, '#4ade80');
      ctx.fillStyle = grad;

      const stepPx = 4.5;
      const barW = 2.6;
      const count = Math.max(30, Math.floor(w / stepPx));
      const maxHalf = h * 0.43;
      for (let i = 0; i < count; i++) {
        const idx0 = Math.floor((i / count) * peaks.length);
        const idx1 = Math.max(idx0, Math.min(peaks.length - 1, Math.floor(((i + 1) / count) * peaks.length)));
        let pk = 0;
        for (let k = idx0; k <= idx1; k++) if (peaks[k] > pk) pk = peaks[k];
        const hh = Math.max(1.5, Math.pow(pk / 255, 0.72) * maxHalf);
        ctx.fillRect(i * stepPx, midY - hh, barW, hh * 2);
      }

      const px = Math.max(0, Math.min(w, (currentTime / duration) * w));
      ctx.fillStyle = '#ffffff';
      ctx.fillRect(px - 1, 0, 2, h);
    }
  }

  return { TimelineCanvas, drawAudioStage, fmtTimecode, fmtShort };
})();