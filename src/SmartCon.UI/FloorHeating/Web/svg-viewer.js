// Интерактивный SVG-рендер плана этажа, контуров, транзитов, коллекторов и анимации потока воды.
(function (global) {
  'use strict';

  const SVG_NS = 'http://www.w3.org/2000/svg';
  const PALETTE = [
    '#3b82f6', '#10b981', '#f59e0b', '#ec4899', '#8b5cf6',
    '#06b6d4', '#f97316', '#84cc16', '#eab308', '#14b8a6',
    '#6366f1', '#ef4444', '#0ea5e9', '#a855f7'
  ];

  function el(tag, attrs, parent) {
    const n = document.createElementNS(SVG_NS, tag);
    if (attrs) {
      for (const k of Object.keys(attrs)) {
        n.setAttribute(k, String(attrs[k]));
      }
    }
    if (parent) parent.appendChild(n);
    return n;
  }

  function polyToPath(pts) {
    if (!pts || pts.length < 3) return '';
    let d = `M ${pts[0].x} ${-pts[0].y}`;
    for (let i = 1; i < pts.length; i++) {
      d += ` L ${pts[i].x} ${-pts[i].y}`;
    }
    return d + ' Z';
  }

  function tempToColor(tC) {
    // 20°C (холодно-синий) -> 26°C (зелёный) -> 30°C (оранжевый) -> 35°C (красный)
    const t = Math.max(18, Math.min(36, Number.isFinite(tC) ? tC : 20));
    const ratio = (t - 18) / 18;
    const hue = 210 - ratio * 200;
    return `hsla(${hue.toFixed(0)}, 82%, 52%, 0.28)`;
  }

  function segmentToPath(s) {
    if (s.kind === 'arc' && s.r > 0.1) {
      const sweep = Math.abs(s.sweepAngle);
      const large = sweep > Math.PI ? 1 : 0;
      // В SVG ось Y перевёрнута, поэтому положительный угол (CCW в Revit) соответствует sweepFlag=0.
      const sf = s.sweepAngle >= 0 ? 0 : 1;
      return `M ${s.x1.toFixed(1)} ${(-s.y1).toFixed(1)} A ${s.r.toFixed(1)} ${s.r.toFixed(1)} 0 ${large} ${sf} ${s.x2.toFixed(1)} ${(-s.y2).toFixed(1)}`;
    }
    return `M ${s.x1.toFixed(1)} ${(-s.y1).toFixed(1)} L ${s.x2.toFixed(1)} ${(-s.y2).toFixed(1)}`;
  }

  function pointInPoly(px, py, pts) {
    let inside = false;
    for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) {
      const xi = pts[i].x, yi = pts[i].y;
      const xj = pts[j].x, yj = pts[j].y;
      const intersect = ((yi > py) !== (yj > py)) && (px < (xj - xi) * (py - yi) / ((yj - yi) || 1e-9) + xi);
      if (intersect) inside = !inside;
    }
    return inside;
  }

  function projectToSegmentExact(px, py, ax, ay, bx, by) {
    const dx = bx - ax, dy = by - ay;
    const lenSq = dx * dx + dy * dy;
    const len = Math.sqrt(lenSq);
    if (len < 1e-6) return { t: 0, s: 0, len: 0, x: ax, y: ay, dist: Math.hypot(px - ax, py - ay) };
    const t = Math.max(0, Math.min(1, ((px - ax) * dx + (py - ay) * dy) / lenSq));
    const qx = ax + t * dx, qy = ay + t * dy;
    return { t, s: t * len, len, x: qx, y: qy, dist: Math.hypot(px - qx, py - qy) };
  }

  function polygonSignedArea(pts) {
    let area = 0;
    for (let i = 0; i < pts.length; i++) {
      const a = pts[i], b = pts[(i + 1) % pts.length];
      area += a.x * b.y - b.x * a.y;
    }
    return area;
  }

  class FloorSvgViewer {
    constructor(svgEl, callbacks) {
      this.svg = svgEl;
      this.cb = callbacks || {};
      this.view = { x: 0, y: 0, w: 1000, h: 1000 };
      this.bounds = null;
      this.rooms = [];
      this.doors = [];
      this.collectors = [];
      this.circuits = [];
      this.penetrations = [];
      this.issueHighlights = { roomIds: [], points: [] };
      this.thermalByRoom = {};
      this.roomSettings = {};
      this.perimeterZonesByRoom = {};
      this.heatedByTransitsRoomIds = [];
      this.pocketRoomIds = [];
      this.selectedRoomId = null;
      this.selectedCollectorId = null;
      this.selectedExclusion = null;
      this.selectedPerimEdge = null;
      this.placingMode = false;
      this.exclusionMode = false;
      this.placingSpanMm = 1400;
      this._hoverSnap = null;
      this._drawingExclusion = null;
      this._draggingExclusion = null;
      this._draggingPerim = null;
      this._perimRafId = null;
      this._perimLayerEl = null;
      this._perimHandlesLayerEl = null;
      this.animating = false;
      this._animRafId = null;
      this._animMaskGroup = null;
      this._animItems = [];
      this._hidePathsOnRender = false;
      this.options = { transits: true, loops: true, labels: true, thermalMap: false, colorMode: 'flow' };
      this._dragging = false;
      this._draggingCollectorId = null;
      this._dragStart = null;
      this._moved = false;
      this._bindEvents();
    }

    _bindEvents() {
      this.svg.addEventListener('wheel', (e) => {
        e.preventDefault();
        const factor = e.deltaY > 0 ? 1.15 : 0.87;
        const pt = this._clientToWorld(e.clientX, e.clientY);
        const sx = pt.x;
        const sy = -pt.y;
        const nw = this.view.w * factor;
        const nh = this.view.h * factor;
        const rx = (sx - this.view.x) / this.view.w;
        const ry = (sy - this.view.y) / this.view.h;
        this.view.x = sx - rx * nw;
        this.view.y = sy - ry * nh;
        this.view.w = nw;
        this.view.h = nh;
        this._applyViewBox();
      }, { passive: false });

      this.svg.addEventListener('mousedown', (e) => {
        if (e.button === 0 && this.exclusionMode) {
          const wpt = this._clientToWorld(e.clientX, e.clientY);
          const host = this.rooms.find(r => (r.boundary || []).length >= 3 && pointInPoly(wpt.x, wpt.y, r.boundary));
          if (!host) return;
          e.preventDefault();
          const sx = Math.round(wpt.x / 50) * 50;
          const sy = Math.round(wpt.y / 50) * 50;
          this._drawingExclusion = { roomId: host.roomId, startX: sx, startY: sy, curX: sx, curY: sy };
          this._dragging = false;
          this._moved = false;
          return;
        }
        if (e.button !== 0 && e.button !== 1) return;
        const ctm = this.svg.getScreenCTM();
        this._dragging = true;
        this._moved = false;
        this._dragStart = {
          cx: e.clientX,
          cy: e.clientY,
          vx: this.view.x,
          vy: this.view.y,
          scaleX: ctm ? (1 / ctm.a) : (this.view.w / Math.max(1, this.svg.getBoundingClientRect().width)),
          scaleY: ctm ? (1 / ctm.d) : (this.view.h / Math.max(1, this.svg.getBoundingClientRect().height))
        };
      });

      window.addEventListener('mousemove', (e) => {
        if (this._draggingPerim) {
          e.preventDefault();
          const d = this._draggingPerim;
          const wpt = this._clientToWorld(e.clientX, e.clientY);
          const rawDepth = (wpt.x - d.ax) * d.inNx + (wpt.y - d.ay) * d.inNy;
          let snapped = e.altKey ? Math.round(rawDepth) : Math.round(rawDepth / 50) * 50;
          let snappedToNeighbor = false;
          // Примагничивание к ширине ранта на смежных (перпендикулярных/соседних) стенах,
          // чтобы не вымерять одинаковую ширину вручную (отключается клавишей Alt).
          if (!e.altKey && Array.isArray(d.neighborWidths) && d.neighborWidths.length > 0 && rawDepth > 150) {
            let bestDiff = 120;
            let bestW = null;
            for (const nw of d.neighborWidths) {
              const diff = Math.abs(rawDepth - nw);
              if (diff <= bestDiff) {
                bestDiff = diff;
                bestW = nw;
              }
            }
            if (bestW != null) {
              snapped = bestW;
              snappedToNeighbor = true;
            }
          }
          const clamped = snapped <= 150 ? 0 : Math.max(200, Math.min(d.maxWidthMm, snapped));
          if (clamped !== d.curWidthMm || snappedToNeighbor !== d.snappedToNeighbor) {
            d.curWidthMm = clamped;
            d.snappedToNeighbor = snappedToNeighbor;
            this._moved = true;
            if (this._perimRafId == null) {
              this._perimRafId = requestAnimationFrame(() => {
                this._perimRafId = null;
                this._processPerimDragFrame();
              });
            }
          }
          return;
        }
        if (this._drawingExclusion) {
          e.preventDefault();
          const wpt = this._clientToWorld(e.clientX, e.clientY);
          this._drawingExclusion.curX = Math.round(wpt.x / 50) * 50;
          this._drawingExclusion.curY = Math.round(wpt.y / 50) * 50;
          this._moved = true;
          this.render();
          return;
        }
        if (this._draggingExclusion) {
          e.preventDefault();
          const d = this._draggingExclusion;
          const wpt = this._clientToWorld(e.clientX, e.clientY);
          const dx = Math.round((wpt.x - d.startX) / 50) * 50;
          const dy = Math.round((wpt.y - d.startY) / 50) * 50;
          const rs = this.roomSettings[d.roomId];
          const ex = rs && Array.isArray(rs.manualExclusions) ? rs.manualExclusions.find(item => item.id === d.id) : null;
          if (!ex) return;
          const minSz = 250;
          let nx = d.origX, ny = d.origY, nw = d.origW, nh = d.origH;
          if (d.mode === 'move') {
            nx = d.origX + dx;
            ny = d.origY + dy;
          } else {
            if (d.mode.includes('w')) {
              const clampedDx = Math.min(dx, d.origW - minSz);
              nx = d.origX + clampedDx;
              nw = d.origW - clampedDx;
            }
            if (d.mode.includes('e')) {
              nw = Math.max(minSz, d.origW + dx);
            }
            if (d.mode.includes('s')) {
              const clampedDy = Math.min(dy, d.origH - minSz);
              ny = d.origY + clampedDy;
              nh = d.origH - clampedDy;
            }
            if (d.mode.includes('n')) {
              nh = Math.max(minSz, d.origH + dy);
            }
          }
          if (nx !== ex.xMm || ny !== ex.yMm || nw !== ex.widthMm || nh !== ex.heightMm) {
            ex.xMm = nx; ex.yMm = ny; ex.widthMm = nw; ex.heightMm = nh;
            this._moved = true;
            // При перетаскивании или ресайзе в другое помещение автоматически переносим принадлежность зоны.
            const targetRoomId = this._findRoomForRect(nx, ny, nw, nh);
            if (targetRoomId && targetRoomId !== d.roomId) {
              if (this.cb.onTransferExclusion) this.cb.onTransferExclusion(d.roomId, targetRoomId, ex);
              d.roomId = targetRoomId;
              this.selectedRoomId = targetRoomId;
              this.selectedExclusion = { roomId: targetRoomId, id: ex.id };
            }
            this.render();
            if (this.cb.onUpdateExclusion) this.cb.onUpdateExclusion(d.roomId, ex, true);
          }
          return;
        }
        if (this._draggingCollectorId) {
          e.preventDefault();
          const wpt = this._clientToWorld(e.clientX, e.clientY);
          const col = this.collectors.find(c => c.collectorId === this._draggingCollectorId);
          if (col) {
            if (!this._moved && this._collectorDragStart) {
              const distPx = Math.hypot(e.clientX - this._collectorDragStart.cx, e.clientY - this._collectorDragStart.cy);
              if (distPx <= 2) return;
            }
            const snap = this.snapCollectorPoint(wpt.x, wpt.y, col.spanMm || 1400);
            if (snap) {
              const changed = !col.centerPoint ||
                Math.hypot(col.centerPoint.x - snap.x, col.centerPoint.y - snap.y) > 20 ||
                col.roomId !== snap.roomId;
              col.roomId = snap.roomId;
              col.centerPoint = { x: snap.x, y: snap.y };
              col.forwardDir = snap.forwardDir || null;
              this._moved = true;
              this.render();
              if (changed && this.cb.onMoveCollector) this.cb.onMoveCollector(col.collectorId, snap, true);
            }
          }
          return;
        }
        if (this.placingMode && !this._dragging) {
          const rect = this.svg.getBoundingClientRect();
          if (e.clientX >= rect.left && e.clientX <= rect.right && e.clientY >= rect.top && e.clientY <= rect.bottom) {
            const wpt = this._clientToWorld(e.clientX, e.clientY);
            this._hoverSnap = this.snapCollectorPoint(wpt.x, wpt.y, this.placingSpanMm || 1400);
            this.render();
          }
          return;
        }
        if (!this._dragging || !this._dragStart) return;
        const dx = e.clientX - this._dragStart.cx;
        const dy = e.clientY - this._dragStart.cy;
        if (Math.hypot(dx, dy) > 4) this._moved = true;
        this.view.x = this._dragStart.vx - dx * this._dragStart.scaleX;
        this.view.y = this._dragStart.vy - dy * this._dragStart.scaleY;
        this._applyViewBox();
      });

      this.svg.addEventListener('mouseleave', () => {
        if (this._hoverSnap) {
          this._hoverSnap = null;
          this.render();
        }
      });

      window.addEventListener('mouseup', (e) => {
        if (this._draggingPerim) {
          const d = this._draggingPerim;
          const wasMoved = this._moved;
          this._draggingPerim = null;
          this._moved = false;
          if (this._perimRafId != null) {
            cancelAnimationFrame(this._perimRafId);
            this._perimRafId = null;
          }
          this.svg.classList.remove('dragging-perim');
          if (wasMoved && this.cb.onCommitPerimeter) {
            this.cb.onCommitPerimeter(d.roomId, d.edgeIndex, d.curWidthMm > 150 ? d.curWidthMm : null);
          } else if (!wasMoved && d.curWidthMm > 150 && this.cb.onSelectPerimeterEdge) {
            // Выделяем в инспекторе только уже настроенное ребро (не рисуем «0 мм» на пустых стенах).
            this.cb.onSelectPerimeterEdge(d.roomId, d.edgeIndex);
          }
          return;
        }
        if (this._drawingExclusion) {
          const dr = this._drawingExclusion;
          this._drawingExclusion = null;
          this._moved = false;
          const rawW = Math.abs(dr.curX - dr.startX);
          const rawH = Math.abs(dr.curY - dr.startY);
          let xMm, yMm, widthMm, heightMm;
          if (rawW < 150 && rawH < 150) {
            // Быстрый клик — ставим удобную зону 1200×600 мм по центру клика (шаг 50 мм).
            widthMm = 1200;
            heightMm = 600;
            xMm = Math.round((dr.startX - widthMm * 0.5) / 50) * 50;
            yMm = Math.round((dr.startY - heightMm * 0.5) / 50) * 50;
          } else {
            xMm = Math.min(dr.startX, dr.curX);
            yMm = Math.min(dr.startY, dr.curY);
            widthMm = Math.max(250, rawW);
            heightMm = Math.max(250, rawH);
          }
          const targetRoomId = this._findRoomForRect(xMm, yMm, widthMm, heightMm) || dr.roomId;
          if (this.cb.onCreateExclusion) {
            this.cb.onCreateExclusion(targetRoomId, { xMm, yMm, widthMm, heightMm });
          }
          return;
        }
        if (this._draggingExclusion) {
          const d = this._draggingExclusion;
          const wasMoved = this._moved;
          this._draggingExclusion = null;
          this._moved = false;
          const rs = this.roomSettings[d.roomId];
          const ex = rs && Array.isArray(rs.manualExclusions) ? rs.manualExclusions.find(item => item.id === d.id) : null;
          if (wasMoved && ex && this.cb.onUpdateExclusion) {
            this.cb.onUpdateExclusion(d.roomId, ex, false);
          }
          return;
        }
        if (this._draggingCollectorId) {
          const colId = this._draggingCollectorId;
          const wasMoved = this._moved;
          this._draggingCollectorId = null;
          this._collectorDragStart = null;
          this._moved = false;
          this.svg.classList.remove('dragging-col');
          if (wasMoved && this.cb.onMoveCollector) {
            const col = this.collectors.find(c => c.collectorId === colId);
            const wpt = this._clientToWorld(e.clientX, e.clientY);
            const snap = this.snapCollectorPoint(wpt.x, wpt.y, col ? (col.spanMm || 1400) : 1400);
            if (snap) this.cb.onMoveCollector(colId, snap, false);
          }
          return;
        }
        if (!this._dragging) return;
        const wasMoved = this._moved;
        this._dragging = false;
        if (!wasMoved && this.placingMode) {
          const wpt = this._clientToWorld(e.clientX, e.clientY);
          const snap = this.snapCollectorPoint(wpt.x, wpt.y, this.placingSpanMm || 1400);
          if (snap && this.cb.onPlaceCollector) {
            this.cb.onPlaceCollector(snap);
          }
        }
      });
    }

    _findRoomForRect(xMm, yMm, widthMm, heightMm) {
      const cx = xMm + widthMm * 0.5;
      const cy = yMm + heightMm * 0.5;
      for (const r of this.rooms) {
        if ((r.boundary || []).length >= 3 && pointInPoly(cx, cy, r.boundary)) return r.roomId;
      }
      // Если центр попал ровно в стену между комнатами — ищем комнату с наибольшим числом внутренних четвертей.
      const probes = [
        [xMm + widthMm * 0.25, yMm + heightMm * 0.25],
        [xMm + widthMm * 0.75, yMm + heightMm * 0.25],
        [xMm + widthMm * 0.25, yMm + heightMm * 0.75],
        [xMm + widthMm * 0.75, yMm + heightMm * 0.75]
      ];
      let bestId = null, bestHits = 0;
      for (const r of this.rooms) {
        const pts = r.boundary || [];
        if (pts.length < 3) continue;
        let hits = 0;
        for (const [px, py] of probes) {
          if (pointInPoly(px, py, pts)) hits++;
        }
        if (hits > bestHits) { bestHits = hits; bestId = r.roomId; }
      }
      return bestId;
    }

    _clientToWorld(cx, cy) {
      // Используем нативную матрицу экрана SVG: точно учитывает viewBox, preserveAspectRatio, ресайз и DPI.
      const ctm = this.svg.getScreenCTM();
      if (ctm) {
        const pt = this.svg.createSVGPoint();
        pt.x = cx;
        pt.y = cy;
        const world = pt.matrixTransform(ctm.inverse());
        return { x: world.x, y: -world.y };
      }
      const rect = this.svg.getBoundingClientRect();
      const nx = (cx - rect.left) / Math.max(1, rect.width);
      const ny = (cy - rect.top) / Math.max(1, rect.height);
      return { x: this.view.x + nx * this.view.w, y: -(this.view.y + ny * this.view.h) };
    }

    _applyViewBox() {
      this.svg.setAttribute('viewBox', `${this.view.x.toFixed(1)} ${this.view.y.toFixed(1)} ${this.view.w.toFixed(1)} ${this.view.h.toFixed(1)}`);
    }

    setData(data, renderOpts) {
      this.stopAnimation();
      this.rooms = data.rooms || [];
      this.doors = data.doors || [];
      this.collectors = data.collectors || [];
      this.circuits = data.circuits || [];
      this.penetrations = data.penetrations || [];
      this.issueHighlights = data.issueHighlights || { roomIds: [], points: [] };
      this.thermalByRoom = data.thermalByRoom || {};
      this.roomSettings = data.roomSettings || {};
      this.perimeterZonesByRoom = data.perimeterZonesByRoom || {};
      this.heatedByTransitsRoomIds = data.heatedByTransitsRoomIds || [];
      this.pocketRoomIds = data.pocketRoomIds || [];
      this.selectedRoomId = data.selectedRoomId || null;
      this.selectedCollectorId = data.selectedCollectorId || null;
      this.selectedExclusion = data.selectedExclusion || null;
      this.selectedPerimEdge = data.selectedPerimEdge || null;
      if (data.options) this.options = Object.assign({}, this.options, data.options);
      this._computeBounds();
      // Скрываем пути труб сразу в момент рендера, если сразу за ним стартует анимация (устраняет мелькание полной раскладки).
      this._hidePathsOnRender = Boolean(renderOpts && renderOpts.hidePathsForAnim);
      try {
        this.render();
      } finally {
        this._hidePathsOnRender = false;
      }
    }

    setPlacingMode(on, spanMm) {
      this.stopAnimation();
      this.placingMode = !!on;
      if (this.placingMode) {
        this.exclusionMode = false;
        this._drawingExclusion = null;
        this.svg.classList.remove('exclusion-mode');
      }
      if (spanMm > 0) this.placingSpanMm = spanMm;
      if (!this.placingMode) this._hoverSnap = null;
      this.svg.classList.toggle('placing', this.placingMode);
      this.render();
    }

    setExclusionMode(on) {
      this.stopAnimation();
      this.exclusionMode = !!on;
      if (this.exclusionMode) {
        this.placingMode = false;
        this._hoverSnap = null;
        this.svg.classList.remove('placing');
      } else {
        this._drawingExclusion = null;
      }
      this.svg.classList.toggle('exclusion-mode', this.exclusionMode);
      this.render();
    }

    stopAnimation() {
      if (this._animRafId != null) {
        cancelAnimationFrame(this._animRafId);
        this._animRafId = null;
      }
      for (const item of this._animItems) {
        if (item.isMasked) {
          item.el.removeAttribute('mask');
        } else {
          item.el.style.strokeDasharray = '';
          item.el.style.strokeDashoffset = '';
        }
        item.el.style.visibility = '';
      }
      this._animItems = [];
      // Гарантируем видимость всех контуров, даже если пути были скрыты на рендере до запуска playBuildAnimation.
      for (const p of this.svg.querySelectorAll('path[data-anim-key]')) {
        if (p.style.visibility === 'hidden') p.style.visibility = '';
      }
      if (this._animMaskGroup) {
        this._animMaskGroup.remove();
        this._animMaskGroup = null;
      }
      if (this.animating) {
        this.animating = false;
        if (this.cb.onAnimationState) this.cb.onAnimationState(false);
      }
    }

    playBuildAnimation(opts) {
      this.stopAnimation();
      const rawPaths = Array.from(this.svg.querySelectorAll('path[data-anim-key]'));
      if (rawPaths.length === 0) return;

      const chainMap = new Map();
      for (const pathEl of rawPaths) {
        const key = pathEl.dataset.animKey;
        const colId = pathEl.dataset.animCol || 'C1';
        const seq = Number(pathEl.dataset.animSeq || 0);
        let len = 0;
        try { len = pathEl.getTotalLength(); } catch { len = 0; }
        if (!isFinite(len) || len <= 0.1) continue;
        if (!chainMap.has(key)) chainMap.set(key, { key, colId, idx: Number(pathEl.dataset.animIdx || 0), parts: [], totalLen: 0 });
        chainMap.get(key).parts.push({ el: pathEl, seq, len });
      }
      const chains = Array.from(chainMap.values());
      if (chains.length === 0) return;

      // Маски в userSpaceOnUse: пунктирные транзиты проявляются без мерцания и «плавания» штрихов.
      let defs = this.svg.querySelector('defs');
      if (!defs) {
        defs = document.createElementNS(SVG_NS, 'defs');
        this.svg.insertBefore(defs, this.svg.firstChild);
      }
      const maskGroup = document.createElementNS(SVG_NS, 'g');
      maskGroup.setAttribute('id', 'fhAnimMasks');
      defs.appendChild(maskGroup);
      this._animMaskGroup = maskGroup;

      const b = this.bounds || { minX: -50000, minY: -50000, w: 100000, h: 100000 };
      const pad = Math.max(40000, b.w * 2, b.h * 2);
      const mx = (b.minX - pad).toFixed(0);
      const my = (-(b.minY + b.h) - pad).toFixed(0);
      const mw = (b.w + pad * 2).toFixed(0);
      const mh = (b.h + pad * 2).toFixed(0);

      let maskSeq = 0;
      const byCollector = new Map();
      for (const ch of chains) {
        ch.parts.sort((a, b) => a.seq - b.seq);
        let acc = 0;
        for (const p of ch.parts) {
          p.s0 = acc;
          acc += p.len;
          p.s1 = acc;
          const hasDash = Boolean(p.el.getAttribute('stroke-dasharray'));
          if (hasDash) {
            const maskId = `fh-am-${++maskSeq}`;
            const mask = document.createElementNS(SVG_NS, 'mask');
            mask.setAttribute('id', maskId);
            mask.setAttribute('maskUnits', 'userSpaceOnUse');
            mask.setAttribute('x', mx); mask.setAttribute('y', my);
            mask.setAttribute('width', mw); mask.setAttribute('height', mh);
            const mPath = document.createElementNS(SVG_NS, 'path');
            mPath.setAttribute('d', p.el.getAttribute('d') || '');
            mPath.setAttribute('fill', 'none');
            mPath.setAttribute('stroke', '#ffffff');
            const sw = Number(p.el.getAttribute('stroke-width')) || 22;
            mPath.setAttribute('stroke-width', (sw * 2.4 + 12).toFixed(1));
            mPath.setAttribute('stroke-linecap', 'round');
            mPath.setAttribute('stroke-linejoin', 'round');
            mPath.style.strokeDasharray = `${p.len.toFixed(2)} ${(p.len + 20).toFixed(2)}`;
            mPath.style.strokeDashoffset = p.len.toFixed(2);
            mask.appendChild(mPath);
            maskGroup.appendChild(mask);
            p.el.setAttribute('mask', `url(#${maskId})`);
            p.el.style.visibility = 'hidden';
            p.isMasked = true;
            p.targetPath = mPath;
          } else {
            p.el.style.strokeDasharray = `${p.len.toFixed(2)} ${(p.len + 20).toFixed(2)}`;
            p.el.style.strokeDashoffset = p.len.toFixed(2);
            p.el.style.visibility = 'hidden';
            p.isMasked = false;
            p.targetPath = p.el;
          }
          this._animItems.push(p);
        }
        ch.totalLen = acc;
        if (!byCollector.has(ch.colId)) byCollector.set(ch.colId, []);
        byCollector.get(ch.colId).push(ch);
      }

      let maxWave = 1;
      for (const list of byCollector.values()) {
        list.sort((a, b) => a.key.localeCompare(b.key));
        list.forEach((ch, i) => { ch.waveIdx = i; ch.waveSize = list.length; });
        maxWave = Math.max(maxWave, list.length);
      }

      // Сбалансированная плавная длительность (~2.0–3.4 с: мягкое «дорогое» растекание без суеты и без 6-секундного ожидания).
      const totalDrawMs = (opts && opts.durationMs) || Math.min(3400, Math.max(2000, 1750 + maxWave * 95));
      const staggerTotalMs = Math.min(totalDrawMs * 0.36, Math.max(0, (maxWave - 1) * 70));
      const singleMs = totalDrawMs - staggerTotalMs;
      const startTime = performance.now();

      this.animating = true;
      if (this.cb.onAnimationState) this.cb.onAnimationState(true);

      // Кубическое сглаживание (easeInOutCubic) даёт более плавный разгон и мягкое завершение каждого контура.
      const easeInOutCubic = (t) => (t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2);

      const tick = (now) => {
        if (!this.animating) return;
        const elapsed = now - startTime;
        for (const ch of chains) {
          const stagger = ch.waveSize > 1 ? (ch.waveIdx / (ch.waveSize - 1)) * staggerTotalMs : 0;
          const localT = Math.max(0, Math.min(1, (elapsed - stagger) / Math.max(1, singleMs)));
          const drawn = easeInOutCubic(localT) * ch.totalLen;
          for (const p of ch.parts) {
            if (drawn <= p.s0 + 0.05) {
              if (p.el.style.visibility !== 'hidden') p.el.style.visibility = 'hidden';
              p.targetPath.style.strokeDashoffset = p.len.toFixed(2);
            } else {
              if (p.el.style.visibility !== 'visible') p.el.style.visibility = 'visible';
              const rem = Math.max(0, p.len - (drawn - p.s0));
              p.targetPath.style.strokeDashoffset = rem.toFixed(2);
            }
          }
        }
        if (elapsed >= totalDrawMs + 80) {
          this.stopAnimation();
          return;
        }
        this._animRafId = requestAnimationFrame(tick);
      };
      this._animRafId = requestAnimationFrame(tick);
    }

    setAnimating(on) {
      if (on) this.playBuildAnimation();
      else this.stopAnimation();
    }

    fitView() {
      if (!this.bounds) return;
      // Компактные поля (~2.5% + 120 мм), чтобы план сразу плотно заполнял окно без ручного зума.
      const pad = Math.max(this.bounds.w, this.bounds.h) * 0.025 + 120;
      const rect = this.svg.getBoundingClientRect();
      const aspect = rect.width > 0 && rect.height > 0 ? rect.width / rect.height : 1.5;
      let w = this.bounds.w + pad * 2;
      let h = this.bounds.h + pad * 2;
      if (w / h > aspect) h = w / aspect; else w = h * aspect;
      const cx = this.bounds.minX + this.bounds.w * 0.5;
      const cy = -(this.bounds.minY + this.bounds.h * 0.5);
      this.view = { x: cx - w * 0.5, y: cy - h * 0.5, w, h };
      this._applyViewBox();
    }

    _computeBounds() {
      let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
      for (const r of this.rooms) {
        for (const p of r.boundary || []) {
          if (p.x < minX) minX = p.x;
          if (p.y < minY) minY = p.y;
          if (p.x > maxX) maxX = p.x;
          if (p.y > maxY) maxY = p.y;
        }
      }
      if (!isFinite(minX)) { this.bounds = null; return; }
      this.bounds = { minX, minY, maxX, maxY, w: Math.max(1000, maxX - minX), h: Math.max(1000, maxY - minY) };
    }

    snapCollectorPoint(wx, wy, spanMm) {
      const span = Math.max(200, spanMm || 1400);
      const half = span * 0.5;
      let best = null;
      let bestDist = Infinity;
      let bestScore = Infinity;
      let hostRoom = null;

      for (const r of this.rooms) {
        if ((r.boundary || []).length >= 3 && pointInPoly(wx, wy, r.boundary)) {
          hostRoom = r;
          break;
        }
      }

      for (const r of this.rooms) {
        const pts = r.boundary || [];
        if (pts.length < 3) continue;
        const inThisRoom = hostRoom && hostRoom.roomId === r.roomId;
        const ccwSign = polygonSignedArea(pts) >= 0 ? 1 : -1;

        for (let i = 0; i < pts.length; i++) {
          const a = pts[i], b = pts[(i + 1) % pts.length];
          const pr = projectToSegmentExact(wx, wy, a.x, a.y, b.x, b.y);
          // Если курсор внутри комнаты — предпочитаем грань именно этой комнаты (не перепрыгиваем через стену к соседу).
          const score = pr.dist + (hostRoom && !inThisRoom ? 260 : 0);
          if (pr.len < 1 || score >= bestScore) continue;
          const dx = b.x - a.x, dy = b.y - a.y;
          const isHoriz = Math.abs(dy) <= 1e-4;
          const isVert = Math.abs(dx) <= 1e-4;
          const rx = isHoriz ? (dx >= 0 ? 1 : -1) : (dx / pr.len);
          const ry = isVert ? (dy >= 0 ? 1 : -1) : (dy / pr.len);
          const fx = -ry * ccwSign;
          const fy = rx * ccwSign;

          // Зажимаем центр шкафа в пределы стены [half, len - half] и избегаем попадания в дверь.
          let sBest = pr.len >= span ? Math.max(half, Math.min(pr.len - half, pr.s)) : pr.len * 0.5;
          let fits = pr.len >= span;
          if (fits) {
            const blocked = [];
            for (const d of this.doors) {
              if (d.roomA !== r.roomId && d.roomB !== r.roomId) continue;
              const dMidX = d.origin.x + d.axis.x * ((d.spanStartMm + d.spanEndMm) * 0.5);
              const dMidY = d.origin.y + d.axis.y * ((d.spanStartMm + d.spanEndMm) * 0.5);
              const perp = Math.abs((dMidX - a.x) * fx + (dMidY - a.y) * fy);
              const align = Math.abs(d.axis.x * rx + d.axis.y * ry);
              if (align < 0.99 || perp > (d.wallThicknessMm || 0) + 2) continue;
              const sDoor = (dMidX - a.x) * rx + (dMidY - a.y) * ry;
              const dHalf = Math.abs(d.spanEndMm - d.spanStartMm) * 0.5;
              const lo = sDoor - dHalf;
              const hi = sDoor + dHalf;
              if (hi <= 0 || lo >= pr.len) continue;
              blocked.push({ lo: Math.max(0, lo), hi: Math.min(pr.len, hi) });
            }
            if (blocked.some(iv => sBest + half > iv.lo + 0.5 && sBest - half < iv.hi - 0.5)) {
              blocked.sort((u, v) => u.lo - v.lo);
              const free = [];
              let cursor = 0;
              for (const iv of blocked) {
                if (iv.lo - cursor >= span - 0.01) free.push({ lo: cursor, hi: iv.lo });
                cursor = Math.max(cursor, iv.hi);
              }
              if (pr.len - cursor >= span - 0.01) free.push({ lo: cursor, hi: pr.len });
              if (free.length > 0) {
                let bestCand = sBest, bestDelta = Infinity;
                for (const iv of free) {
                  const cand = Math.max(iv.lo + half, Math.min(iv.hi - half, pr.s));
                  const delta = Math.abs(cand - pr.s);
                  if (delta < bestDelta) { bestDelta = delta; bestCand = cand; }
                }
                sBest = bestCand;
              } else {
                fits = false;
              }
            }
          }

          // Точная координата на линии ребра (без грубого Math.round — RiverGate.Resolve требует <= 0.001 мм!).
          const px = isHoriz ? a.x + sBest * rx : (isVert ? a.x : a.x + sBest * rx);
          const py = isVert ? a.y + sBest * ry : (isHoriz ? a.y : a.y + sBest * ry);
          bestDist = pr.dist;
          bestScore = score;
          best = {
            roomId: r.roomId,
            x: px,
            y: py,
            right: { x: rx, y: ry },
            forwardDir: { x: fx, y: fy },
            onWall: true,
            fits,
            spanMm: span
          };
        }
      }
      // Если кликнули близко к стене (< 600 мм), привязываем к стене; иначе — внутри помещения.
      if (best && bestDist <= 600) return best;
      if (hostRoom) {
        return {
          roomId: hostRoom.roomId,
          x: Math.round(wx * 10) / 10,
          y: Math.round(wy * 10) / 10,
          right: { x: 1, y: 0 },
          forwardDir: { x: 0, y: 1 },
          onWall: false,
          fits: true,
          spanMm: span
        };
      }
      return best;
    }

    _resolveCollectorPose(col) {
      const span = Math.max(200, col.spanMm || 1400);
      const pt = col.centerPoint || { x: 0, y: 0 };
      const room = this.rooms.find(r => r.roomId === col.roomId);
      if (room && (room.boundary || []).length >= 3) {
        const pts = room.boundary;
        const ccwSign = polygonSignedArea(pts) >= 0 ? 1 : -1;
        let best = null, bestDist = Infinity;
        for (let i = 0; i < pts.length; i++) {
          const a = pts[i], b = pts[(i + 1) % pts.length];
          const pr = projectToSegmentExact(pt.x, pt.y, a.x, a.y, b.x, b.y);
          if (pr.len < 1 || pr.dist >= bestDist) continue;
          const dx = b.x - a.x, dy = b.y - a.y;
          const rx = dx / pr.len, ry = dy / pr.len;
          bestDist = pr.dist;
          best = {
            x: pt.x, y: pt.y,
            right: { x: rx, y: ry },
            forwardDir: { x: -ry * ccwSign, y: rx * ccwSign },
            onWall: true,
            fits: pr.len + 0.5 >= span,
            spanMm: span
          };
        }
        if (best && bestDist <= 120) return best;
      }
      const fwd = col.forwardDir && (Math.abs(col.forwardDir.x) > 1e-4 || Math.abs(col.forwardDir.y) > 1e-4)
        ? col.forwardDir : { x: 0, y: 1 };
      const fLen = Math.hypot(fwd.x, fwd.y) || 1;
      const fx = fwd.x / fLen, fy = fwd.y / fLen;
      return {
        x: pt.x, y: pt.y,
        right: { x: fy, y: -fx },
        forwardDir: { x: fx, y: fy },
        onWall: false,
        fits: true,
        spanMm: span
      };
    }

    _drawCollectorCabinet(parent, pose, label, portPitchMm, isSel, isGhost) {
      const w = pose.spanMm || 1400;
      const depth = 170; // Реалистичная глубина коллекторного шкафа в масштабе плана, мм.
      const rx = pose.right.x, ry = pose.right.y;
      const fx = pose.forwardDir.x, fy = pose.forwardDir.y;
      const angleDeg = Math.atan2(-ry, rx) * 180 / Math.PI;
      // В локальной СК (с перевёрнутой SVG-осью Y) направление внутрь помещения задаёт знак dot(+localY, forwardSvg).
      const ySign = (ry * fx - rx * fy) >= 0 ? 1 : -1;
      const yMin = pose.onWall ? (ySign < 0 ? -depth : 0) : -depth * 0.5;
      const yFront = pose.onWall ? ySign * depth : ySign * depth * 0.5;

      const accent = pose.fits === false ? '#ef4444' : '#f59e0b';
      const gWrap = el('g', {
        opacity: isGhost ? 0.72 : 1,
        cursor: isGhost ? 'crosshair' : 'grab',
        'pointer-events': isGhost ? 'none' : 'all'
      }, parent);

      const gRot = el('g', {
        transform: `translate(${pose.x.toFixed(2)}, ${(-pose.y).toFixed(2)}) rotate(${angleDeg.toFixed(2)})`
      }, gWrap);

      // Корпус шкафа в реальную ширину вдоль стены.
      el('rect', {
        x: -w * 0.5, y: yMin, width: w, height: depth, rx: 18,
        fill: isSel ? 'rgba(245,158,11,0.34)' : 'rgba(15,23,42,0.88)',
        stroke: accent,
        'stroke-width': isSel ? 36 : 26,
        'stroke-dasharray': isGhost ? '90 50' : 'none'
      }, gRot);

      // Лицевая планка гребёнки (показывает, какой гранью шкаф обращён в помещение).
      el('line', {
        x1: -w * 0.5 + 24, y1: yFront - ySign * 28,
        x2: w * 0.5 - 24, y2: yFront - ySign * 28,
        stroke: accent, 'stroke-width': 18, 'stroke-opacity': 0.85
      }, gRot);

      // Порты выхода (парами подача/обратка вдоль ширины шкафа).
      const step = Math.max(50, portPitchMm || 50);
      const count = Math.max(2, Math.floor((w - 80) / step));
      const drawStep = count > 24 ? (w - 80) / 24 : step;
      const startX = -((Math.min(count, 24) - 1) * drawStep) * 0.5;
      for (let i = 0; i < Math.min(count, 24); i++) {
        el('circle', {
          cx: startX + i * drawStep,
          cy: yFront - ySign * 65,
          r: 13,
          fill: i % 2 === 0 ? '#ef4444' : '#3b82f6'
        }, gRot);
      }

      // Небольшие стрелки направления выхода труб в помещение.
      for (const frac of [-0.32, 0, 0.32]) {
        const ax = w * frac;
        const ay0 = yFront + ySign * 14;
        const ay1 = yFront + ySign * 78;
        el('path', {
          d: `M ${ax - 38} ${ay0} L ${ax} ${ay1} L ${ax + 38} ${ay0}`,
          fill: 'none', stroke: accent, 'stroke-width': 22, 'stroke-linecap': 'round', 'stroke-linejoin': 'round'
        }, gRot);
      }

      // Горизонтальный бейдж ID (не переворачивается при повороте шкафа на 90°/180°).
      const badgeShift = pose.onWall ? depth * 0.5 : 0;
      const bx = pose.x + fx * badgeShift;
      const by = -(pose.y + fy * badgeShift);
      el('rect', {
        x: bx - 145, y: by - 95, width: 290, height: 190, rx: 32,
        fill: accent, stroke: '#0f172a', 'stroke-width': 20
      }, gWrap);
      const t = el('text', {
        x: bx, y: by + 48,
        'text-anchor': 'middle',
        'font-size': 135,
        'font-weight': 700,
        fill: '#111827'
      }, gWrap);
      t.textContent = label;
      return gWrap;
    }

    render() {
      this.svg.innerHTML = '';
      if (!this.bounds) return;

      const defs = el('defs', null, this.svg);
      const pat = el('pattern', {
        id: 'fhExclHatch', width: 120, height: 120,
        patternUnits: 'userSpaceOnUse', patternTransform: 'rotate(45)'
      }, defs);
      el('rect', { x: 0, y: 0, width: 120, height: 120, fill: 'rgba(245,158,11,0.12)' }, pat);
      el('line', { x1: 0, y1: 0, x2: 0, y2: 120, stroke: 'rgba(245,158,11,0.34)', 'stroke-width': 22 }, pat);

      const patIssue = el('pattern', {
        id: 'fhIssueHatch', width: 160, height: 160,
        patternUnits: 'userSpaceOnUse', patternTransform: 'rotate(-45)'
      }, defs);
      el('rect', { x: 0, y: 0, width: 160, height: 160, fill: 'rgba(239,68,68,0.16)' }, patIssue);
      el('line', { x1: 0, y: 0, x2: 0, y2: 160, stroke: 'rgba(239,68,68,0.45)', 'stroke-width': 26 }, patIssue);

      // Штриховка рантовых (краевых) зон FM-04 в тёплых оранжевых тонах.
      const patPerim = el('pattern', {
        id: 'fhPerimHatch', width: 120, height: 120,
        patternUnits: 'userSpaceOnUse', patternTransform: 'rotate(45)'
      }, defs);
      el('rect', { x: 0, y: 0, width: 120, height: 120, fill: 'rgba(249,115,22,0.14)' }, patPerim);
      el('line', { x1: 0, y1: 0, x2: 0, y2: 120, stroke: 'rgba(249,115,22,0.38)', 'stroke-width': 18 }, patPerim);

      // Штриховка проходных комнат/карманов, обогреваемых транзитными магистралями (FM-05B).
      const patTransitHeat = el('pattern', {
        id: 'fhTransitHeatHatch', width: 150, height: 150,
        patternUnits: 'userSpaceOnUse', patternTransform: 'rotate(-45)'
      }, defs);
      el('rect', { x: 0, y: 0, width: 150, height: 150, fill: 'rgba(56,189,248,0.09)' }, patTransitHeat);
      el('line', { x1: 0, y1: 0, x2: 0, y2: 150, stroke: 'rgba(56,189,248,0.30)', 'stroke-width': 18 }, patTransitHeat);

      const roomsGroup = el('g', { id: 'layer-rooms' }, this.svg);
      const perimGroup = el('g', { id: 'layer-perimeter', 'pointer-events': 'none' }, this.svg);
      const issuesGroup = el('g', { id: 'layer-issues', 'pointer-events': 'none' }, this.svg);
      const doorsGroup = el('g', { id: 'layer-doors' }, this.svg);
      const transitGroup = el('g', { id: 'layer-transits' }, this.svg);
      const loopsGroup = el('g', { id: 'layer-loops' }, this.svg);
      const exclusionsGroup = el('g', { id: 'layer-exclusions' }, this.svg);
      const collectorsGroup = el('g', { id: 'layer-collectors' }, this.svg);
      const perimHandlesGroup = el('g', { id: 'layer-perim-handles' }, this.svg);
      const labelsGroup = el('g', { id: 'layer-labels' }, this.svg);
      this._perimLayerEl = perimGroup;
      this._perimHandlesLayerEl = perimHandlesGroup;

      // 1. Помещения (с кликом, опциональной тепловой картой и подсветкой обогрева транзитами FM-05B).
      const transitHeatedSet = new Set([...(this.heatedByTransitsRoomIds || []), ...(this.pocketRoomIds || [])]);
      const roomNameById = {};
      for (const r of this.rooms) roomNameById[r.roomId] = r.name || r.roomId;
      for (const r of this.rooms) {
        const selected = r.roomId === this.selectedRoomId;
        const th = this.thermalByRoom[r.roomId];
        const rs = this.roomSettings[r.roomId];
        const isTransitHeated = transitHeatedSet.has(r.roomId);
        let fill = selected ? 'var(--room-selected)' : 'var(--room-fill)';
        if (this.options.thermalMap && th && rs && rs.isHeated !== false) {
          fill = tempToColor(th.floorAvgTempC);
        } else if (isTransitHeated) {
          fill = 'url(#fhTransitHeatHatch)';
        } else if (rs && rs.isHeated === false) {
          fill = 'rgba(148,163,184,0.08)';
        }

        const p = el('path', {
          d: polyToPath(r.boundary),
          fill,
          stroke: selected ? 'var(--accent)' : 'var(--room-stroke)',
          'stroke-width': selected ? 70 : 40,
          cursor: (this.placingMode || this.exclusionMode) ? 'crosshair' : 'pointer'
        }, roomsGroup);
        p.addEventListener('click', (e) => {
          if (this.placingMode || this.exclusionMode || this._moved) return;
          e.stopPropagation();
          if (this.cb.onSelectRoom) this.cb.onSelectRoom(r.roomId);
        });

        for (const h of r.holes || []) {
          el('path', {
            d: polyToPath(h),
            fill: 'rgba(15,23,42,0.55)',
            stroke: 'var(--room-stroke)',
            'stroke-width': 25
          }, roomsGroup);
        }
      }

      // 1б. Подсветка проблемных помещений и точек (например, CORRIDOR_HEAT_DISCONNECTED в 1 слое).
      const issueRoomSet = new Set((this.issueHighlights && this.issueHighlights.roomIds) || []);
      if (issueRoomSet.size > 0) {
        for (const r of this.rooms) {
          if (!issueRoomSet.has(r.roomId)) continue;
          el('path', {
            d: polyToPath(r.boundary),
            fill: 'url(#fhIssueHatch)',
            stroke: '#ef4444',
            'stroke-width': 65,
            'stroke-dasharray': '150 75'
          }, issuesGroup);
        }
      }
      const issuePts = (this.issueHighlights && this.issueHighlights.points) || [];
      for (const ip of issuePts) {
        if (!ip || !Number.isFinite(ip.x) || !Number.isFinite(ip.y)) continue;
        const ix = ip.x, iy = -ip.y;
        el('circle', {
          cx: ix, cy: iy, r: 170,
          fill: 'rgba(239,68,68,0.22)', stroke: '#ef4444', 'stroke-width': 32
        }, issuesGroup);
        const mark = el('text', {
          x: ix, y: iy + 62,
          'text-anchor': 'middle', 'font-size': 185, 'font-weight': 700, fill: '#ef4444'
        }, issuesGroup);
        mark.textContent = '!';
      }

      // 2. Дверные проёмы и проходные гильзы в стенах.
      for (const d of this.doors) {
        const x1 = d.origin.x + d.axis.x * d.spanStartMm;
        const y1 = d.origin.y + d.axis.y * d.spanStartMm;
        const x2 = d.origin.x + d.axis.x * d.spanEndMm;
        const y2 = d.origin.y + d.axis.y * d.spanEndMm;
        el('line', {
          x1, y1: -y1, x2, y2: -y2,
          stroke: 'var(--door-stroke)',
          'stroke-width': 75,
          'stroke-linecap': 'butt',
          'stroke-opacity': 0.75
        }, doorsGroup);
      }
      for (const wp of this.penetrations) {
        if (!wp || !wp.centerPoint) continue;
        const cx = wp.centerPoint.x;
        const cy = -wp.centerPoint.y;
        const cEl = el('circle', {
          cx, cy, r: Math.max(45, (wp.sleeveDiameterMm || 25) * 1.4),
          fill: 'rgba(239,68,68,0.28)',
          stroke: '#ef4444',
          'stroke-width': 22,
          cursor: 'help'
        }, doorsGroup);
        const nameA = roomNameById[wp.roomA] || wp.roomA || '?';
        const nameB = roomNameById[wp.roomB] || wp.roomB || '?';
        const branch = wp.isSupply ? 'подача' : 'обратка';
        const dia = Math.round(wp.sleeveDiameterMm || 25);
        const wallT = Math.round(wp.wallThicknessMm || 0);
        const tit = el('title', null, cEl);
        tit.textContent = `Проходная гильза Ø${dia} мм · ${nameA} ↔ ${nameB} · контур #${(wp.circuitIndex || 0) + 1} (${branch})` +
          (wallT > 0 ? ` · стена ${wallT} мм` : '');
      }

      // 3. Трубы: всегда красная подача, синяя обратка, фиолетовый разворот; пунктир — только для транзитов.
      const colPosMap = {};
      for (const col of this.collectors) {
        if (col && col.collectorId && col.centerPoint) colPosMap[col.collectorId] = col.centerPoint;
      }

      const appendSegToD = (parts, seg, needMove) => {
        if (needMove) parts.push(`M ${seg.x1.toFixed(1)} ${(-seg.y1).toFixed(1)}`);
        if (seg.kind === 'arc' && seg.r > 0.1) {
          const large = Math.abs(seg.sweepAngle) > Math.PI ? 1 : 0;
          const sf = seg.sweepAngle >= 0 ? 0 : 1;
          parts.push(`A ${seg.r.toFixed(1)} ${seg.r.toFixed(1)} 0 ${large} ${sf} ${seg.x2.toFixed(1)} ${(-seg.y2).toFixed(1)}`);
        } else {
          parts.push(`L ${seg.x2.toFixed(1)} ${(-seg.y2).toFixed(1)}`);
        }
      };

      const reverseSeg = (seg) => ({
        kind: seg.kind,
        x1: seg.x2, y1: seg.y2,
        x2: seg.x1, y2: seg.y1,
        r: seg.r,
        sweepAngle: seg.kind === 'arc' ? -seg.sweepAngle : 0,
        role: seg.role
      });

      const strokeForRole = (role) => {
        const rl = (role || '').toLowerCase();
        if (rl.includes('return')) return '#3b82f6';
        if (rl.includes('center')) return '#a855f7';
        return '#ef4444';
      };

      // Группируем непрерывные отрезки внутри каждой ветки в единый <path> для ровного пунктира и плавной анимации.
      const orientSegs = (segs, colPt, wantAwayFromCollector) => {
        if (!segs || segs.length === 0 || !colPt) return segs || [];
        const dStart = Math.hypot(segs[0].x1 - colPt.x, segs[0].y1 - colPt.y);
        const dEnd = Math.hypot(segs[segs.length - 1].x2 - colPt.x, segs[segs.length - 1].y2 - colPt.y);
        const startsAtCol = dStart <= dEnd;
        if (wantAwayFromCollector ? startsAtCol : !startsAtCol) return segs;
        return segs.slice().reverse().map(reverseSeg);
      };

      for (const c of this.circuits) {
        if (c.isTransit && !this.options.transits) continue;
        if (!c.isTransit && !this.options.loops) continue;

        const animKey = `${c.collectorId || 'C1'}|${c.roomId}|${c.circuitIndex}`;
        const sw = c.isTransit ? 22 : 28;
        const rawSegs = c.segments || [];
        if (rawSegs.length === 0) continue;

        // Для транзитов делим на подачу/обратку и ориентируем по физическому направлению потока.
        const colPt = colPosMap[c.collectorId || 'C1'];
        let runs = [];
        if (c.isTransit) {
          const supSegs = rawSegs.filter(s => !(s.role || '').toLowerCase().includes('return'));
          const retSegs = rawSegs.filter(s => (s.role || '').toLowerCase().includes('return'));
          if (supSegs.length > 0) runs.push({ segs: orientSegs(supSegs, colPt, true), role: 'TransitSupply', seq: 10 });
          if (retSegs.length > 0) runs.push({ segs: orientSegs(retSegs, colPt, false), role: 'TransitReturn', seq: 600 });
        } else {
          // Внутри комнаты сохраняем порядок ядра, разбивая только при смене роли (чтобы цвет подачи/обратки менялся чисто).
          let cur = null;
          let seqCursor = 100;
          for (const seg of rawSegs) {
            const r = seg.role || 'LoopSupply';
            if (!cur || cur.role !== r) {
              cur = { segs: [], role: r, seq: seqCursor++ };
              runs.push(cur);
            }
            cur.segs.push(seg);
          }
        }

        for (const run of runs) {
          const dParts = [];
          let prevEnd = null;
          for (const seg of run.segs) {
            const needMove = !prevEnd || Math.hypot(seg.x1 - prevEnd.x, seg.y1 - prevEnd.y) > 2;
            appendSegToD(dParts, seg, needMove);
            prevEnd = { x: seg.x2, y: seg.y2 };
          }
          const attrs = {
            d: dParts.join(' '),
            fill: 'none',
            stroke: strokeForRole(run.role),
            'stroke-opacity': c.isTransit ? 0.9 : 0.98,
            'stroke-width': sw,
            'stroke-linecap': 'round',
            'stroke-linejoin': 'round',
            'data-anim-key': animKey,
            'data-anim-col': c.collectorId || 'C1',
            'data-anim-idx': c.circuitIndex,
            'data-anim-seq': run.seq
          };
          // Пунктир используется ТОЛЬКО для транзитов (в комнате и подача, и обратка сплошные).
          if (c.isTransit) attrs['stroke-dasharray'] = '115 62';
          if (this._hidePathsOnRender) attrs.style = 'visibility:hidden';
          el('path', attrs, c.isTransit ? transitGroup : loopsGroup);
        }
      }

      // 3б. Пользовательские запретные зоны (без тёплого пола) с перетаскиванием и 4 ручками ресайза.
      for (const r of this.rooms) {
        const rs = this.roomSettings[r.roomId];
        const list = rs && Array.isArray(rs.manualExclusions) ? rs.manualExclusions : [];
        for (const ex of list) {
          if (!ex || ex.widthMm < 100 || ex.heightMm < 100) continue;
          const isSel = Boolean(this.selectedExclusion && this.selectedExclusion.roomId === r.roomId && this.selectedExclusion.id === ex.id);
          const sx = ex.xMm;
          const sy = -(ex.yMm + ex.heightMm);
          const gEx = el('g', { cursor: this.exclusionMode ? 'crosshair' : 'move' }, exclusionsGroup);
          el('rect', {
            x: sx, y: sy, width: ex.widthMm, height: ex.heightMm, rx: 18,
            fill: 'url(#fhExclHatch)',
            stroke: isSel ? '#f59e0b' : 'rgba(245,158,11,0.78)',
            'stroke-width': isSel ? 42 : 26,
            'stroke-dasharray': isSel ? 'none' : '90 45'
          }, gEx);

          const areaM2 = (ex.widthMm * ex.heightMm) / 1000000;
          const fontSz = Math.max(95, Math.min(160, Math.min(ex.widthMm, ex.heightMm) * 0.24));
          const lbl = el('text', {
            x: sx + ex.widthMm * 0.5,
            y: sy + ex.heightMm * 0.5 + fontSz * 0.35,
            'text-anchor': 'middle',
            'font-size': fontSz.toFixed(0),
            'font-weight': 600,
            fill: 'var(--excl-text)',
            'paint-order': 'stroke',
            stroke: 'var(--canvas-bg)',
            'stroke-width': 45,
            'pointer-events': 'none'
          }, gEx);
          lbl.textContent = `${ex.label || 'Без ТП'} · ${areaM2.toFixed(1)} м²`;

          gEx.addEventListener('mousedown', (e) => {
            if (this.placingMode || this.exclusionMode || e.button !== 0) return;
            e.stopPropagation();
            e.preventDefault();
            this.stopAnimation();
            const wpt = this._clientToWorld(e.clientX, e.clientY);
            this._draggingExclusion = {
              roomId: r.roomId, id: ex.id, mode: 'move',
              startX: wpt.x, startY: wpt.y,
              origX: ex.xMm, origY: ex.yMm, origW: ex.widthMm, origH: ex.heightMm
            };
            this._moved = false;
            if (this.cb.onSelectExclusion) this.cb.onSelectExclusion(r.roomId, ex.id);
          });

          if (isSel && !this.placingMode && !this.exclusionMode) {
            const hSz = 110;
            const handles = [
              { mode: 'nw', hx: sx, hy: sy, cur: 'nwse-resize' },
              { mode: 'ne', hx: sx + ex.widthMm, hy: sy, cur: 'nesw-resize' },
              { mode: 'sw', hx: sx, hy: sy + ex.heightMm, cur: 'nesw-resize' },
              { mode: 'se', hx: sx + ex.widthMm, hy: sy + ex.heightMm, cur: 'nwse-resize' }
            ];
            for (const h of handles) {
              const hr = el('rect', {
                x: h.hx - hSz * 0.5, y: h.hy - hSz * 0.5, width: hSz, height: hSz, rx: 18,
                fill: '#f59e0b', stroke: '#0f172a', 'stroke-width': 24, cursor: h.cur
              }, exclusionsGroup);
              hr.addEventListener('mousedown', (e) => {
                if (e.button !== 0) return;
                e.stopPropagation();
                e.preventDefault();
                this.stopAnimation();
                const wpt = this._clientToWorld(e.clientX, e.clientY);
                this._draggingExclusion = {
                  roomId: r.roomId, id: ex.id, mode: h.mode,
                  startX: wpt.x, startY: wpt.y,
                  origX: ex.xMm, origY: ex.yMm, origW: ex.widthMm, origH: ex.heightMm
                };
                this._moved = false;
              });
            }
          }
        }
      }

      // 3в. Ghost-прямоугольник при рисовании новой зоны без ТП.
      if (this._drawingExclusion) {
        const dr = this._drawingExclusion;
        const rx = Math.min(dr.startX, dr.curX);
        const ry = Math.min(dr.startY, dr.curY);
        const rw = Math.max(50, Math.abs(dr.curX - dr.startX));
        const rh = Math.max(50, Math.abs(dr.curY - dr.startY));
        el('rect', {
          x: rx, y: -(ry + rh), width: rw, height: rh, rx: 18,
          fill: 'rgba(245,158,11,0.18)', stroke: '#f59e0b',
          'stroke-width': 32, 'stroke-dasharray': '90 50', 'pointer-events': 'none'
        }, exclusionsGroup);
      }

      // 4. Коллекторы (1…N) в реальную ширину, повёрнутые вдоль стены.
      for (const col of this.collectors) {
        const isSel = col.collectorId === this.selectedCollectorId;
        const pose = this._resolveCollectorPose(col);
        const g = this._drawCollectorCabinet(collectorsGroup, pose, col.collectorId, col.portPitchMm, isSel, false);
        g.addEventListener('mousedown', (e) => {
          if (this.placingMode || this.exclusionMode || e.button !== 0) return;
          e.stopPropagation();
          e.preventDefault();
          this.stopAnimation();
          this._draggingCollectorId = col.collectorId;
          this._collectorDragStart = { cx: e.clientX, cy: e.clientY };
          this._moved = false;
          this.svg.classList.add('dragging-col');
        });
        g.addEventListener('click', (e) => {
          if (this.placingMode || this.exclusionMode || this._moved) return;
          e.stopPropagation();
          if (this.cb.onSelectCollector) this.cb.onSelectCollector(col.collectorId);
        });
      }

      // 4б. Ghost-превью шкафа реальной ширины при постановке/переносе.
      if (this.placingMode && this._hoverSnap) {
        const ghostLabel = this._hoverSnap.fits === false ? '!' : '+';
        this._drawCollectorCabinet(collectorsGroup, this._hoverSnap, ghostLabel, 50, false, true);
      }

      // 4в. Рантовые (краевые) зоны FM-04: трапеции видны всегда, ручки — строго только у выделенного отапливаемого помещения.
      this._renderPerimeterZones(perimGroup, perimHandlesGroup, this._draggingPerim);

      // 5. Подписи помещений.
      if (this.options.labels) {
        for (const r of this.rooms) {
          const pts = r.boundary || [];
          if (pts.length === 0) continue;
          let sx = 0, sy = 0, minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity;
          for (const p of pts) {
            sx += p.x; sy += p.y;
            if (p.x < minX) minX = p.x;
            if (p.x > maxX) maxX = p.x;
            if (p.y < minY) minY = p.y;
            if (p.y > maxY) maxY = p.y;
          }
          const cx = sx / pts.length;
          const cy = -(sy / pts.length);
          const roomW = Math.max(800, maxX - minX);
          const roomH = Math.max(800, maxY - minY);
          const minDim = Math.min(roomW, roomH);
          // Адаптивный кегль подписи для узких коридоров и малых санузлов, чтобы текст не вылезал за стены.
          const titleSz = Math.round(Math.max(125, Math.min(205, minDim * 0.085)));
          const subSz = Math.round(Math.max(92, Math.min(148, titleSz * 0.72)));
          const th = this.thermalByRoom[r.roomId];
          const rs = this.roomSettings[r.roomId];
          const lbl = el('text', {
            x: cx, y: cy,
            'text-anchor': 'middle',
            'font-size': titleSz,
            'font-weight': 600,
            fill: 'var(--text)',
            'paint-order': 'stroke',
            stroke: 'var(--canvas-bg)',
            'stroke-width': Math.round(titleSz * 0.34),
            'pointer-events': 'none'
          }, labelsGroup);
          lbl.textContent = (r.name || r.roomId).replace(/\s+\d+$/, '');

          const sub = el('text', {
            x: cx, y: cy + Math.round(titleSz * 1.12),
            'text-anchor': 'middle',
            'font-size': subSz,
            fill: 'var(--muted)',
            'paint-order': 'stroke',
            stroke: 'var(--canvas-bg)',
            'stroke-width': Math.round(subSz * 0.36),
            'pointer-events': 'none'
          }, labelsGroup);
          const extra = transitHeatedSet.has(r.roomId)
            ? `${r.areaM2.toFixed(1)} м² · транзиты`
            : (rs && rs.isHeated === false
                ? 'без контура'
                : (th ? `${r.areaM2.toFixed(1)} м² · p=${Math.round((th.selectedPitchMm > 0 ? th.selectedPitchMm : (rs ? rs.pitchMm : 250)))} · ${th.floorAvgTempC.toFixed(1)}°C` : `${r.areaM2.toFixed(1)} м²`));
          sub.textContent = extra;
        }
      }
    }

    /** Пересечение двух прямых (заданных точкой и направляющим вектором). */
    _intersectLines(p1, d1, p2, d2) {
      const denom = d1.x * d2.y - d1.y * d2.x;
      if (Math.abs(denom) < 1e-6) return null;
      const dx = p2.x - p1.x;
      const dy = p2.y - p1.y;
      const t = (dx * d2.y - dy * d2.x) / denom;
      return { x: p1.x + d1.x * t, y: p1.y + d1.y * t };
    }

    /**
     * Строит локальные 45°-трапеции (для плавного live-превью при перетаскивании ручки и до ответа ядра).
     * Смежные рёбра с активным рантом стыкуются по пересечению смещённых прямых (45° при равной ширине).
     */
    _buildPreviewTrapezoids(room, widthByEdge) {
      const pts = room.boundary || [];
      const n = pts.length;
      if (n < 3) return [];
      const ccwSign = polygonSignedArea(pts) >= 0 ? 1 : -1;
      const edges = [];
      for (let i = 0; i < n; i++) {
        const a = pts[i], b = pts[(i + 1) % n];
        const dx = b.x - a.x, dy = b.y - a.y;
        const len = Math.hypot(dx, dy);
        if (len < 1e-3) {
          edges.push(null);
          continue;
        }
        const tx = dx / len, ty = dy / len;
        const inNx = -ty * ccwSign, inNy = tx * ccwSign;
        const w = widthByEdge.get(i) || 0;
        edges.push({ i, a, b, len, t: { x: tx, y: ty }, nIn: { x: inNx, y: inNy }, widthMm: w });
      }
      const polys = [];
      for (let i = 0; i < n; i++) {
        const cur = edges[i];
        if (!cur || cur.widthMm <= 150) continue;
        const prev = edges[(i - 1 + n) % n];
        const next = edges[(i + 1) % n];
        const offStart = { x: cur.a.x + cur.nIn.x * cur.widthMm, y: cur.a.y + cur.nIn.y * cur.widthMm };
        const offEnd = { x: cur.b.x + cur.nIn.x * cur.widthMm, y: cur.b.y + cur.nIn.y * cur.widthMm };
        let innerA = offStart;
        let innerB = offEnd;

        if (prev && prev.widthMm > 150) {
          const prevOff = { x: prev.b.x + prev.nIn.x * prev.widthMm, y: prev.b.y + prev.nIn.y * prev.widthMm };
          const hit = this._intersectLines(prevOff, prev.t, offStart, cur.t);
          if (hit && Math.hypot(hit.x - cur.a.x, hit.y - cur.a.y) <= Math.max(cur.widthMm, prev.widthMm) * 4.0) {
            innerA = hit;
          }
        }
        // Если на смежном ребре ранта нет — внутренний угол остаётся прямым (как в build_raw_edge_trapezoid ядра).
        // 45°-скос (трапеция) формируется только на стыке двух соседних рантовых рёбер.

        if (next && next.widthMm > 150) {
          const nextOff = { x: next.a.x + next.nIn.x * next.widthMm, y: next.a.y + next.nIn.y * next.widthMm };
          const hit = this._intersectLines(offEnd, cur.t, nextOff, next.t);
          if (hit && Math.hypot(hit.x - cur.b.x, hit.y - cur.b.y) <= Math.max(cur.widthMm, next.widthMm) * 4.0) {
            innerB = hit;
          }
        }

        // Защита от самопересечения при слишком узком ребре.
        const projA = (innerA.x - cur.a.x) * cur.t.x + (innerA.y - cur.a.y) * cur.t.y;
        const projB = (innerB.x - cur.a.x) * cur.t.x + (innerB.y - cur.a.y) * cur.t.y;
        if (projB - projA < 20) {
          const mid = { x: (offStart.x + offEnd.x) * 0.5, y: (offStart.y + offEnd.y) * 0.5 };
          polys.push([cur.a, cur.b, mid]);
        } else {
          polys.push([cur.a, cur.b, innerB, innerA]);
        }
      }
      return polys;
    }

    /** Собирает карту widthMm по индексам рёбер для комнаты с учётом активного перетаскивания. */
    _getEdgeWidthMap(roomId, dragOverride) {
      const map = new Map();
      const rs = this.roomSettings[roomId];
      const list = rs && Array.isArray(rs.edgePerimeterZones) ? rs.edgePerimeterZones : [];
      for (const item of list) {
        if (item && item.widthMm > 150) map.set(item.edgeIndex, item.widthMm);
      }
      if (dragOverride && dragOverride.roomId === roomId) {
        if (dragOverride.curWidthMm > 150) map.set(dragOverride.edgeIndex, dragOverride.curWidthMm);
        else map.delete(dragOverride.edgeIndex);
      }
      return map;
    }

    /** Обновляет только слои рантовых зон и ручек в кадре requestAnimationFrame (60 FPS). */
    _processPerimDragFrame() {
      if (!this._perimLayerEl || !this._perimHandlesLayerEl || !this._draggingPerim) return;
      this._renderPerimeterZones(this._perimLayerEl, this._perimHandlesLayerEl, this._draggingPerim);
    }

    /** Отрисовывает полупрозрачные 45°-трапеции (всегда) и контекстные ручки (строго у выбранного помещения). */
    _renderPerimeterZones(perimGroup, handlesGroup, dragOverride) {
      perimGroup.innerHTML = '';
      handlesGroup.innerHTML = '';

      // 1. Настроенные трапеции всех отапливаемых комнат (у перетаскиваемой комнаты показываем live-предпросмотр 45°-стыков).
      for (const r of this.rooms) {
        const rsRoom = this.roomSettings[r.roomId];
        if (rsRoom && rsRoom.isHeated === false) continue;
        const isDraggedRoom = dragOverride && dragOverride.roomId === r.roomId;
        const coreZones = this.perimeterZonesByRoom[r.roomId];
        if (!isDraggedRoom && Array.isArray(coreZones) && coreZones.length > 0) {
          for (const pz of coreZones) {
            const pPts = pz && pz.polygon && pz.polygon.points ? pz.polygon.points : [];
            if (pPts.length < 3) continue;
            el('path', {
              d: polyToPath(pPts),
              fill: 'url(#fhPerimHatch)',
              stroke: '#f97316',
              'stroke-width': 28,
              'stroke-dasharray': '95 50',
              'stroke-linejoin': 'round'
            }, perimGroup);
          }
          continue;
        }
        const widthMap = this._getEdgeWidthMap(r.roomId, dragOverride);
        if (widthMap.size === 0) continue;
        const polys = this._buildPreviewTrapezoids(r, widthMap);
        for (const pts of polys) {
          el('path', {
            d: polyToPath(pts),
            fill: 'url(#fhPerimHatch)',
            stroke: '#f97316',
            'stroke-width': isDraggedRoom ? 34 : 28,
            'stroke-dasharray': isDraggedRoom ? '70 35' : '95 50',
            'stroke-linejoin': 'round',
            opacity: isDraggedRoom ? 0.95 : 0.85
          }, perimGroup);
        }
      }

      // 2. Контекстные ручки показываем СТРОГО на рёбрах выделенного отапливаемого помещения.
      if (this.placingMode || this.exclusionMode || !this.selectedRoomId) return;
      const room = this.rooms.find(r => r.roomId === this.selectedRoomId);
      const rs = room ? this.roomSettings[room.roomId] : null;
      if (!room || !rs || rs.isHeated === false) return;
      const pts = room.boundary || [];
      if (pts.length < 3) return;

      const ccwSign = polygonSignedArea(pts) >= 0 ? 1 : -1;
      const widthMap = this._getEdgeWidthMap(room.roomId, dragOverride);
      const exteriorSet = new Set(Array.isArray(room.exteriorEdgeIndices) ? room.exteriorEdgeIndices : []);
      const ovOffsetMap = new Map();
      if (Array.isArray(rs.edgeOverrideOffsets)) {
        for (const ov of rs.edgeOverrideOffsets) {
          if (ov && ov.offsetMm >= 50) ovOffsetMap.set(ov.edgeIndex, ov.offsetMm);
        }
      }

      for (let i = 0; i < pts.length; i++) {
        const a = pts[i], b = pts[(i + 1) % pts.length];
        const dx = b.x - a.x, dy = b.y - a.y;
        const len = Math.hypot(dx, dy);
        if (len < 400) continue;
        const tx = dx / len, ty = dy / len;
        const inNx = -ty * ccwSign, inNy = tx * ccwSign;
        const activeW = widthMap.get(i) || 0;
        const isExt = exteriorSet.has(i);
        const ovMm = ovOffsetMap.get(i) || 0;

        // Подсвечиваем наружные стены выделенного помещения тонкой акцентной линией (подсказка для FM-04).
        if (isExt) {
          el('line', {
            x1: a.x, y1: -a.y, x2: b.x, y2: -b.y,
            stroke: '#38bdf8',
            'stroke-width': 78,
            'stroke-opacity': 0.55,
            'stroke-linecap': 'round',
            'pointer-events': 'none'
          }, perimGroup);
        }

        // Визуализация индивидуального отступа трубы от стены (OverrideOffsetMm, например под конвектор).
        if (ovMm >= 50) {
          el('line', {
            x1: a.x + inNx * ovMm, y1: -(a.y + inNy * ovMm),
            x2: b.x + inNx * ovMm, y2: -(b.y + inNy * ovMm),
            stroke: '#60a5fa',
            'stroke-width': 24,
            'stroke-dasharray': '70 45',
            'stroke-opacity': 0.85,
            'pointer-events': 'none'
          }, perimGroup);
        }

        const isDragged = dragOverride && dragOverride.roomId === room.roomId && dragOverride.edgeIndex === i;
        const isSelEdge = this.selectedPerimEdge && this.selectedPerimEdge.roomId === room.roomId && this.selectedPerimEdge.edgeIndex === i;
        const offsetMm = activeW > 150 ? activeW : 90;
        const midX = (a.x + b.x) * 0.5 + inNx * offsetMm;
        const midY = (a.y + b.y) * 0.5 + inNy * offsetMm;
        const angleDeg = Math.atan2(-ty, tx) * 180 / Math.PI;
        const curCursor = Math.abs(inNx) >= Math.abs(inNy) ? 'ew-resize' : 'ns-resize';

        const gH = el('g', {
          cursor: curCursor,
          'data-perim-edge': i
        }, handlesGroup);
        const hTitle = el('title', null, gH);
        hTitle.textContent = (isExt ? 'Наружная стена' : `Стена #${i + 1}`) +
          (activeW > 150 ? ` · рант ${Math.round(activeW)} мм (потяните для изменения)` : ' · потяните внутрь для рантовой зоны');

        // Невидимая увеличенная зона захвата, чтобы по ручке было легко попасть мышью.
        el('circle', {
          cx: midX, cy: -midY, r: 165,
          fill: 'transparent'
        }, gH);

        // Аккуратная таблетка-ручка вдоль ребра (оранжевая — рант активен, голубая обводка — наружная стена).
        el('rect', {
          x: -155, y: -42, width: 310, height: 84, rx: 42,
          transform: `translate(${midX.toFixed(1)}, ${(-midY).toFixed(1)}) rotate(${angleDeg.toFixed(2)})`,
          fill: activeW > 150 || isDragged ? '#f97316' : 'rgba(15,23,42,0.82)',
          stroke: isSelEdge || isDragged ? '#fef08a' : (activeW > 150 ? '#fff7ed' : (isExt ? '#38bdf8' : 'rgba(249,115,22,0.72)')),
          'stroke-width': isSelEdge || isDragged ? 26 : (isExt ? 24 : 18)
        }, gH);

        // Маленькая стрелка внутрь помещения — визуальная подсказка «потяни от стены».
        const arrowLen = 78;
        const ax0 = midX - inNx * 10, ay0 = -(midY - inNy * 10);
        const ax1 = midX + inNx * arrowLen, ay1 = -(midY + inNy * arrowLen);
        el('line', {
          x1: ax0, y1: ay0, x2: ax1, y2: ay1,
          stroke: activeW > 150 || isDragged ? '#fff7ed' : '#fb923c',
          'stroke-width': 20, 'stroke-linecap': 'round', 'pointer-events': 'none'
        }, gH);

        if (isDragged || (isSelEdge && activeW > 150)) {
          const badgeY = -midY - 125;
          const isSnapEq = Boolean(isDragged && dragOverride && dragOverride.snappedToNeighbor && activeW > 150);
          const labelTxt = isDragged && activeW <= 150
            ? 'убрать'
            : `${Math.round(activeW)} мм${isSnapEq ? ' =' : ''}`;
          const bw = Math.max(380, labelTxt.length * 76 + 90);
          el('rect', {
            x: midX - bw * 0.5, y: badgeY - 90, width: bw, height: 150, rx: 32,
            fill: 'rgba(15,23,42,0.92)', stroke: isSnapEq ? '#facc15' : '#f97316', 'stroke-width': isSnapEq ? 24 : 18,
            'pointer-events': 'none'
          }, handlesGroup);
          const t = el('text', {
            x: midX, y: badgeY + 24, 'text-anchor': 'middle',
            'font-size': 115, 'font-weight': 700, fill: isSnapEq ? '#fde047' : '#fb923c',
            'pointer-events': 'none'
          }, handlesGroup);
          t.textContent = labelTxt;
        }

        gH.addEventListener('mousedown', (e) => {
          if (e.button !== 0 || this.placingMode || this.exclusionMode) return;
          e.stopPropagation();
          e.preventDefault();
          this.stopAnimation();
          const maxWidthMm = 2000;
          const curMap = this._getEdgeWidthMap(room.roomId, null);
          const prevW = curMap.get((i - 1 + pts.length) % pts.length) || 0;
          const nextW = curMap.get((i + 1) % pts.length) || 0;
          const neighborWidths = [];
          if (prevW > 150) neighborWidths.push(prevW);
          if (nextW > 150 && nextW !== prevW) neighborWidths.push(nextW);
          this._draggingPerim = {
            roomId: room.roomId,
            edgeIndex: i,
            ax: a.x, ay: a.y,
            inNx, inNy,
            maxWidthMm,
            neighborWidths,
            snappedToNeighbor: false,
            curWidthMm: activeW > 150 ? activeW : 0
          };
          this._moved = false;
          this.svg.classList.add('dragging-perim');
        });
      }
    }
  }

  global.FloorSvgViewer = FloorSvgViewer;
})(window);
