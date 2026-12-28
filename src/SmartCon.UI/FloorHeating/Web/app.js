// Основная логика автономного WebView2-интерфейса тёплого пола SmartCon.
(function () {
  'use strict';

  const pending = new Map();
  let seq = 1;
  let computeSeq = 0;
  let state = {
    settings: null,
    rooms: [],
    doors: [],
    coveringPresets: [],
    pipeTypeInfos: [],
    systemTypeInfos: [],
    suggestedSupplySystemName: null,
    suggestedReturnSystemName: null,
    lastCompute: null,
    lastRevitSpec: null,
    license: null,
    selectedRoomId: null,
    selectedCollectorId: null,
    selectedExclusion: null,
    selectedPerimEdge: null,
    placingCollector: false,
    addingExclusion: false,
    movingCollectorId: null,
    computeTimer: null,
    suppressNextAutoAnim: false,
    silentCompute: false
  };

  /** Возвращает стандартную толщину стенки PEX-трубы для диаметров 16, 17 и 20 мм. */
  function wallThicknessForDia(diaMm) {
    if (diaMm >= 20) return 2.8;
    if (diaMm >= 17) return 2.0;
    return 2.2;
  }

  /** Безопасно парсит число, сохраняя 0 и отрицательные значения (без ловушки JS `0 || def`). */
  function parseNumOr(v, fallback) {
    if (v === '' || v == null) return fallback;
    const n = Number(v);
    return Number.isFinite(n) ? n : fallback;
  }

  /** Справочник теплоносителей для карточек коллекторов (вода и гликоли по ASHRAE / Melinder). */
  const HEAT_CARRIERS = [
    { id: 'Water', label: 'Вода (0 °C)' },
    { id: 'PropyleneGlycol30', label: 'Пропиленгликоль 30% (−13 °C)' },
    { id: 'PropyleneGlycol40', label: 'Пропиленгликоль 40% (−21 °C)' },
    { id: 'PropyleneGlycol50', label: 'Пропиленгликоль 50% (−34 °C)' },
    { id: 'EthyleneGlycol30', label: 'Этиленгликоль 30% (−16 °C)' },
    { id: 'EthyleneGlycol40', label: 'Этиленгликоль 40% (−25 °C)' },
    { id: 'EthyleneGlycol50', label: 'Этиленгликоль 50% (−37 °C)' }
  ];

  const EXCLUSION_PRESETS = ['Кухня', 'Шкаф', 'Кровать', 'Холодильник', 'Ванна'];

  function calcSpanFromCircuits(maxCircuits, portPitchMm, pipeDiaMm) {
    const n = Math.max(2, parseInt(maxCircuits, 10) || 12);
    const pitch = Math.max(50, portPitchMm || 50);
    const d = pipeDiaMm || 16;
    return Math.ceil(((2 * n - 1) * pitch + d + 150) / 50) * 50;
  }

  function syncBuildButtonLabel() {
    const btn = document.getElementById('btnBuildRevit');
    if (!btn) return;
    const locked = Boolean(state.license && state.license.supportsLicensing && !state.license.active);
    const hasExisting = state.lastRevitSpec && state.lastRevitSpec.pipeCount > 0;
    const baseText = hasExisting ? 'Перегенерировать в Revit' : 'Построить в Revit';
    btn.textContent = locked ? `🔒 ${baseText}` : baseText;
    btn.classList.toggle('locked', locked);
  }

  function formatLicenseExpiry(isoUtc) {
    if (!isoUtc) return '';
    const d = new Date(isoUtc);
    if (Number.isNaN(d.getTime())) return isoUtc;
    return d.toLocaleDateString('ru-RU');
  }

  function humanizeLicenseError(code, fallbackDetail) {
    switch (code) {
      case 'LICENSE_REQUIRED':
        return 'Для построения 3D-модели в Revit требуется активированная лицензия. Расчёт и превью плана доступны бесплатно.';
      case 'LICENSE_INVALID_FORMAT':
        return 'Неверный формат ключа. Проверьте, что строка целиком скопирована и начинается с SC-LIC-.';
      case 'LICENSE_INVALID_SIGNATURE':
        return 'Цифровая подпись ключа не прошла проверку. Убедитесь, что ключ не изменён и выпущен для этой версии.';
      case 'LICENSE_INVALID_HWID':
        return 'Этот ключ выдан для другого компьютера. Отправьте новый код запроса (SC-REQ-...) с этого ПК.';
      case 'LICENSE_INVALID_PRODUCT':
        return 'Ключ предназначен для другого продукта и не подходит для SmartCon Тёплый пол.';
      case 'LICENSE_EXPIRED':
        return 'Срок действия лицензии истёк. Запросите продление в Telegram, отправив код запроса.';
      case 'LICENSE_CLOCK_ROLLBACK':
        return 'Обнаружен откат системных часов более чем на 24 ч или повреждён файл штампа времени. Проверьте дату/время Windows.';
      case 'LICENSE_INTEGRITY_ERROR':
        return 'Повреждён файл модуля расчёта agk_fh_core.dll. Переустановите официальную сборку SmartCon.';
      default:
        return fallbackDetail || 'Не удалось проверить лицензию.';
    }
  }

  function syncLicenseUi() {
    const badge = document.getElementById('btnLicenseBadge');
    const lic = state.license;
    if (badge) {
      if (!lic || !lic.supportsLicensing) {
        badge.style.display = 'none';
      } else {
        badge.style.display = '';
        if (lic.active) {
          badge.className = 'btn lic-badge ok';
          const exp = formatLicenseExpiry(lic.expiresUtc);
          badge.textContent = exp ? `✓ Лицензия до ${exp}` : '✓ Лицензия активна';
        } else {
          badge.className = 'btn lic-badge locked';
          badge.textContent = lic.error === 'LICENSE_EXPIRED' ? '🔒 Истекла' : '🔒 Активировать';
        }
      }
    }
    syncBuildButtonLabel();
  }

  function showLicMsg(text, isOk) {
    const el = document.getElementById('licModalMsg');
    if (!el) return;
    if (!text) {
      el.style.display = 'none';
      return;
    }
    el.style.display = '';
    el.className = 'lic-msg ' + (isOk ? 'ok' : 'err');
    el.textContent = text;
  }

  function renderLicenseModalStatus(overrideCode, overrideDetail) {
    const lic = state.license;
    const badge = document.getElementById('licModalBadge');
    const box = document.getElementById('licStatusBox');
    if (!badge || !box) return;

    const code = overrideCode || (lic && !lic.active ? lic.error : null);
    if (!code && lic && lic.active) {
      badge.textContent = 'Активна';
      badge.className = 'modal-badge ok';
      box.className = 'lic-status-sub ok';
      const exp = formatLicenseExpiry(lic.expiresUtc);
      box.innerHTML = `Активна${lic.customer ? ` для <b>${escapeHtml(lic.customer)}</b>` : ''}` +
        (exp ? ` · до <b>${escapeHtml(exp)}</b> (осталось ${Number(lic.daysLeft) || 0} дн.)` : '');
    } else {
      const effectiveCode = code || 'LICENSE_REQUIRED';
      badge.textContent = effectiveCode === 'LICENSE_EXPIRED' ? 'Истекла' : 'Требуется';
      badge.className = effectiveCode === 'LICENSE_REQUIRED' ? 'modal-badge warn' : 'modal-badge err';
      box.className = effectiveCode === 'LICENSE_REQUIRED' ? 'lic-status-sub' : 'lic-status-sub err';
      box.textContent = humanizeLicenseError(effectiveCode, overrideDetail || lic?.detail);
    }
  }

  let cachedRequestCode = '';

  async function refreshLicenseRequestCode(copyToClipboard) {
    const out = document.getElementById('licRequestOutput');
    const btn = document.getElementById('btnLicCopyRequest');
    try {
      const r = await bridge('licenseRequest');
      const reqCode = r.licenseRequestPayload?.requestCode || '';
      cachedRequestCode = reqCode;
      if (out) out.textContent = reqCode || 'Не удалось получить код запроса';
      if (copyToClipboard && reqCode) {
        try {
          await navigator.clipboard.writeText(reqCode);
        } catch {
          const tmp = document.createElement('textarea');
          tmp.value = reqCode;
          document.body.appendChild(tmp);
          tmp.select();
          document.execCommand('copy');
          document.body.removeChild(tmp);
        }
        if (btn) {
          btn.textContent = '✓ Скопировано';
          setTimeout(() => { btn.textContent = 'Скопировать код'; }, 2200);
        }
        showLicMsg('Код скопирован в буфер — отправьте его в Telegram.', true);
      }
    } catch (err) {
      showLicMsg(err.message || 'Не удалось сформировать код запроса.', false);
    }
  }

  function openLicenseModal(overrideCode, overrideDetail) {
    showLicMsg('', false);
    renderLicenseModalStatus(overrideCode, overrideDetail);
    document.getElementById('licenseModal').style.display = 'flex';
    if (!cachedRequestCode) {
      refreshLicenseRequestCode(false);
    }
  }

  function showResultModal({ title, badge, badgeKind, html, showSpec }) {
    document.getElementById('modalTitle').textContent = title;
    const b = document.getElementById('modalBadge');
    b.textContent = badge;
    b.className = 'modal-badge ' + (badgeKind || 'ok');
    document.getElementById('modalBody').innerHTML = html;
    document.getElementById('modalBtnSpec').style.display = showSpec ? '' : 'none';
    document.getElementById('resultModal').style.display = 'flex';
  }

  function enableResizableColumns(tableEl) {
    if (!tableEl || tableEl.dataset.resizableInit === '1') return;
    tableEl.dataset.resizableInit = '1';
    const ths = Array.from(tableEl.querySelectorAll('thead th'));
    ths.forEach((th) => {
      const handle = document.createElement('span');
      handle.className = 'col-resizer';
      th.appendChild(handle);
      handle.addEventListener('mousedown', (e) => {
        e.preventDefault();
        e.stopPropagation();
        const startX = e.clientX;
        const startW = th.getBoundingClientRect().width;
        handle.classList.add('resizing');
        tableEl.style.tableLayout = 'fixed';
        ths.forEach(h => { if (!h.style.width) h.style.width = Math.round(h.getBoundingClientRect().width) + 'px'; });
        const onMove = (ev) => {
          const nw = Math.max(42, Math.round(startW + (ev.clientX - startX)));
          th.style.width = nw + 'px';
        };
        const onUp = () => {
          handle.classList.remove('resizing');
          window.removeEventListener('mousemove', onMove);
          window.removeEventListener('mouseup', onUp);
        };
        window.addEventListener('mousemove', onMove);
        window.addEventListener('mouseup', onUp);
      });
    });
  }

  function escapeHtml(val) {
    return String(val == null ? '' : val)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function nextFreeCollectorId() {
    const used = new Set((state.settings?.collectors || []).map(c => String(c.collectorId || '').toUpperCase()));
    let n = 1;
    while (used.has('C' + n)) n++;
    return 'C' + n;
  }

  function csvCell(val) {
    let s = String(val == null ? '' : val);
    if (/^[=+\-@\t\r]/.test(s)) s = "'" + s;
    return /[;"\r\n]/.test(s) ? `"${s.replace(/"/g, '""')}"` : s;
  }

  function bridge(action, settings, extra) {
    return new Promise((resolve, reject) => {
      const requestId = 'r' + (seq++);
      pending.set(requestId, { resolve, reject });
      const payload = Object.assign({ requestId, action, settings: settings || null }, extra || null);
      window.chrome.webview.postMessage(JSON.stringify(payload));
    });
  }

  window.chrome.webview.addEventListener('message', (e) => {
    let resp;
    try { resp = typeof e.data === 'string' ? JSON.parse(e.data) : e.data; } catch { return; }
    const p = pending.get(resp.requestId);
    if (!p) return;
    pending.delete(resp.requestId);
    if (resp.licenseStatus) {
      state.license = resp.licenseStatus;
      syncLicenseUi();
    }
    if (resp.ok) {
      p.resolve(resp);
    } else {
      const err = new Error(resp.error || 'Ошибка запроса');
      err.errorCode = resp.errorCode || null;
      err.licenseStatus = resp.licenseStatus || null;
      p.reject(err);
    }
  });

  const viewer = new FloorSvgViewer(document.getElementById('floorSvg'), {
    onAnimationState: (playing) => {
      const btn = document.getElementById('btnAnimate');
      if (btn) btn.textContent = playing ? '■ Стоп' : '▶ Анимация';
    },
    onSelectRoom: (roomId) => {
      state.selectedRoomId = roomId;
      state.selectedCollectorId = null;
      state.selectedExclusion = null;
      if (state.selectedPerimEdge && state.selectedPerimEdge.roomId !== roomId) {
        state.selectedPerimEdge = null;
      }
      renderInspector();
      syncViewer();
    },
    onSelectPerimeterEdge: (roomId, edgeIndex) => {
      state.selectedRoomId = roomId;
      state.selectedCollectorId = null;
      state.selectedExclusion = null;
      state.selectedPerimEdge = { roomId, edgeIndex };
      renderInspector();
      syncViewer();
    },
    onCommitPerimeter: (roomId, edgeIndex, widthMm) => {
      const rs = ensureRoomSetting(roomId);
      if (!Array.isArray(rs.edgePerimeterZones)) rs.edgePerimeterZones = [];
      if (!rs.perimeterZoneMode) rs.perimeterZoneMode = 'AnisotropicSpiral';
      if (rs.perimeterSupplyFirst === undefined || rs.perimeterSupplyFirst === null) rs.perimeterSupplyFirst = true;

      const idx = rs.edgePerimeterZones.findIndex(e => e && e.edgeIndex === edgeIndex);
      if (widthMm == null || widthMm <= 150) {
        if (idx >= 0) rs.edgePerimeterZones.splice(idx, 1);
        if (state.selectedPerimEdge && state.selectedPerimEdge.roomId === roomId && state.selectedPerimEdge.edgeIndex === edgeIndex) {
          state.selectedPerimEdge = null;
        }
      } else {
        const th = state.lastCompute?.thermalResults?.find(t => t.roomId === roomId);
        const effMainPitch = (th && th.selectedPitchMm > 0) ? th.selectedPitchMm : (rs.pitchMm || 250);
        const safeDefPitch = effMainPitch <= 100 ? 50 : Math.min(100, effMainPitch - 50);
        if (idx >= 0) {
          rs.edgePerimeterZones[idx].widthMm = widthMm;
          if (!rs.edgePerimeterZones[idx].pitchMm || rs.edgePerimeterZones[idx].pitchMm >= effMainPitch) {
            rs.edgePerimeterZones[idx].pitchMm = safeDefPitch;
          }
        } else {
          rs.edgePerimeterZones.push({
            edgeIndex,
            widthMm,
            pitchMm: safeDefPitch,
            mode: null,
            outerOffsetMm: null
          });
        }
        state.selectedPerimEdge = { roomId, edgeIndex };
      }
      state.selectedRoomId = roomId;
      state.selectedCollectorId = null;
      state.selectedExclusion = null;
      // Сбрасываем старый полигон ядра для этой комнаты, чтобы до ответа (100 мс) сразу показать локальное 45°-превью.
      if (state.lastCompute && state.lastCompute.perimeterZonesByRoom) {
        delete state.lastCompute.perimeterZonesByRoom[roomId];
      }
      renderInspector();
      syncViewer();
      scheduleCompute(20, { suppressAnim: true });
    },
    onSelectCollector: (colId) => {
      state.selectedCollectorId = colId;
      state.selectedExclusion = null;
      renderCollectors();
      syncViewer();
    },
    onSelectExclusion: (roomId, id) => {
      state.selectedRoomId = roomId;
      state.selectedCollectorId = null;
      state.selectedExclusion = { roomId, id };
      renderInspector();
      syncViewer();
    },
    onCreateExclusion: (roomId, rect) => {
      const rs = ensureRoomSetting(roomId);
      if (!Array.isArray(rs.manualExclusions)) rs.manualExclusions = [];
      const id = 'ex_' + Date.now().toString(36) + '_' + Math.floor(Math.random() * 1000);
      const ex = {
        id,
        label: 'Мебель',
        xMm: rect.xMm,
        yMm: rect.yMm,
        widthMm: rect.widthMm,
        heightMm: rect.heightMm
      };
      rs.manualExclusions.push(ex);
      state.selectedRoomId = roomId;
      state.selectedCollectorId = null;
      state.selectedExclusion = { roomId, id };
      setExclusionMode(false);
      renderInspector();
      syncViewer();
      scheduleCompute(30, { suppressAnim: true, silent: true });
    },
    onUpdateExclusion: (roomId, ex, isLive) => {
      if (!isLive) renderInspector();
      scheduleCompute(isLive ? 55 : 20, { suppressAnim: true, silent: true });
    },
    onTransferExclusion: (oldRoomId, newRoomId, ex) => {
      const oldRs = state.settings?.rooms?.[oldRoomId];
      if (oldRs && Array.isArray(oldRs.manualExclusions)) {
        oldRs.manualExclusions = oldRs.manualExclusions.filter(item => item && item.id !== ex.id);
      }
      const newRs = ensureRoomSetting(newRoomId);
      if (!Array.isArray(newRs.manualExclusions)) newRs.manualExclusions = [];
      if (!newRs.manualExclusions.some(item => item && item.id === ex.id)) {
        newRs.manualExclusions.push(ex);
      }
      state.selectedRoomId = newRoomId;
      state.selectedCollectorId = null;
      state.selectedExclusion = { roomId: newRoomId, id: ex.id };
    },
    onMoveCollector: (colId, snap, isLive) => {
      const col = state.settings.collectors.find(c => c.collectorId === colId);
      if (!col) return;
      col.roomId = snap.roomId;
      col.centerPoint = { x: snap.x, y: snap.y };
      col.forwardDir = snap.forwardDir || null;
      state.selectedCollectorId = colId;
      if (!isLive) {
        renderCollectors();
        syncViewer();
      }
      // Пока тянем коллектор — тихий live-пересчёт без анимации; после отпускания мыши — проигрываем полную анимацию разводки.
      scheduleCompute(isLive ? 55 : 25, { suppressAnim: Boolean(isLive), silent: true });
    },
    onPlaceCollector: (snap) => {
      if (state.movingCollectorId) {
        const col = state.settings.collectors.find(c => c.collectorId === state.movingCollectorId);
        if (col) {
          col.roomId = snap.roomId;
          col.centerPoint = { x: snap.x, y: snap.y };
          col.forwardDir = snap.forwardDir || null;
          state.selectedCollectorId = col.collectorId;
        }
        setPlacingMode(false);
        renderCollectors();
        syncViewer();
        scheduleCompute(20);
        return;
      }
      const cid = nextFreeCollectorId();
      const num = cid.slice(1);
      const defaultCircuits = 12;
      const autoSpan = calcSpanFromCircuits(defaultCircuits, 50, state.settings.pipeOuterDiameterMm);
      state.settings.collectors.push({
        collectorId: cid,
        displayName: 'Коллектор ' + num,
        roomId: snap.roomId,
        centerPoint: { x: snap.x, y: snap.y },
        spanMm: autoSpan,
        portPitchMm: 50,
        maxCircuits: defaultCircuits,
        forwardDir: snap.forwardDir || null,
        supplyTempC: 42,
        returnTempC: 35,
        heatCarrier: 'Water',
        loopValveKv: 1.2,
        manifoldBranchKv: 0
      });
      state.selectedCollectorId = cid;
      setPlacingMode(false);
      renderCollectors();
      syncViewer();
      scheduleCompute(20);
    }
  });

  function setStatus(text, kind) {
    const pill = document.getElementById('statusPill');
    pill.textContent = text;
    pill.className = 'pill ' + (kind || '');
    document.getElementById('footerInfo').textContent = text;
  }

  function setPlacingMode(on, moveColId) {
    state.placingCollector = !!on;
    if (state.placingCollector && state.addingExclusion) {
      state.addingExclusion = false;
      const exBtn = document.getElementById('btnAddExclusion');
      if (exBtn) exBtn.classList.remove('active');
    }
    state.movingCollectorId = on ? (moveColId || null) : null;
    const movingCol = state.movingCollectorId
      ? (state.settings?.collectors || []).find(c => c.collectorId === state.movingCollectorId)
      : null;
    viewer.setPlacingMode(on, movingCol ? (movingCol.spanMm || 1400) : 1400);
    document.getElementById('btnAddCollector').classList.toggle('active-mode', on && !state.movingCollectorId);
    const hint = document.getElementById('canvasHint');
    hint.classList.toggle('active-hint', !!on);
    if (on) {
      hint.textContent = state.movingCollectorId
        ? `Кликните на любую стену или внутри помещения, чтобы перенести коллектор ${state.movingCollectorId} (Esc — отмена)`
        : 'Кликните на любую стену или внутри помещения, чтобы поставить коллектор (Esc — отмена)';
    } else if (!state.addingExclusion) {
      hint.textContent = 'Перетащите C1/C2 или зону без ТП мышью · Клик по комнате — свойства · Колесо — зум';
    }
  }

  function setExclusionMode(on) {
    state.addingExclusion = !!on;
    if (state.addingExclusion && state.placingCollector) {
      setPlacingMode(false);
    }
    viewer.setExclusionMode(state.addingExclusion);
    const btn = document.getElementById('btnAddExclusion');
    if (btn) btn.classList.toggle('active', state.addingExclusion);
    const hint = document.getElementById('canvasHint');
    hint.classList.toggle('active-hint', state.addingExclusion);
    if (state.addingExclusion) {
      hint.textContent = 'Протяните прямоугольник в помещении (или кликните для зоны 1200×600 мм) · Esc — отмена';
    } else if (!state.placingCollector) {
      hint.textContent = 'Перетащите C1/C2 или зону без ТП мышью · Клик по комнате — свойства · Колесо — зум';
    }
  }

  function applyInit(payload) {
    state.settings = payload.settings;
    if (state.settings && state.settings.pie && window.FloorPieEditor) {
      window.FloorPieEditor.ensurePieDefaults(state.settings.pie);
    }
    state.rooms = payload.rooms || [];
    state.doors = payload.doors || [];
    state.coveringPresets = payload.coveringPresets || [];
    state.pipeTypeInfos = payload.pipeTypeInfos || [];
    state.systemTypeInfos = payload.systemTypeInfos || [];
    state.suggestedSupplySystemName = payload.suggestedSupplySystemName || null;
    state.suggestedReturnSystemName = payload.suggestedReturnSystemName || null;
    state.lastRevitSpec = payload.lastRevitSpec || null;
    state.license = payload.licenseStatus || null;
    // Если проект ранее сохранялся со старым дефолтным именем "ADSK_Полиэтилен сшитый", которого нет в проекте — переводим на Авто (SmartCon_ТП_PEX).
    if (state.settings && state.settings.pipeTypeName && !state.pipeTypeInfos.some(p => p.name.toLowerCase() === state.settings.pipeTypeName.toLowerCase())) {
      if (state.settings.pipeTypeName === 'ADSK_Полиэтилен сшитый') {
        state.settings.pipeTypeName = '';
      }
    }
    if (state.settings && state.settings.pipingSystemTypeName && !state.systemTypeInfos.some(s => s.name.toLowerCase() === state.settings.pipingSystemTypeName.toLowerCase())) {
      if (state.settings.pipingSystemTypeName === 'ADSK_Отопление_Т11') {
        state.settings.pipingSystemTypeName = '';
      }
    }
    // Пересчитываем ширину створа каждого коллектора строго от числа контуров (убираем легаси-значения вроде 700 мм).
    if (state.settings && Array.isArray(state.settings.collectors)) {
      state.settings.collectors.forEach(c => {
        c.spanMm = calcSpanFromCircuits(c.maxCircuits || 12, c.portPitchMm || 50, state.settings.pipeOuterDiameterMm);
      });
    }
    if (!state.selectedRoomId && state.rooms.length > 0) state.selectedRoomId = state.rooms[0].roomId;
    if (!state.selectedCollectorId && state.settings.collectors.length > 0) state.selectedCollectorId = state.settings.collectors[0].collectorId;

    document.getElementById('spatialBadge').textContent = payload.spatialKind === 'Space' ? 'Space' : 'Room';
    document.getElementById('footerDoc').textContent = payload.documentTitle || '';
    document.documentElement.setAttribute('data-theme', payload.isDarkTheme ? 'dark' : 'light');

    syncGlobalInputs();
    renderPipingSettings();
    renderCollectors();
    renderPieEditor();
    renderInspector();
    renderSpec();
    syncLicenseUi();
    syncViewer();
    viewer.fitView();
    if (!state.settings.collectors || state.settings.collectors.length === 0) {
      setStatus('Укажите точку коллектора на плане', 'warn');
      setPlacingMode(true, null);
    } else {
      setPlacingMode(false);
      scheduleCompute(10);
    }
  }

  function syncGlobalInputs() {
    const s = state.settings;
    if (!s) return;
    document.getElementById('selPipeDia').value = String(Math.round(s.pipeOuterDiameterMm));
    document.getElementById('inpMaxLoop').value = String(Math.round((s.maxLoopLengthMm || 100000) / 1000));
    document.getElementById('selThermalMethod').value = s.thermalMethod || 'ValtecAnalytical';
    document.getElementById('inpElevShift').value = String(Math.round(s.elevationShiftMm || 100));
    document.getElementById('chkLimitDp').checked = s.limitLoopByPressureDrop !== false;
    document.getElementById('inpMaxDp').value = String(Math.round(s.maxLoopPressureDropKpa || 20));
    document.getElementById('inpMaxDp').disabled = s.limitLoopByPressureDrop === false;
    document.getElementById('chkWallPenetration').checked = s.allowWallPenetrationFallback !== false;

    document.querySelectorAll('#routingModeSwitch button').forEach(b => {
      b.classList.toggle('active', b.dataset.mode === s.routingMode);
    });
    document.getElementById('thermalMethodCaption').textContent =
      s.thermalMethod === 'ValtecCoefficients'
        ? 'Valtec 6.2 / EN 1264-2 Type A (метод поправочных коэффициентов).'
        : 'Valtec 6.3 (аналитический послойный метод с учётом потерь вниз и температуры поверхности пола).';
    updatePipingTransitElevCaption();
  }

  function populatePipeTypeSelect(selEl, selectedName) {
    if (!selEl) return;
    const infos = state.pipeTypeInfos || [];
    const dia = Math.round(state.settings?.pipeOuterDiameterMm || 16);
    const autoLabel = 'Авто — SmartCon_ТП_PEX (рекомендуется)';
    let html = `<option value="">${escapeHtml(autoLabel)}</option>`;
    for (const info of infos) {
      if (info.isSmartConManaged) continue;
      const avail = info.availableDiametersMm || [];
      const badge = info.hasCompatibleElbow && avail.includes(dia)
        ? '✓'
        : '⚠';
      html += `<option value="${escapeHtml(info.name)}">${badge} ${escapeHtml(info.name)}</option>`;
    }
    if (selectedName && !infos.some(i => i.name.toLowerCase() === selectedName.toLowerCase()) &&
        selectedName.toLowerCase() !== 'smartcon_тп_pex') {
      html += `<option value="${escapeHtml(selectedName)}">⚠ ${escapeHtml(selectedName)} (нет в проекте)</option>`;
    }
    selEl.innerHTML = html;
    selEl.value = (selectedName && selectedName.toLowerCase() !== 'smartcon_тп_pex') ? selectedName : '';
  }

  function populateSystemTypeSelect(selEl, selectedName, kind) {
    if (!selEl) return;
    const infos = state.systemTypeInfos || [];
    const targetCls = kind === 'return' ? 'ReturnHydronic' : 'SupplyHydronic';
    const suggested = kind === 'return' ? state.suggestedReturnSystemName : state.suggestedSupplySystemName;
    const autoLabel = suggested
      ? `Авто (${suggested})`
      : (kind === 'return' ? 'Авто (создать SmartCon_ТП_Обратка)' : 'Авто (создать SmartCon_ТП_Подача)');

    let html = `<option value="">${escapeHtml(autoLabel)}</option>`;
    if (kind === 'return') {
      html += `<option value="__SAME__">Единая система с подачей</option>`;
    }

    const matching = infos.filter(s => s.classification === targetCls);
    const others = infos.filter(s => s.classification !== targetCls);

    if (matching.length > 0) {
      html += `<optgroup label="${kind === 'return' ? 'Обратка (ReturnHydronic)' : 'Подача (SupplyHydronic)'}">` +
        matching.map(s => `<option value="${escapeHtml(s.name)}">${escapeHtml(s.name)}</option>`).join('') +
        `</optgroup>`;
    }
    if (others.length > 0) {
      html += `<optgroup label="Прочие системы проекта">` +
        others.map(s => `<option value="${escapeHtml(s.name)}">${escapeHtml(s.name)}</option>`).join('') +
        `</optgroup>`;
    }
    if (selectedName && selectedName !== '__SAME__' && !infos.some(s => s.name.toLowerCase() === selectedName.toLowerCase())) {
      html += `<option value="${escapeHtml(selectedName)}">⚠ ${escapeHtml(selectedName)} (нет в проекте)</option>`;
    }
    selEl.innerHTML = html;
    selEl.value = selectedName || '';
  }

  function renderPipeTypeHint(hintEl, selectedName, onSwitchAuto) {
    if (!hintEl) return;
    const dia = Math.round(state.settings?.pipeOuterDiameterMm || 16);
    if (!selectedName || selectedName.toLowerCase() === 'smartcon_тп_pex') {
      hintEl.className = 'piping-hint ok';
      hintEl.innerHTML =
        `<b>✓ Выделенный тип SmartCon_ТП_PEX</b> — плагин автоматически создаст (или обновит) собственный тип трубы с сегментом <b>Ø16×2.2 / Ø17×2.0 / Ø20×2.8</b> и встроенным отводом ADSK, не затрагивая настройки остальных типов проекта.`;
      return;
    }

    const info = (state.pipeTypeInfos || []).find(p => p.name.toLowerCase() === selectedName.toLowerCase());
    if (!info) {
      hintEl.className = 'piping-hint warn';
      hintEl.innerHTML =
        `<b>⚠ Тип «${escapeHtml(selectedName)}» не найден в проекте</b> — при построении будет использован выделенный <b>SmartCon_ТП_PEX</b>.`;
      return;
    }

    const issues = [];
    if (!info.hasCompatibleElbow) {
      issues.push('на позиции 0 в правилах трассировки нет встроенного отвода «ADSK_Пресс-фитинг ПЭ_Поворот без фиксатора» (возможны сбои отводов или нулевое ADSK_Количество)');
    }
    const avail = info.availableDiametersMm || [];
    if (!avail.includes(dia)) {
      issues.push(`в сегментах отсутствует выбранный диаметр Ø${dia} мм`);
    }

    if (issues.length === 0) {
      hintEl.className = 'piping-hint ok';
      hintEl.innerHTML = `<b>✓ Тип «${escapeHtml(info.name)}» совместим</b> — встроенный отвод и диаметр Ø${dia} мм найдены.`;
      return;
    }

    hintEl.className = 'piping-hint warn';
    hintEl.innerHTML =
      `<b>⚠ Внимание к типу «${escapeHtml(info.name)}»:</b> ${escapeHtml(issues.join('; '))}. Правила пользовательского типа не перезаписываются.` +
      `<div class="piping-hint-actions"><button type="button" class="btn sm primary" data-switch-auto="1">Переключить на SmartCon_ТП_PEX</button></div>`;
    const swBtn = hintEl.querySelector('[data-switch-auto]');
    if (swBtn && onSwitchAuto) swBtn.onclick = onSwitchAuto;
  }

  function updatePipingTransitElevCaption() {
    const elVal = document.getElementById('pipingTransitElevVal');
    if (!elVal || !state.settings) return;
    const topMm = parseNumOr(state.settings.elevationOffsetMm, 50);
    const shiftMm = parseNumOr(state.settings.elevationShiftMm, 100);
    if (state.settings.routingMode === 'SingleLayerCutout') {
      elVal.textContent = `${topMm} мм (1 слой, на отметке контура)`;
    } else {
      const trMm = Math.round(topMm - shiftMm);
      elVal.textContent = `${trMm >= 0 ? '+' : '−'}${Math.abs(trMm)} мм от уровня (ΔZ = ${Math.round(shiftMm)} мм)`;
    }
  }

  function renderPipingSettings() {
    const s = state.settings;
    if (!s) return;
    const selPipe = document.getElementById('selRevitPipeType');
    const selSup = document.getElementById('selRevitSupplySystem');
    const selRet = document.getElementById('selRevitReturnSystem');
    const inpElev = document.getElementById('inpRevitElevOffset');
    const hintEl = document.getElementById('pipingPipeTypeHint');
    const dot = document.getElementById('pipingTabDot');
    const pill = document.getElementById('pipingStatusPill');

    populatePipeTypeSelect(selPipe, s.pipeTypeName || '');
    populateSystemTypeSelect(selSup, s.pipingSystemTypeName || '', 'supply');
    populateSystemTypeSelect(selRet, s.returnPipingSystemTypeName || '', 'return');
    if (inpElev) inpElev.value = String(parseNumOr(s.elevationOffsetMm, 50));

    renderPipeTypeHint(hintEl, s.pipeTypeName || '', () => {
      s.pipeTypeName = '';
      s.revitPipingConfigured = true;
      renderPipingSettings();
    });
    updatePipingTransitElevCaption();

    if (dot) dot.style.display = s.revitPipingConfigured ? 'none' : '';
    if (pill) {
      if (s.revitPipingConfigured) {
        pill.textContent = 'Настроено';
        pill.className = 'pill ok';
      } else {
        pill.textContent = 'Проверьте перед построением';
        pill.className = 'pill warn';
      }
    }
  }

  function openPipingConfirmModal() {
    const s = state.settings;
    if (!s) return;
    const selPipe = document.getElementById('modalPipeType');
    const selSup = document.getElementById('modalSupplySystem');
    const selRet = document.getElementById('modalReturnSystem');
    const inpElev = document.getElementById('modalElevOffset');
    const warnEl = document.getElementById('modalPipeTypeWarn');

    populatePipeTypeSelect(selPipe, s.pipeTypeName || '');
    populateSystemTypeSelect(selSup, s.pipingSystemTypeName || '', 'supply');
    populateSystemTypeSelect(selRet, s.returnPipingSystemTypeName || '', 'return');
    if (inpElev) inpElev.value = String(parseNumOr(s.elevationOffsetMm, 50));

    const syncModalHint = () => {
      renderPipeTypeHint(warnEl, selPipe ? selPipe.value : '', () => {
        if (selPipe) selPipe.value = '';
        syncModalHint();
      });
    };
    if (selPipe) selPipe.onchange = syncModalHint;
    syncModalHint();

    document.getElementById('pipingConfirmModal').style.display = 'flex';
  }

  function scheduleCompute(delayMs, opts) {
    if (state.computeTimer) clearTimeout(state.computeTimer);
    // Привязываем suppressAnim/silent к конкретному запланированному запуску, чтобы более ранний ответ
    // не обнулил флаг у следующего live-запроса (устраняет случайный перезапуск анимации при ресайзе/драге).
    const runOpts = {
      suppressAnim: Boolean(opts && opts.suppressAnim) || Boolean(state.suppressNextAutoAnim),
      silent: Boolean(opts && opts.silent)
    };
    state.suppressNextAutoAnim = false;
    state.computeTimer = setTimeout(() => runCompute(runOpts), delayMs == null ? 180 : delayMs);
  }

  function applyComputeResult(c, opts) {
    state.lastCompute = c;
    if (c.revitSpec) state.lastRevitSpec = c.revitSpec;
    if (Array.isArray(c.pipeTypeInfos)) state.pipeTypeInfos = c.pipeTypeInfos;
    if (Array.isArray(c.systemTypeInfos)) state.systemTypeInfos = c.systemTypeInfos;
    if (c.suggestedSupplySystemName !== undefined && c.suggestedSupplySystemName !== null) {
      state.suggestedSupplySystemName = c.suggestedSupplySystemName;
    }
    if (c.suggestedReturnSystemName !== undefined && c.suggestedReturnSystemName !== null) {
      state.suggestedReturnSystemName = c.suggestedReturnSystemName;
    }
    if (c.licenseStatus) {
      state.license = c.licenseStatus;
      syncLicenseUi();
    }

    const licenseLocked = Boolean(c.licenseErrorCode && c.licenseErrorCode.startsWith('LICENSE_'));
    const kind = c.coreSuccess ? (c.isFullyRigid || licenseLocked ? 'ok' : 'warn') : 'err';
    const label = c.coreSuccess
      ? (licenseLocked
          ? `${c.calcTimeMs.toFixed(0)} мс · превью готово (построение по лицензии)`
          : `${c.calcTimeMs.toFixed(0)} мс · ${c.hydraulics.length} конт.${c.isFullyRigid ? ' · жёсткая сборка' : ''}`)
      : `Замечания (${c.calcTimeMs.toFixed(0)} мс)`;
    setStatus(c.statusMessage || label, kind);

    renderDiagnostics();
    renderCollectors();
    renderInspector();
    renderRoomsTable();
    renderHydraulicsTable();
    renderSpec();
    syncLicenseUi();
    syncViewer();

    const wantAutoAnim = !(opts && opts.suppressAnim) && !viewer._draggingExclusion && !viewer._draggingCollectorId;
    if (wantAutoAnim && c.circuits && c.circuits.length > 0 && document.getElementById('pane-plan').classList.contains('active')) {
      viewer.playBuildAnimation();
    }
  }

  let busyTimerId = null;
  let busyStartTs = 0;

  function setBusyIndicator(on, text) {
    const banner = document.getElementById('computeBanner');
    const svg = document.getElementById('floorSvg');
    if (busyTimerId) { clearInterval(busyTimerId); busyTimerId = null; }
    if (on) {
      busyStartTs = performance.now();
      document.getElementById('computeBannerText').textContent = text || 'Расчёт раскладки тёплого пола…';
      document.getElementById('computeBannerTimer').textContent = '0.0 с';
      banner.style.display = '';
      svg.classList.add('computing');
      busyTimerId = setInterval(() => {
        const sec = (performance.now() - busyStartTs) / 1000;
        document.getElementById('computeBannerTimer').textContent = sec.toFixed(1) + ' с';
      }, 100);
    } else {
      banner.style.display = 'none';
      svg.classList.remove('computing');
    }
  }

  async function runCompute(opts) {
    if (!state.settings || state.rooms.length === 0) return;
    if (!state.settings.collectors || state.settings.collectors.length === 0) {
      setStatus('Укажите точку коллектора на плане', 'warn');
      setPlacingMode(true, null);
      return;
    }
    const mySeq = ++computeSeq;
    const isSilent = Boolean(opts && opts.silent);
    const suppressAnim = Boolean(opts && opts.suppressAnim);
    if (!isSilent) {
      setStatus('Расчёт…', '');
      setBusyIndicator(true, 'Расчёт раскладки тёплого пола…');
    }
    try {
      const resp = await bridge('compute', state.settings);
      if (mySeq !== computeSeq) return; // Отбрасываем устаревший ответ.
      setBusyIndicator(false);
      applyComputeResult(resp.computePayload, { suppressAnim });
    } catch (err) {
      if (mySeq !== computeSeq) return;
      setBusyIndicator(false);
      if (err && err.message === 'CANCELLED') return;
      setStatus('Ошибка: ' + err.message, 'err');
    }
  }

  function buildIssueHighlights() {
    const roomIds = new Set();
    const points = [];
    const diags = state.lastCompute?.diagnostics || [];
    for (const d of diags) {
      if (!d || d.severity !== 'Error') continue;
      const code = String(d.code || '');
      const raw = String(d.message || '');
      if (code === 'CORRIDOR_HEAT_DISCONNECTED' || code === 'FLOOR_BEND_NO_ROOM' || code === 'CORRIDOR_HEAT_INSUFFICIENT') {
        const matches = raw.match(/R_\d+_\d+/g) || [];
        for (const rid of matches) roomIds.add(rid);
      }
      if (d.location && Number.isFinite(d.location.x) && Number.isFinite(d.location.y)) {
        points.push({ x: d.location.x, y: d.location.y, code });
      }
    }
    return { roomIds: Array.from(roomIds), points };
  }

  function syncViewer() {
    const thMap = {};
    if (state.lastCompute && state.lastCompute.thermalResults) {
      for (const t of state.lastCompute.thermalResults) thMap[t.roomId] = t;
    }
    viewer.setData({
      rooms: state.rooms,
      doors: state.doors,
      collectors: state.settings ? state.settings.collectors : [],
      circuits: state.lastCompute ? state.lastCompute.circuits : [],
      penetrations: state.lastCompute ? state.lastCompute.wallPenetrations : [],
      issueHighlights: buildIssueHighlights(),
      thermalByRoom: thMap,
      roomSettings: state.settings ? state.settings.rooms : {},
      perimeterZonesByRoom: state.lastCompute ? (state.lastCompute.perimeterZonesByRoom || {}) : {},
      selectedRoomId: state.selectedRoomId,
      selectedCollectorId: state.selectedCollectorId,
      selectedExclusion: state.selectedExclusion,
      selectedPerimEdge: state.selectedPerimEdge,
      options: {
        transits: document.getElementById('chkTransits').checked,
        loops: document.getElementById('chkLoops').checked,
        labels: document.getElementById('chkLabels').checked,
        thermalMap: document.getElementById('chkThermalMap').checked
      }
    });
  }

  function renderCollectors() {
    const list = document.getElementById('collectorsList');
    const cols = state.settings ? state.settings.collectors : [];
    document.getElementById('collectorsCount').textContent = String(cols.length);
    list.innerHTML = '';

    cols.forEach((col, idx) => {
      const colRoom = state.rooms.find(r => r.roomId === col.roomId);
      const colRoomLabel = colRoom ? colRoom.name : col.roomId;
      const cap = col.maxCircuits || 12;
      const factCircuits = (state.lastCompute?.hydraulics || []).filter(h => String(h.collectorId || '').toUpperCase() === String(col.collectorId || '').toUpperCase()).length;
      const overStd = cap > 12 || factCircuits > 12;
      const card = document.createElement('div');
      card.className = 'collector-card' + (col.collectorId === state.selectedCollectorId ? ' active' : '');
      card.innerHTML = `
        <div class="c-head">
          <span>${escapeHtml(col.collectorId)} · ${escapeHtml(colRoomLabel)}</span>
          <span class="row-gap">
            <button class="btn sm" data-move="${escapeHtml(col.collectorId)}" title="Переместить коллектор кликом на плане">Перенести</button>
            <button class="btn sm danger" data-del="${idx}" title="Удалить коллектор">✕</button>
          </span>
        </div>
        <div class="grid2">
          <label class="field"><span>t₁ под, °C</span><input type="number" step="1" min="-10" max="70" value="${parseNumOr(col.supplyTempC, 42)}" data-f="supplyTempC"></label>
          <label class="field"><span>t₂ обр, °C</span><input type="number" step="1" min="-15" max="65" value="${parseNumOr(col.returnTempC, 35)}" data-f="returnTempC"></label>
          <label class="field"><span>Kv клапана</span><input type="number" step="0.1" min="0.2" max="5" value="${parseNumOr(col.loopValveKv, 1.2)}" data-f="loopValveKv"></label>
          <label class="field"><span>Макс. контуров</span><input type="number" step="1" min="2" max="24" value="${cap}" data-f="maxCircuits"></label>
        </div>
        <label class="field" style="margin-top:5px;"><span>Теплоноситель</span>
          <select data-f="heatCarrier">
            ${HEAT_CARRIERS.map(hc => `<option value="${hc.id}" ${(col.heatCarrier || 'Water') === hc.id ? 'selected' : ''}>${escapeHtml(hc.label)}</option>`).join('')}
          </select>
        </label>
        <div class="col-note ${overStd ? 'warn' : ''}">${col.linkedElementId ? '<span class="status-ok">🔗 Привязан к Revit</span> · ' : ''}${factCircuits > 0 ? `Занято ${factCircuits} из ${cap} конт.` : `До ${cap} конт.`}${overStd ? ' · лучше добавить 2-й коллектор' : ''}</div>`;
      card.addEventListener('click', (e) => {
        if (e.target.tagName === 'INPUT' || e.target.tagName === 'BUTTON' || e.target.tagName === 'SELECT') return;
        state.selectedCollectorId = col.collectorId;
        renderCollectors();
        syncViewer();
      });
      card.querySelectorAll('select[data-f="heatCarrier"]').forEach(sel => {
        sel.addEventListener('change', () => {
          col.heatCarrier = sel.value || 'Water';
          scheduleCompute(60, { suppressAnim: true });
        });
      });
      card.querySelectorAll('input').forEach(inp => {
        inp.addEventListener('change', () => {
          const defVal = inp.dataset.f === 'supplyTempC' ? 42 : inp.dataset.f === 'returnTempC' ? 35 : inp.dataset.f === 'loopValveKv' ? 1.2 : 12;
          const val = parseNumOr(inp.value, defVal);
          col[inp.dataset.f] = inp.dataset.f === 'maxCircuits' ? Math.max(2, Math.round(val) || 12) : val;
          if (inp.dataset.f === 'maxCircuits') {
            col.spanMm = calcSpanFromCircuits(col.maxCircuits, col.portPitchMm || 50, state.settings.pipeOuterDiameterMm);
            if (col.centerPoint) {
              const snap = viewer.snapCollectorPoint(col.centerPoint.x, col.centerPoint.y, col.spanMm);
              if (snap && snap.onWall && snap.roomId === col.roomId) {
                col.centerPoint = { x: snap.x, y: snap.y };
                col.forwardDir = snap.forwardDir || col.forwardDir;
              }
            }
            renderCollectors();
            syncViewer();
          }
          scheduleCompute();
        });
      });
      const moveBtn = card.querySelector('[data-move]');
      if (moveBtn) {
        moveBtn.addEventListener('click', (e) => {
          e.stopPropagation();
          setPlacingMode(true, col.collectorId);
        });
      }
      const delBtn = card.querySelector('[data-del]');
      if (delBtn) {
        delBtn.addEventListener('click', (e) => {
          e.stopPropagation();
          const removedId = String(col.collectorId || '').toUpperCase();
          state.settings.collectors.splice(idx, 1);
          Object.values(state.settings.rooms || {}).forEach(rs => {
            if (rs && String(rs.collectorId || '').toUpperCase() === removedId) rs.collectorId = null;
          });
          state.selectedCollectorId = state.settings.collectors[0]?.collectorId || null;
          renderCollectors();
          renderInspector();
          renderRoomsTable();
          if (state.settings.collectors.length === 0) {
            state.lastCompute = null;
            renderDiagnostics();
            syncViewer();
            setStatus('Укажите точку коллектора на плане', 'warn');
            setPlacingMode(true, null);
          } else {
            scheduleCompute();
          }
        });
      }
      list.appendChild(card);
    });
  }

  /** Справочник категорий пребывания помещений по СП 60.13330.2020 (п. 14.18) и ГОСТ 30494-2011 (табл. 1). */
  const OCCUPANCY_META = {
    Permanent: { short: 'Пост.', label: 'Постоянное пребывание (СП 60: t_п.ср ≤ 29 °C, ось ≤ 35 °C)', cls: 'occ-perm', q: 80, tAir: 20, tFloor: 29, heated: true },
    Temporary: { short: 'Врем.', label: 'Временное пребывание (СП 60: t_п.ср ≤ 31 °C, ось ≤ 35 °C)', cls: 'occ-temp', q: 60, tAir: 20, tFloor: 31, heated: true },
    TemporaryWet: { short: 'Влажн.', label: 'Временное влажное (СП 60: t_п.ср ≤ 31 °C, ось ≤ 35 °C; ГОСТ: t_в = 24 °C)', cls: 'occ-wet', q: 100, tAir: 24, tFloor: 31, heated: true },
    TemporaryEntry: { short: 'Вход', label: 'Временное входная зона / тамбур (СП 60: t_п.ср ≤ 31 °C; ГОСТ: t_в = 18 °C)', cls: 'occ-entry', q: 100, tAir: 18, tFloor: 31, heated: true },
    Technical: { short: 'Техн.', label: 'Техническое / котельная (обычно греется коллектором и транзитами)', cls: 'occ-tech', q: 0, tAir: 18, tFloor: 31, heated: false }
  };

  /** Определяет категорию помещения по его названию (зеркально FhRoomProfileClassifier в C#). */
  function classifyRoomName(name) {
    const n = String(name || '').toLowerCase();
    if (!n) return 'Permanent';
    if (/(котельн|топочн|бойлерн|теплопункт|щитов|венткам|boiler|utility|mech)/.test(n)) return 'Technical';
    if (/(санузел|ванн|душев|с\/у|с\.у|туалет|постироч|баня|саун|bathroom|bath|shower|toilet|laundry)/.test(n)
        || /(^|[^a-z])wc([^a-z]|$)/.test(n)) return 'TemporaryWet';
    if (/(тамбур|вестибюл|vestibule|mudroom|airlock)/.test(n)) return 'TemporaryEntry';
    if (/(коридор|холл|прихож|гардероб|кладов|лестниц|corridor|hall|foyer|closet|pantry|stair)/.test(n)) return 'Temporary';
    return 'Permanent';
  }

  function resolveRoomOccupancy(room, rs) {
    if (rs && rs.occupancyKind && OCCUPANCY_META[rs.occupancyKind]) return rs.occupancyKind;
    return classifyRoomName(room ? room.name : '');
  }

  function ensureRoomSetting(roomId) {
    if (!state.settings.rooms[roomId]) {
      const room = state.rooms.find(r => r.roomId === roomId);
      const kind = classifyRoomName(room ? room.name : '');
      const meta = OCCUPANCY_META[kind] || OCCUPANCY_META.Permanent;
      state.settings.rooms[roomId] = {
        occupancyKind: kind,
        isHeated: meta.heated, heatByTransitsInSingleLayer: false,
        continueFromParentCircuit: false, continueFromRoomId: null,
        heatLossMode: 'SpecificWPerM2', heatLossValue: meta.q, indoorTempC: meta.tAir,
        coveringPresetId: 'ceramic_tile', customCoveringResistance: null,
        maxSurfaceTempC: meta.tFloor, pitchMm: 250, autoPitch: true, forcedCircuitCount: null, collectorId: null,
        manualExclusions: [],
        perimeterZoneMode: 'AnisotropicSpiral',
        perimeterSupplyFirst: true,
        edgePerimeterZones: []
      };
    }
    const existing = state.settings.rooms[roomId];
    if (!existing.perimeterZoneMode) existing.perimeterZoneMode = 'AnisotropicSpiral';
    if (existing.perimeterSupplyFirst === undefined || existing.perimeterSupplyFirst === null) existing.perimeterSupplyFirst = true;
    if (!Array.isArray(existing.edgePerimeterZones)) existing.edgePerimeterZones = [];
    return existing;
  }

  function getAdjacentRooms(roomId) {
    const ids = new Set();
    for (const d of state.doors || []) {
      if (d.roomA === roomId && d.roomB) ids.add(d.roomB);
      else if (d.roomB === roomId && d.roomA) ids.add(d.roomA);
    }
    return Array.from(ids)
      .map(id => state.rooms.find(r => r.roomId === id))
      .filter(Boolean);
  }

  function renderInspector() {
    const box = document.getElementById('roomInspector');
    const room = state.rooms.find(r => r.roomId === state.selectedRoomId);
    if (!room) {
      box.innerHTML = '<h3>Выбранное помещение</h3><div class="muted">Кликните по помещению на плане</div>';
      return;
    }
    const rs = ensureRoomSetting(room.roomId);
    const th = state.lastCompute?.thermalResults?.find(t => t.roomId === room.roomId) || null;
    const thHeated = rs.isHeated && th && th.isHeated !== false ? th : null;
    const thTransitOnly = !rs.isHeated && th && (th.transitHeatGainUpWatts > 0.5 || th.transitPipeLengthInRoomM > 0.1) ? th : null;
    const covOpts = state.coveringPresets.map(p =>
      `<option value="${escapeHtml(p.id)}" ${p.id === rs.coveringPresetId ? 'selected' : ''}>${escapeHtml(p.name)} (${Number(p.thermalResistance).toFixed(3)})</option>`).join('');
    const colOpts = `<option value="" ${!rs.collectorId ? 'selected' : ''}>Авто</option>` +
      state.settings.collectors.map(c => `<option value="${escapeHtml(c.collectorId)}" ${rs.collectorId === c.collectorId ? 'selected' : ''}>${escapeHtml(c.collectorId)}</option>`).join('');

    const adjRooms = getAdjacentRooms(room.roomId);
    const adjOpts = `<option value="" ${!rs.continueFromRoomId ? 'selected' : ''}>Авто (по дереву коллектора)</option>` +
      adjRooms.map(ar => `<option value="${escapeHtml(ar.roomId)}" ${rs.continueFromRoomId === ar.roomId ? 'selected' : ''}>${escapeHtml(ar.name)}</option>`).join('');

    const occKey = resolveRoomOccupancy(room, rs);
    const occMeta = OCCUPANCY_META[occKey] || OCCUPANCY_META.Permanent;
    const occOpts = Object.keys(OCCUPANCY_META).map(k =>
      `<option value="${k}" ${k === occKey ? 'selected' : ''}>${escapeHtml(OCCUPANCY_META[k].short)} — ${escapeHtml(OCCUPANCY_META[k].label.split(' (')[0])}</option>`).join('');
    const autoPitchEff = thHeated && thHeated.selectedPitchMm > 0 ? Math.round(thHeated.selectedPitchMm) : Math.round(rs.pitchMm || 250);
    const pitchOpts = `<option value="auto" ${rs.autoPitch ? 'selected' : ''}>Авто (${autoPitchEff} мм)</option>` +
      [100, 150, 200, 250, 300].map(p => `<option value="${p}" ${!rs.autoPitch && Math.round(rs.pitchMm) === p ? 'selected' : ''}>${p}</option>`).join('');

    const exclList = Array.isArray(rs.manualExclusions) ? rs.manualExclusions : [];
    const selExcl = state.selectedExclusion && state.selectedExclusion.roomId === room.roomId
      ? exclList.find(x => x.id === state.selectedExclusion.id) || null
      : null;
    const exclCardHtml = selExcl ? `
      <div class="excl-card">
        <div class="excl-head">
          <span>Зона без ТП (${((selExcl.widthMm * selExcl.heightMm) / 1000000).toFixed(2)} м²)</span>
          <button class="btn sm danger" id="btnDelSelectedExcl" title="Удалить зону (Del)">Удалить</button>
        </div>
        <div class="excl-chips">
          ${EXCLUSION_PRESETS.map(p => `<button type="button" class="excl-chip ${selExcl.label === p ? 'active' : ''}" data-excl-preset="${escapeHtml(p)}">${escapeHtml(p)}</button>`).join('')}
        </div>
        <label class="field" style="margin-bottom:6px;"><span>Подпись</span><input id="inpExclLabel" type="text" value="${escapeHtml(selExcl.label || '')}"></label>
        <div class="grid2">
          <label class="field"><span>Ширина X, мм</span><input id="inpExclW" type="number" step="50" min="250" max="15000" value="${Math.round(selExcl.widthMm)}"></label>
          <label class="field"><span>Глубина Y, мм</span><input id="inpExclH" type="number" step="50" min="250" max="15000" value="${Math.round(selExcl.heightMm)}"></label>
        </div>
      </div>` : '';
    const exclListHtml = exclList.length > 0 ? `
      <div style="margin-top:8px; padding-top:6px; border-top:1px solid var(--border);">
        <div class="section-head"><span style="font-size:11.5px;font-weight:600;">Зоны без ТП (${exclList.length})</span><button class="btn sm" id="btnAddExclInRoom">+ Добавить</button></div>
        <div class="excl-list">
          ${exclList.map(ex => {
            const act = selExcl && selExcl.id === ex.id ? ' active' : '';
            const aM2 = ((ex.widthMm * ex.heightMm) / 1000000).toFixed(1);
            return `<div class="excl-item${act}" data-sel-excl="${escapeHtml(ex.id)}">
              <span><b>${escapeHtml(ex.label || 'Без ТП')}</b> <span class="excl-item-meta">${Math.round(ex.widthMm)}×${Math.round(ex.heightMm)} · ${aM2} м²</span></span>
              <button class="btn sm danger" data-del-excl="${escapeHtml(ex.id)}" title="Удалить">✕</button>
            </div>`;
          }).join('')}
        </div>
      </div>` : '';

    // Контекстная карточка рантовой (краевой) зоны EN 1264-3 — показывается только для отапливаемых помещений.
    const perimList = Array.isArray(rs.edgePerimeterZones) ? rs.edgePerimeterZones.filter(e => e && e.widthMm > 150) : [];
    const selPerimItem = state.selectedPerimEdge && state.selectedPerimEdge.roomId === room.roomId
      ? perimList.find(e => e.edgeIndex === state.selectedPerimEdge.edgeIndex) || null
      : null;
    const perimPitchCandidates = [50, 100, 150].filter(p => p < autoPitchEff);
    const allowedPerimPitches = perimPitchCandidates.length > 0 ? perimPitchCandidates : [Math.max(50, autoPitchEff - 50)];
    const activePerimPitch = selPerimItem
      ? selPerimItem.pitchMm
      : (perimList.length > 0 ? perimList[0].pitchMm : allowedPerimPitches[0]);
    const activePerimWidth = selPerimItem
      ? selPerimItem.widthMm
      : (perimList.length > 0 ? perimList[0].widthMm : 600);
    const perimPitchOpts = allowedPerimPitches
      .concat(allowedPerimPitches.includes(Math.round(activePerimPitch)) ? [] : [Math.round(activePerimPitch)])
      .sort((a, b) => a - b)
      .map(p => `<option value="${p}" ${Math.round(activePerimPitch) === p ? 'selected' : ''}>${p} мм</option>`)
      .join('');
    const perimMetaHtml = thHeated && thHeated.perimeterZoneAreaM2 > 0.01 ? `
      <div class="perim-meta">
        <div class="kv-line"><span>Зоны A_R / A_A:</span><b>${thHeated.perimeterZoneAreaM2.toFixed(2)} / ${(thHeated.coreZoneAreaM2 || 0).toFixed(2)} м²</b></div>
        ${thHeated.perimeterZoneFloorAvgTempC != null ? `<div class="kv-line ${thHeated.perimeterZoneFloorAvgTempC > 35 ? 'warn-row' : ''}"><span>t_п.R / q_R⁺:</span><b>${thHeated.perimeterZoneFloorAvgTempC.toFixed(1)} °C · ${(thHeated.perimeterZoneUpwardWPerM2 || 0).toFixed(1)} Вт/м²</b></div>` : ''}
      </div>` : '';
    const perimCardHtml = rs.isHeated ? (perimList.length === 0 ? `
      <details class="perim-fold">
        <summary>Рантовая зона (EN 1264-3)</summary>
        <div class="perim-hint">Потяните маркер на стене этого помещения внутрь, чтобы задать краевую зону (шаг 50 мм, примагничивание к смежной стене, Alt — 1 мм, ≤ 150 мм — снять).</div>
      </details>` : `
      <div class="perim-card">
        <div class="perim-head">
          <span>Рантовая зона (EN 1264-3) · ${perimList.length} ст.</span>
          <button type="button" class="btn sm danger" id="btnResetPerim" title="${selPerimItem ? 'Снять рант с выбранной стены' : 'Сбросить рантовые зоны в комнате'}">${selPerimItem ? 'Снять с этой стены' : 'Сбросить рант'}</button>
        </div>
        <label class="field"><span>Режим укладки</span>
          <select id="insPerimMode">
            <option value="AnisotropicSpiral" ${(rs.perimeterZoneMode || 'AnisotropicSpiral') === 'AnisotropicSpiral' ? 'selected' : ''}>Анизотропная улитка</option>
            <option value="IntegratedMeander" ${rs.perimeterZoneMode === 'IntegratedMeander' ? 'selected' : ''}>Змейка + улитка (EN 1264)</option>
            <option value="SeparateCircuit" ${rs.perimeterZoneMode === 'SeparateCircuit' ? 'selected' : ''}>Отдельный контур</option>
          </select>
        </label>
        <div class="grid2" style="margin-top:6px;">
          <label class="field"><span>Шаг ранта</span>
            <select id="insPerimPitch">${perimPitchOpts}</select>
          </label>
          <label class="field"><span>Ширина${selPerimItem ? ` (стена #${selPerimItem.edgeIndex + 1})` : ''}, мм</span>
            <input id="insPerimWidth" type="number" step="50" min="200" max="2000" value="${Math.round(activePerimWidth)}">
          </label>
        </div>
        <label class="chk" style="display:flex; width:100%; margin-top:6px;">
          <input type="checkbox" id="insPerimSupplyFirst" ${rs.perimeterSupplyFirst !== false ? 'checked' : ''}>
          <span>Подача первой к окну</span>
        </label>
        ${perimMetaHtml}
      </div>`) : '';

    box.innerHTML = `
      ${exclCardHtml}
      <h3>${escapeHtml(room.name)} (${room.areaM2.toFixed(1)} м²) <span class="occ-badge ${occMeta.cls}" title="${escapeHtml(occMeta.label)}">${escapeHtml(occMeta.short)}</span></h3>
      <div class="ins-occ-note">${escapeHtml(occMeta.label)}</div>
      <label class="chk" style="display:flex; width:100%; margin-bottom:6px;"><input type="checkbox" id="insHeated" ${rs.isHeated ? 'checked' : ''}><span>Греть собственным контуром</span></label>
      ${rs.isHeated && adjRooms.length > 0 ? `
        <label class="chk" style="display:flex; width:100%; margin-bottom:${rs.continueFromParentCircuit ? '6px' : '8px'};"><input type="checkbox" id="insContinue" ${rs.continueFromParentCircuit ? 'checked' : ''}><span>Брать контур из смежного помещения</span></label>
        ${rs.continueFromParentCircuit ? `
          <div style="margin:0 0 8px 20px; padding:6px 8px; border:1px solid var(--border); border-radius:6px; background:var(--surface);">
            <label class="field"><span>Смежное помещение-родитель</span>
              <select id="insContinueFrom">${adjOpts}</select>
            </label>
            ${adjRooms.length > 1 ? `<div class="col-note">У комнаты ${adjRooms.length} выходов — контур продолжится именно из выбранного помещения.</div>` : ''}
          </div>` : ''}` : ''}
      <label class="field" style="margin-bottom:6px;"><span>Режим пребывания (СП 60 / ГОСТ)</span><select id="insOcc">${occOpts}</select></label>
      <div class="grid2">
        <label class="field"><span>Режим потерь</span>
          <select id="insLossMode">
            <option value="SpecificWPerM2" ${rs.heatLossMode === 'SpecificWPerM2' ? 'selected' : ''}>Вт/м²</option>
            <option value="TotalWatts" ${rs.heatLossMode === 'TotalWatts' ? 'selected' : ''}>Всего, Вт</option>
          </select>
        </label>
        <label class="field"><span>Значение</span><input id="insLossVal" type="number" step="5" min="0" value="${parseNumOr(rs.heatLossValue, 0)}"></label>
        <label class="field"><span>t_в, °C</span><input id="insTemp" type="number" step="1" min="-30" max="40" value="${parseNumOr(rs.indoorTempC, 20)}"></label>
        <label class="field"><span>t_п макс, °C</span><input id="insMaxSurf" type="number" step="0.5" min="10" max="45" value="${parseNumOr(rs.maxSurfaceTempC, 29)}"></label>
        <label class="field"><span>Шаг, мм</span>
          <select id="insPitch">${pitchOpts}</select>
        </label>
        <label class="field"><span>Контуров (пусто=авто)</span><input id="insCircuits" type="number" min="1" max="12" value="${rs.forcedCircuitCount ?? ''}"></label>
      </div>
      <label class="field" style="margin-top:6px;"><span>Покрытие пола</span><select id="insCov">${covOpts}</select></label>
      <label class="field" style="margin-top:6px;"><span>Коллектор</span><select id="insCol">${colOpts}</select></label>
      ${exclListHtml}
      ${thHeated ? `
      <div style="margin-top:8px; padding-top:6px; border-top:1px solid var(--border);">
        <div class="kv-line"><span>Треб. Q / q⁺:</span><b>${thHeated.requiredHeatWatts.toFixed(0)} Вт / ${thHeated.requiredSpecificWPerM2.toFixed(1)} Вт/м²</b></div>
        ${thHeated.transitAreaM2 > 0.05
          ? `<div class="kv-line"><span>Площадь (контур / транз.):</span><b>${thHeated.effectiveHeatedAreaM2.toFixed(1)} / ${thHeated.transitAreaM2.toFixed(1)} м²</b></div>`
          : (thHeated.effectiveHeatedAreaM2 < thHeated.areaM2 - 0.05
              ? `<div class="kv-line"><span>Греющая площадь (без вырезов):</span><b>${thHeated.effectiveHeatedAreaM2.toFixed(1)} из ${thHeated.areaM2.toFixed(1)} м²</b></div>`
              : '')}
        ${thHeated.transitHeatGainUpWatts > 0.5 ? `<div class="kv-line ${thHeated.transitOverheatWarning ? 'warn-row' : 'transit-row'}"><span>От транзитов (+вверх):</span><b>+${thHeated.transitHeatGainUpWatts.toFixed(0)} Вт${thHeated.transitFloorMaxTempC > 0 ? ` · t_п ${thHeated.transitFloorMaxTempC.toFixed(1)} °C` : ''}</b></div>` : ''}
        <div class="kv-line"><span>Факт q⁺ / q⁻:</span><b>${thHeated.actualUpwardWPerM2.toFixed(1)} / ${thHeated.downwardLossWPerM2.toFixed(1)} Вт/м²</b></div>
        ${thHeated.transitSupplyCoolingC >= 0.05 ? `<div class="kv-line"><span>t₁ на входе (остыв.):</span><b>${thHeated.effectiveSupplyTempC.toFixed(1)} °C (−${thHeated.transitSupplyCoolingC.toFixed(2)} °C)</b></div>` : ''}
        <div class="kv-line"><span>t₀ требуемая:</span><b>${thHeated.requiredFluidAvgTempC.toFixed(1)} °C</b></div>
        <div class="kv-line ${thHeated.exceedsPipeAxisTemp ? 'warn-row' : ''}"><span>t_п min / ср / max:</span><b>${thHeated.floorMinTempC.toFixed(1)} / ${thHeated.floorAvgTempC.toFixed(1)} / ${thHeated.floorMaxTempC.toFixed(1)} °C</b></div>
        <div class="kv-line"><span>Статус:</span><span class="${thHeated.coversHeatLoss && !thHeated.exceedsMaxSurfaceTemp && !thHeated.transitOverheatWarning ? 'status-ok' : 'status-warn'}">${thHeated.coversHeatLoss ? (thHeated.exceedsPipeAxisTemp ? 'Ось >35°C' : thHeated.transitOverheatWarning ? 'Перегрев/перетоп' : thHeated.exceedsMaxSurfaceTemp ? 'Перегрев пола' : 'Хватает') : 'Нехватка'}</span></div>
        ${thHeated.note ? `<div class="muted" style="font-size:10.5px;margin-top:4px;">${escapeHtml(thHeated.note)}</div>` : ''}
      </div>` : thTransitOnly ? `
      <div style="margin-top:8px; padding-top:6px; border-top:1px solid var(--border);">
        <div class="muted" style="margin-bottom:4px;">Помещение без собственного контура (проходное).</div>
        <div class="kv-line ${thTransitOnly.transitOverheatWarning ? 'warn-row' : 'transit-row'}"><span>Обогрев транзитами:</span><b>+${thTransitOnly.transitHeatGainUpWatts.toFixed(0)} Вт (${thTransitOnly.actualUpwardWPerM2.toFixed(1)} Вт/м²)</b></div>
        <div class="kv-line"><span>Трубы транзитов:</span><b>${thTransitOnly.transitPipeLengthInRoomM.toFixed(1)} м${thTransitOnly.transitAreaM2 > 0.05 ? ` · ${thTransitOnly.transitAreaM2.toFixed(1)} м²` : ''}</b></div>
        ${thTransitOnly.transitFloorMaxTempC > 0 ? `<div class="kv-line ${thTransitOnly.transitOverheatWarning ? 'warn-row' : ''}"><span>t_п над пучком:</span><b>${thTransitOnly.transitFloorMaxTempC.toFixed(1)} °C</b></div>` : ''}
        ${thTransitOnly.note ? `<div class="muted" style="font-size:10.5px;margin-top:4px;">${escapeHtml(thTransitOnly.note)}</div>` : ''}
      </div>` : `<div class="muted" style="margin-top:8px;">Помещение без собственного греющего контура.</div>`}
      ${perimCardHtml}
    `;

    box.querySelector('#insHeated').onchange = (e) => {
      rs.isHeated = e.target.checked;
      if (!rs.isHeated) {
        if (state.selectedPerimEdge && state.selectedPerimEdge.roomId === room.roomId) {
          state.selectedPerimEdge = null;
        }
        if (state.lastCompute && state.lastCompute.perimeterZonesByRoom) {
          delete state.lastCompute.perimeterZonesByRoom[room.roomId];
        }
      }
      renderInspector();
      syncViewer();
      scheduleCompute();
    };
    box.querySelector('#insOcc').onchange = (e) => {
      const k = e.target.value;
      const m = OCCUPANCY_META[k] || OCCUPANCY_META.Permanent;
      const preset = state.coveringPresets.find(p => p.id === rs.coveringPresetId);
      rs.occupancyKind = k;
      rs.maxSurfaceTempC = preset ? Math.min(m.tFloor, preset.defaultMaxSurfaceTempC) : m.tFloor;
      rs.indoorTempC = m.tAir;
      renderInspector();
      renderRoomsTable();
      scheduleCompute();
    };
    const insCont = box.querySelector('#insContinue');
    if (insCont) {
      insCont.onchange = (e) => {
        rs.continueFromParentCircuit = e.target.checked;
        if (!rs.continueFromParentCircuit) rs.continueFromRoomId = null;
        else if (!rs.continueFromRoomId && adjRooms.length === 1) rs.continueFromRoomId = adjRooms[0].roomId;
        renderInspector();
        scheduleCompute();
      };
    }
    const insContFrom = box.querySelector('#insContinueFrom');
    if (insContFrom) {
      insContFrom.onchange = (e) => { rs.continueFromRoomId = e.target.value || null; scheduleCompute(); };
    }
    box.querySelector('#insLossMode').onchange = (e) => { rs.heatLossMode = e.target.value; scheduleCompute(); };
    box.querySelector('#insLossVal').onchange = (e) => { rs.heatLossValue = Math.max(0, parseNumOr(e.target.value, 0)); scheduleCompute(); };
    box.querySelector('#insTemp').onchange = (e) => { rs.indoorTempC = Math.max(-30, Math.min(40, parseNumOr(e.target.value, 20))); scheduleCompute(80, { suppressAnim: true }); };
    box.querySelector('#insMaxSurf').onchange = (e) => { rs.maxSurfaceTempC = Math.max(10, Math.min(45, parseNumOr(e.target.value, 29))); scheduleCompute(80, { suppressAnim: true }); };

    if (selExcl) {
      box.querySelectorAll('[data-excl-preset]').forEach(btn => {
        btn.onclick = () => {
          selExcl.label = btn.dataset.exclPreset;
          renderInspector();
          syncViewer();
        };
      });
      const inpLbl = box.querySelector('#inpExclLabel');
      if (inpLbl) inpLbl.onchange = () => { selExcl.label = inpLbl.value.trim() || 'Без ТП'; renderInspector(); syncViewer(); };
      const inpW = box.querySelector('#inpExclW');
      if (inpW) inpW.onchange = () => {
        selExcl.widthMm = Math.max(250, Math.min(15000, parseNumOr(inpW.value, selExcl.widthMm)));
        renderInspector(); syncViewer(); scheduleCompute(40, { suppressAnim: true, silent: true });
      };
      const inpH = box.querySelector('#inpExclH');
      if (inpH) inpH.onchange = () => {
        selExcl.heightMm = Math.max(250, Math.min(15000, parseNumOr(inpH.value, selExcl.heightMm)));
        renderInspector(); syncViewer(); scheduleCompute(40, { suppressAnim: true, silent: true });
      };
      const delBtn = box.querySelector('#btnDelSelectedExcl');
      if (delBtn) delBtn.onclick = () => deleteExclusion(room.roomId, selExcl.id);
    }
    const addInRoomBtn = box.querySelector('#btnAddExclInRoom');
    if (addInRoomBtn) addInRoomBtn.onclick = () => setExclusionMode(true);
    box.querySelectorAll('[data-sel-excl]').forEach(elItem => {
      elItem.onclick = (ev) => {
        if (ev.target.closest('[data-del-excl]')) return;
        state.selectedExclusion = { roomId: room.roomId, id: elItem.dataset.selExcl };
        renderInspector(); syncViewer();
      };
    });
    box.querySelectorAll('[data-del-excl]').forEach(btn => {
      btn.onclick = (ev) => { ev.stopPropagation(); deleteExclusion(room.roomId, btn.dataset.delExcl); };
    });
    box.querySelector('#insPitch').onchange = (e) => {
      if (e.target.value === 'auto') {
        rs.autoPitch = true;
      } else {
        rs.autoPitch = false;
        rs.pitchMm = parseInt(e.target.value, 10) || 150;
      }
      scheduleCompute();
    };
    box.querySelector('#insCircuits').onchange = (e) => { const v = parseInt(e.target.value, 10); rs.forcedCircuitCount = isNaN(v) ? null : v; scheduleCompute(); };
    box.querySelector('#insCov').onchange = (e) => {
      rs.coveringPresetId = e.target.value;
      const preset = state.coveringPresets.find(p => p.id === rs.coveringPresetId);
      if (preset) {
        const curOcc = OCCUPANCY_META[resolveRoomOccupancy(room, rs)] || OCCUPANCY_META.Permanent;
        rs.maxSurfaceTempC = Math.min(curOcc.tFloor, preset.defaultMaxSurfaceTempC);
      }
      renderInspector();
      scheduleCompute();
    };
    box.querySelector('#insCol').onchange = (e) => { rs.collectorId = e.target.value || null; scheduleCompute(); };

    const perimModeEl = box.querySelector('#insPerimMode');
    if (perimModeEl) {
      perimModeEl.onchange = (e) => {
        rs.perimeterZoneMode = e.target.value || 'AnisotropicSpiral';
        scheduleCompute(20, { suppressAnim: true });
      };
    }
    const perimPitchEl = box.querySelector('#insPerimPitch');
    if (perimPitchEl) {
      perimPitchEl.onchange = (e) => {
        const val = parseInt(e.target.value, 10) || 100;
        const targets = selPerimItem ? [selPerimItem] : perimList;
        for (const t of targets) t.pitchMm = val;
        scheduleCompute(20, { suppressAnim: true });
      };
    }
    const perimWidthEl = box.querySelector('#insPerimWidth');
    if (perimWidthEl) {
      perimWidthEl.onchange = (e) => {
        const raw = parseNumOr(e.target.value, activePerimWidth);
        const w = Math.max(200, Math.min(2000, Math.round(raw / 50) * 50));
        const targets = selPerimItem ? [selPerimItem] : perimList;
        for (const t of targets) t.widthMm = w;
        e.target.value = String(w);
        if (state.lastCompute && state.lastCompute.perimeterZonesByRoom) {
          delete state.lastCompute.perimeterZonesByRoom[room.roomId];
        }
        syncViewer();
        scheduleCompute(20, { suppressAnim: true });
      };
    }
    const perimSupplyFirstEl = box.querySelector('#insPerimSupplyFirst');
    if (perimSupplyFirstEl) {
      perimSupplyFirstEl.onchange = (e) => {
        rs.perimeterSupplyFirst = e.target.checked;
        scheduleCompute(20, { suppressAnim: true });
      };
    }
    const btnResetPerim = box.querySelector('#btnResetPerim');
    if (btnResetPerim) {
      btnResetPerim.onclick = () => {
        if (selPerimItem) {
          rs.edgePerimeterZones = (rs.edgePerimeterZones || []).filter(e => e && e.edgeIndex !== selPerimItem.edgeIndex);
          state.selectedPerimEdge = null;
        } else {
          rs.edgePerimeterZones = [];
          state.selectedPerimEdge = null;
        }
        if (state.lastCompute && state.lastCompute.perimeterZonesByRoom) {
          delete state.lastCompute.perimeterZonesByRoom[room.roomId];
        }
        renderInspector();
        syncViewer();
        scheduleCompute(20, { suppressAnim: true });
      };
    }
  }

  // Разбирает строку «X=a/b/c, стены=..., клиренс=..., ...» и возвращает ТОЛЬКО реальные ненулевые нарушения.
  function parseVerificationIssues(rawMsg) {
    const text = String(rawMsg || '');
    const items = [];
    const xMatch = text.match(/X=(\d+)\/(\d+)\/(\d+)/);
    if (xMatch) {
      const xt = Number(xMatch[1]), xtr = Number(xMatch[2]), xr = Number(xMatch[3]);
      if (xt > 0) items.push(`пересечение транзитных труб в одном слое (${xt})`);
      if (xtr > 0) items.push(`пересечение транзита и контура помещения (${xtr})`);
      if (xr > 0) items.push(`пересечение труб внутри помещения (${xr})`);
    }
    const rules = [
      [/стены=(\d+)/, 'выход трубы за границу стены или двери'],
      [/клиренс=(\d+)/, 'трубы подходят слишком близко друг к другу'],
      [/R=(\d+)/, 'слишком маленький радиус изгиба трубы'],
      [/C1=(\d+)/, 'обнаружен разрыв или резкий излом на стыке'],
      [/G50=(\d+)/, 'подводка сбилась с монтажной сетки 50 мм'],
      [/короткие=(\d+)/, 'слишком короткий отрезок трубы для Revit'],
      [/переходы=(\d+)/, 'не помещается вертикальный переход между слоями'],
      [/контракт=(\d+)/, 'неполная стыковка маршрута или портов'],
      [/обогрев=(\d+)/, 'недостаточный обогрев проходного помещения транзитами'],
      [/баланс=(\d+)/, 'повышенный разброс длин контуров']
    ];
    for (const [re, label] of rules) {
      const m = text.match(re);
      if (m && Number(m[1]) > 0) items.push(`${label} (${m[1]})`);
    }
    return items;
  }

  // Подставляет человеческие названия помещений и дверей вместо технических ключей (R_..., D_..., WP_...).
  function replaceTechnicalIds(rawText) {
    let text = String(rawText || '');
    const roomLabel = (id) => {
      const r = (state.rooms || []).find(x => x.roomId === id);
      return r && r.name ? r.name : null;
    };
    // Проколы стен WP_R_a__R_b -> проход сквозь стену «A ↔ B»
    text = text.replace(/WP_(R_\d+_\d+)__(R_\d+_\d+)/g, (_, a, b) => {
      const na = roomLabel(a) || a;
      const nb = roomLabel(b) || b;
      return `проход в стене «${na} ↔ ${nb}»`;
    });
    // Двери D_12345 -> дверь между A и B
    text = text.replace(/\bСтвор\s+'(D_\d+)'/gi, (_, did) => {
      const door = (state.doors || []).find(x => x.doorId === did);
      if (door) {
        const na = roomLabel(door.roomA);
        const nb = roomLabel(door.roomB);
        if (na && nb) return `Дверь «${na} ↔ ${nb}»`;
      }
      return 'Дверной проём';
    });
    text = text.replace(/\b(D_\d+)\b/g, (_, did) => {
      const door = (state.doors || []).find(x => x.doorId === did);
      if (door) {
        const na = roomLabel(door.roomA);
        const nb = roomLabel(door.roomB);
        if (na && nb) return `дверь «${na} ↔ ${nb}»`;
      }
      return 'дверной проём';
    });
    // Помещения R_2_539653 -> Кухня 2
    text = text.replace(/\(?\s*комната\s+'(R_\d+_\d+)'\s*\)?/gi, (_, rid) => {
      const name = roomLabel(rid);
      return name ? `(«${name}»)` : '';
    });
    text = text.replace(/'(R_\d+_\d+)'/g, (_, rid) => {
      const name = roomLabel(rid);
      return name ? `«${name}»` : rid;
    });
    text = text.replace(/\b(R_\d+_\d+)\b/g, (_, rid) => roomLabel(rid) || rid);
    return text.replace(/\s{2,}/g, ' ').trim();
  }

  // Переводит технические коды и сообщения ядра в понятный инженеру русский текст с подсказкой действия.
  function humanizeDiagnostic(d) {
    const code = String(d.code || '');
    const rawMsg = String(d.message || '');
    const msg = replaceTechnicalIds(rawMsg);
    const hasVals = d.measuredValue != null && d.limitValue != null;
    const fmtVal = (v, digits) => Number(v).toFixed(digits).replace('.', ',');

    switch (code) {
      case 'FLOOR_ROOM_BALANCE': {
        const extra = hasVals ? ` (±${fmtVal(d.measuredValue, 1)}% при ориентире ±${fmtVal(d.limitValue, 0)}%)` : '';
        const isFriendly = /построение разрешено/i.test(msg);
        return {
          severity: 'Warning',
          title: `Неравномерная длина контуров${extra}`,
          desc: isFriendly
            ? msg
            : 'В одном из помещений контуры заметно отличаются по длине — это не мешает построению в Revit.',
          tip: isFriendly ? '' : 'Можно сбалансировать расходы расходомерами на коллекторе либо изменить шаг / число контуров в этом помещении.'
        };
      }
      case 'EXTRA_UTURNS_IN_CIRCUIT': {
        const cnt = hasVals ? ` (${fmtVal(d.measuredValue, 0)} шт.)` : (msg.match(/(\d+)\s*$/) ? ` (${msg.match(/(\d+)\s*$/)[1]} шт.)` : '');
        return {
          severity: d.severity || 'Warning',
          title: `Лишние развороты трубы${cnt}`,
          desc: 'В одном из контуров пришлось сделать дополнительный U-разворот, чтобы аккуратно заполнить геометрию комнаты.',
          tip: 'На работу системы это не влияет. При желании попробуйте немного изменить шаг или положение коллектора.'
        };
      }
      case 'SPURIOUS_DIAGONAL_SEGMENT':
        return {
          severity: d.severity || 'Warning',
          title: 'Обнаружены косые участки трубы',
          desc: msg,
          tip: 'Попробуйте немного сдвинуть коллектор или изменить шаг укладки.'
        };
      case 'FLOOR_VERIFICATION_FAILED': {
        const issues = parseVerificationIssues(msg);
        const onlyBalance = issues.length === 1 && issues[0].startsWith('повышенный разброс длин');
        return {
          severity: onlyBalance ? 'Warning' : (d.severity || 'Error'),
          title: onlyBalance ? 'Проверка прошла, есть разброс длин контуров' : 'Проверка трассы нашла замечания',
          desc: issues.length > 0 ? issues.join('; ') + '.' : 'Часть участков трассы не прошла автоматическую проверку геометрии.',
          tip: onlyBalance
            ? 'Попробуйте поправить шаг или число контуров в помещении.'
            : 'Попробуйте перенести коллектор, включить проход сквозь стену или увеличить шаг трубы.'
        };
      }
      case 'CORRIDOR_CHOKE_OVERFLOW':
        return {
          severity: 'Error',
          title: 'Не хватает места для выхода труб из коллектора',
          desc: msg,
          tip: state.settings.allowWallPenetrationFallback
            ? 'Перетащите коллектор на более длинный участок стены подальше от дверей, увеличьте лимит ΔP/шаг трубы или добавьте 2-й коллектор.'
            : 'Перетащите коллектор на более длинный участок стены подальше от дверей, добавьте 2-й коллектор или включите «Проход сквозь стену».'
        };
      case 'PORTAL_SPAN_TOO_NARROW':
        return {
          severity: 'Error',
          title: 'Дверной проём слишком узкий для пучка труб',
          desc: msg,
          tip: state.settings.allowWallPenetrationFallback
            ? 'Даже с обходом через смежную стену пучок не помещается в проём — увеличьте/снимите лимит «Учитывать ΔP» (уменьшит число контуров), увеличьте шаг трубы или добавьте 2-й коллектор.'
            : 'Включите галочку «Проход сквозь стену», увеличьте шаг трубы или добавьте 2-й коллектор.'
        };
      case 'COLLECTOR_CAPACITY_EXCEEDED':
        return {
          severity: 'Error',
          title: 'Не хватает выходов на коллекторе',
          desc: msg,
          tip: 'Увеличьте параметр «Макс. контуров» у коллектора или добавьте второй коллектор и перераспределите часть помещений.'
        };
      case 'DP_LIMIT_EXCEEDED':
        return {
          severity: 'Warning',
          title: 'Превышение целевого ΔP в контуре',
          desc: msg,
          tip: 'Увеличьте «ΔP макс, кПа», температурный график ΔT (t₁−t₂), «Макс. контуров» или добавьте 2-й коллектор.'
        };
      case 'COLLECTOR_RECOMMENDED_CIRCUITS_EXCEEDED':
        return {
          severity: 'Warning',
          title: `Много контуров на одном коллекторе${hasVals ? ` (${fmtVal(d.measuredValue, 0)} из рек. ${fmtVal(d.limitValue, 0)})` : ''}`,
          desc: 'Один коллекторный шкаф получается слишком длинным для удобного монтажа.',
          tip: 'Рекомендуется добавить второй коллектор (+ Коллектор) и распределить часть помещений на него.'
        };
      case 'INVALID_FLOOR_PORTAL':
        return {
          severity: 'Error',
          title: 'Коллектор стоит слишком близко к углу или двери',
          desc: msg,
          tip: 'Перетащите коллектор на ровный свободный участок стены.'
        };
      case 'CORRIDOR_HEAT_DISCONNECTED': {
        const roomMatches = rawMsg.match(/R_\d+_\d+/g) || [];
        const roomNames = roomMatches
          .map(rid => (state.rooms || []).find(r => r.roomId === rid)?.name)
          .filter(Boolean);
        const roomPrefix = roomNames.length > 0
          ? `В помещении ${roomNames.map(n => `«${n}»`).join(', ')}`
          : 'В проходном помещении';
        return {
          severity: 'Error',
          title: roomNames.length > 0
            ? `Транзиты разделили «${roomNames[0]}» на части`
            : 'Транзитные трубы разделили помещение на части',
          desc: `${roomPrefix} в режиме «1 слой» транзиты к соседней комнате не смогли пройти вплотную к стене и разрезали пол на несвязанные зоны — единый контур в нём не проложить.`,
          tip: 'Переключите раскладку на «2 слоя» (транзиты пойдут ниже), переместите коллектор или объедините/отключите дальнее помещение.'
        };
      }
      case 'CORRIDOR_HEAT_INSUFFICIENT':
        return {
          severity: 'Error',
          title: 'Проходное помещение прогревается недостаточно',
          desc: msg,
          tip: 'Включите для этого помещения галочку «Греть собственным контуром».'
        };
      case 'CORRIDOR_POCKET_HEATED_BY_TRANSITS': {
        const areaText = d.measuredValue != null ? ` (~${fmtVal(d.measuredValue, 2)} м²)` : '';
        return {
          severity: 'Info',
          title: `Карман проходной комнаты обогревается транзитами${areaText}`,
          desc: 'Отрезанный пучком карман в проходной комнате обогревается распущенными транзитными трубами.',
          tip: ''
        };
      }
      case 'CIRCUIT_LENGTH_EXCEEDS_LIMIT':
        return {
          severity: 'Warning',
          title: 'Превышена максимальная длина контура',
          desc: msg,
          tip: 'Увеличьте «L макс, м», увеличьте шаг трубы или задайте большее число контуров в помещении.'
        };
      case 'FLOOR_DISCONNECTED':
        return {
          severity: 'Error',
          title: 'Не найден проход к части помещений',
          desc: msg,
          tip: 'Проверьте, что между помещениями есть дверь, проём или разделитель помещений (и что выбраны все проходные коридоры).'
        };
      case 'FLOOR_BALANCE_LIMIT':
        return {
          severity: 'Error',
          title: 'Не удалось подобрать раскладку этажа',
          desc: 'Алгоритм не сошёлся за допустимое число попыток.',
          tip: 'Попробуйте сдвинуть коллектор, изменить шаг трубы или разделить помещения между двумя коллекторами.'
        };
      case 'FLOOR_BALANCE_CYCLE':
        return {
          severity: 'Error',
          title: 'Расчёт попал в цикл при подборе длин подводок',
          desc: msg || 'Внешние длины подводок колеблются между двумя вариантами.',
          tip: 'Сдвиньте коллектор вдоль стены, измените шаг трубы или передайте разработчику ядра last_failure.json.'
        };
      case 'FLOOR_BEND_NO_ROOM': {
        const deficit = hasVals && d.limitValue > d.measuredValue
          ? ` (не хватает ~${Math.round(d.limitValue - d.measuredValue)} мм для поворота)`
          : '';
        return {
          severity: 'Error',
          title: 'Не хватает места для поворота труб в проходе',
          desc: `${msg}${deficit && !msg.includes('вместо') ? deficit : ''}`,
          tip: 'В проходном помещении пучок транзитов не помещается на поворот к двери (часто из-за выступа стены или угла). Переместите коллектор ближе к центру этажа (например, в коридор или котельную) либо разделите помещения между двумя коллекторами.'
        };
      }
      case 'FLOOR_RISER_NO_ROOM':
        return {
          severity: 'Error',
          title: 'Не хватает места под переход высоты у двери',
          desc: msg,
          tip: 'Попробуйте перенести коллектор или уменьшить высоту перепада слоёв ΔZ.'
        };
      case 'NO_ROOMS':
        return {
          severity: 'Warning',
          title: 'Не выбрано ни одного помещения',
          desc: msg,
          tip: 'Нажмите «Выбрать в Revit» и выделите помещения (Room) или пространства (Space).'
        };
      case 'CORE_EXCEPTION':
        return {
          severity: 'Error',
          title: 'Не удалось выполнить расчёт',
          desc: msg,
          tip: 'Проверьте положение коллектора и корректность границ помещений в Revit.'
        };
      default:
        return {
          severity: d.severity || 'Warning',
          title: d.severity === 'Error' ? 'Замечание расчёта' : 'Подсказка расчёта',
          desc: msg,
          tip: ''
        };
    }
  }

  function renderDiagnostics() {
    const box = document.getElementById('diagBox');
    const list = document.getElementById('diagList');
    const diags = state.lastCompute?.diagnostics || [];
    if (diags.length === 0) { box.style.display = 'none'; return; }
    box.style.display = '';
    list.innerHTML = diags.slice(0, 10).map(d => {
      const h = humanizeDiagnostic(d);
      const rawCode = String(d.code || '');
      return `<div class="diag-item ${escapeHtml(h.severity)}" title="Код: ${escapeHtml(rawCode)}">
        <div class="diag-title">${escapeHtml(h.title)}</div>
        ${h.desc ? `<div class="diag-desc">${escapeHtml(h.desc)}</div>` : ''}
        ${h.tip ? `<div class="diag-tip">→ ${escapeHtml(h.tip)}</div>` : ''}
      </div>`;
    }).join('');
  }

  function renderRoomsTable() {
    const tbody = document.querySelector('#roomsTable tbody');
    tbody.innerHTML = '';
    for (const r of state.rooms) {
      const rs = ensureRoomSetting(r.roomId);
      const thAny = state.lastCompute?.thermalResults?.find(t => t.roomId === r.roomId) || null;
      const th = rs.isHeated && thAny && thAny.isHeated !== false ? thAny : null;
      const tr = document.createElement('tr');
      const covOpts = state.coveringPresets.map(p =>
        `<option value="${escapeHtml(p.id)}" ${p.id === rs.coveringPresetId ? 'selected' : ''}>${escapeHtml(p.name)}</option>`).join('');
      const colOpts = `<option value="" ${!rs.collectorId ? 'selected' : ''}>Авто</option>` +
        state.settings.collectors.map(c => `<option value="${escapeHtml(c.collectorId)}" ${rs.collectorId === c.collectorId ? 'selected' : ''}>${escapeHtml(c.collectorId)}</option>`).join('');
      const trGain = thAny && thAny.transitHeatGainUpWatts > 0.5 ? thAny.transitHeatGainUpWatts : 0;
      const trTitle = thAny && trGain > 0
        ? `Транзиты в комнате: ${thAny.transitPipeLengthInRoomM.toFixed(1)} м` +
          (thAny.transitAreaM2 > 0.05 ? `, вырез ${thAny.transitAreaM2.toFixed(1)} м²` : '') +
          (thAny.transitFloorMaxTempC > 0 ? `, t_п над пучком ${thAny.transitFloorMaxTempC.toFixed(1)} °C` : '')
        : '';
      const trCellHtml = trGain > 0
        ? `<span class="${thAny.transitOverheatWarning ? 'status-warn' : ''}" title="${escapeHtml(trTitle)}">+${trGain.toFixed(0)}</span>`
        : '<span class="muted">—</span>';
      const occKey = resolveRoomOccupancy(r, rs);
      const occMeta = OCCUPANCY_META[occKey] || OCCUPANCY_META.Permanent;
      const autoEffPitch = th && th.selectedPitchMm > 0 ? Math.round(th.selectedPitchMm) : Math.round(rs.pitchMm || 250);
      const pitchSelectOpts = `<option value="auto" ${rs.autoPitch ? 'selected' : ''}>Авто (${autoEffPitch})</option>` +
        [100,150,200,250,300].map(p => `<option value="${p}" ${!rs.autoPitch && Math.round(rs.pitchMm) === p ? 'selected' : ''}>${p}</option>`).join('');
      const statusHtml = !rs.isHeated
        ? (trGain > 0 ? (thAny.transitOverheatWarning ? '<span class="status-warn">Перегрев пучка</span>' : '<span class="muted">Транзиты</span>') : '<span class="muted">Без конт.</span>')
        : (th ? (th.coversHeatLoss
            ? (th.exceedsPipeAxisTemp ? '<span class="status-warn">Ось >35°C</span>' : (th.exceedsMaxSurfaceTemp || th.transitOverheatWarning ? '<span class="status-warn">Перегрев</span>' : '<span class="status-ok">OK</span>'))
            : '<span class="status-err">Мало</span>') : '—');
      const t0Title = th && th.transitSupplyCoolingC >= 0.05
        ? `Остывание подачи в транзите: −${th.transitSupplyCoolingC.toFixed(2)} °C (t₁ на входе ${th.effectiveSupplyTempC.toFixed(1)} °C)`
        : '';
      tr.innerHTML = `
        <td><b>${escapeHtml(r.name)}</b><span class="occ-badge ${occMeta.cls}" title="${escapeHtml(occMeta.label)}">${escapeHtml(occMeta.short)}</span></td>
        <td class="num">${r.areaM2.toFixed(1)}</td>
        <td class="ctr"><input type="checkbox" data-f="isHeated" ${rs.isHeated ? 'checked' : ''}></td>
        <td><select data-f="heatLossMode"><option value="SpecificWPerM2" ${rs.heatLossMode === 'SpecificWPerM2' ? 'selected' : ''}>Вт/м²</option><option value="TotalWatts" ${rs.heatLossMode === 'TotalWatts' ? 'selected' : ''}>Вт</option></select></td>
        <td class="num"><input type="number" step="5" data-f="heatLossValue" value="${parseNumOr(rs.heatLossValue, 0)}"></td>
        <td class="num"><input type="number" step="1" min="-30" max="40" data-f="indoorTempC" value="${parseNumOr(rs.indoorTempC, 20)}"></td>
        <td><select data-f="coveringPresetId">${covOpts}</select></td>
        <td class="num"><select data-f="pitchMm">${pitchSelectOpts}</select></td>
        <td class="num"><input type="number" min="1" max="12" data-f="forcedCircuitCount" placeholder="авто" value="${rs.forcedCircuitCount ?? ''}"></td>
        <td class="ctr"><select data-f="collectorId">${colOpts}</select></td>
        <td class="num">${th ? th.actualUpwardWPerM2.toFixed(1) : '—'}</td>
        <td class="num">${trCellHtml}</td>
        <td class="num">${th ? th.downwardLossWPerM2.toFixed(1) : '—'}</td>
        <td class="num" title="${escapeHtml(t0Title)}">${th ? th.requiredFluidAvgTempC.toFixed(1) : '—'}</td>
        <td class="num ${th && th.exceedsPipeAxisTemp ? 'status-warn' : ''}">${th ? `${th.floorMinTempC.toFixed(1)} / ${th.floorAvgTempC.toFixed(1)} / ${th.floorMaxTempC.toFixed(1)}` : '—'}</td>
        <td class="ctr">${statusHtml}</td>`;
      tr.querySelectorAll('input,select').forEach(el => {
        el.onchange = () => {
          const f = el.dataset.f;
          if (f === 'isHeated') rs.isHeated = el.checked;
          else if (f === 'heatLossValue') rs.heatLossValue = Math.max(0, parseNumOr(el.value, 0));
          else if (f === 'indoorTempC') rs.indoorTempC = Math.max(-30, Math.min(40, parseNumOr(el.value, 20)));
          else if (f === 'pitchMm') {
            if (el.value === 'auto') {
              rs.autoPitch = true;
            } else {
              rs.autoPitch = false;
              rs.pitchMm = parseInt(el.value, 10) || 150;
            }
          }
          else if (f === 'forcedCircuitCount') { const v = parseInt(el.value, 10); rs.forcedCircuitCount = isNaN(v) ? null : v; }
          else if (f === 'collectorId') rs.collectorId = el.value || null;
          else if (f === 'coveringPresetId') {
            rs.coveringPresetId = el.value;
            const preset = state.coveringPresets.find(p => p.id === rs.coveringPresetId);
            if (preset) rs.maxSurfaceTempC = Math.min(occMeta.tFloor, preset.defaultMaxSurfaceTempC);
          }
          else rs[f] = el.value;
          scheduleCompute();
        };
      });
      tbody.appendChild(tr);
    }
  }

  function renderPieEditor() {
    if (window.FloorPieEditor) window.FloorPieEditor.render();
  }

  function renderPiePreview() {
    if (window.FloorPieEditor) window.FloorPieEditor.renderVisualOnly();
  }

  function renderHydraulicsTable() {
    const tbody = document.querySelector('#hydroTable tbody');
    const list = state.lastCompute?.hydraulics || [];
    tbody.innerHTML = '';
    const maxDpLimit = state.settings.limitLoopByPressureDrop !== false ? (state.settings.maxLoopPressureDropKpa || 20) : Infinity;
    const maxLenLimitM = (state.settings.maxLoopLengthMm || 100000) / 1000.0;
    const colById = new Map((state.settings?.collectors || []).map(c => [String(c.collectorId || '').toUpperCase(), c]));
    let maxDp = 0, totalFlow = 0;
    const glycolLabels = new Set();
    for (const h of list) {
      if (h.totalPressureDropKpa > maxDp) maxDp = h.totalPressureDropKpa;
      totalFlow += h.flowRateLpm;
      const room = state.rooms.find(r => r.roomId === h.roomId);
      const col = colById.get(String(h.collectorId || '').toUpperCase());
      const hcMeta = HEAT_CARRIERS.find(x => x.id === (col?.heatCarrier || 'Water')) || HEAT_CARRIERS[0];
      if (hcMeta.id !== 'Water') glycolLabels.add(`${h.collectorId}: ${hcMeta.label}`);
      const overDp = h.totalPressureDropKpa > maxDpLimit + 0.05;
      const overLen = h.totalLengthM > maxLenLimitM + 0.05;
      const tr = document.createElement('tr');
      const rowClasses = [];
      if (h.isCriticalCircuit) rowClasses.push('crit');
      if (overDp || overLen) rowClasses.push('over-limit');
      if (rowClasses.length) tr.className = rowClasses.join(' ');
      const perimSub = (h.perimeterZoneLengthM > 0.05 || h.perimeterZoneAreaM2 > 0.01)
        ? `<div class="hyd-sub">рант ${(h.perimeterZoneLengthM || 0).toFixed(1)} м / ${(h.perimeterZoneAreaM2 || 0).toFixed(1)} м²</div>`
        : '';
      tr.innerHTML = `
        <td class="ctr" title="Теплоноситель: ${escapeHtml(hcMeta.label)}"><b>${escapeHtml(h.collectorId)}</b></td>
        <td>${escapeHtml(room ? room.name : h.roomId)}</td>
        <td class="num">${h.circuitIndex + 1}</td>
        <td class="num ${overLen ? 'status-err' : ''}"${overLen ? ` title="Превышен лимит длины (${maxLenLimitM.toFixed(0)} м)"` : ''}>${h.totalLengthM.toFixed(1)}${perimSub}</td>
        <td class="num">${h.heatLoadWatts.toFixed(0)}</td>
        <td class="num">${h.deltaTC.toFixed(1)}</td>
        <td class="num">${h.massFlowKgH.toFixed(1)}</td>
        <td class="num">${h.flowRateLpm.toFixed(2)}</td>
        <td class="num ${h.velocityWarning ? 'status-err' : ''}">${h.velocityMs.toFixed(3)}</td>
        <td>${h.reynolds.toFixed(0)} · ${escapeHtml(h.flowRegime)}</td>
        <td class="num">${h.linearLossPaPerM.toFixed(0)}</td>
        <td class="num">${h.linearPressureDropKpa.toFixed(2)}</td>
        <td class="num">${h.sumZeta.toFixed(2)}</td>
        <td class="num">${h.localPressureDropKpa.toFixed(2)}</td>
        <td class="num">${h.valvePressureDropKpa.toFixed(2)}</td>
        <td class="num ${overDp ? 'status-err' : ''}"${overDp ? ` title="Превышен лимит ΔP (${maxDpLimit.toFixed(0)} кПа)"` : ''}><b>${h.totalPressureDropKpa.toFixed(2)}</b></td>
        <td class="num">${h.isCriticalCircuit
          ? '<span class="tag-base" title="Самый нагруженный контур: по нему подбирается напор насоса; дополнительное дросселирование = 0 кПа">Базовый (0)</span>'
          : h.balancingDropKpa.toFixed(2)}</td>
        <td class="num">${h.recommendedKv.toFixed(3)}</td>`;
      tbody.appendChild(tr);
    }
    document.getElementById('hydroSummaryPill').textContent = list.length
      ? `ΣG = ${totalFlow.toFixed(1)} л/мин · ΔP макс = ${maxDp.toFixed(1)} кПа` +
        (glycolLabels.size > 0 ? ` · ${Array.from(glycolLabels).join(', ')}` : '')
      : '—';
  }

  const COIL_COLORS = ['#2563eb', '#0891b2', '#059669', '#d97706', '#7c3aed', '#db2777', '#0d9488', '#4f46e5', '#ca8a04', '#dc2626'];
  const COIL_PREFS_KEY = 'smartcon_fh_coil_prefs_v1';

  function loadCoilPrefs() {
    try {
      const raw = localStorage.getItem(COIL_PREFS_KEY);
      if (raw) {
        const parsed = JSON.parse(raw);
        return {
          mode: typeof parsed.mode === 'string' ? parsed.mode : '200',
          reserveM: Number.isFinite(parsed.reserveM) ? Math.max(0, Math.min(20, parsed.reserveM)) : 2.0
        };
      }
    } catch (_) { /* ignore storage errors */ }
    return { mode: '200', reserveM: 2.0 };
  }

  function saveCoilPrefs(mode, reserveM) {
    try { localStorage.setItem(COIL_PREFS_KEY, JSON.stringify({ mode, reserveM })); } catch (_) { /* ignore */ }
  }

  function parseCoilSizes(mode) {
    if (mode === 'opt_200_400') return [400, 200];
    if (mode === 'opt_100_200') return [200, 100];
    if (mode === 'opt_100_200_400') return [400, 200, 100];
    const single = parseFloat(mode);
    return [Number.isFinite(single) && single > 0 ? single : 200];
  }

  /**
   * 1D Best-Fit Decreasing упаковка цельных контуров в бухты фиксированной длины.
   * Контуры никогда не режутся и не сращиваются; если контур длиннее бухты — попадает в oversized.
   */
  function packSingleCoilSize(items, coilLengthM) {
    const sorted = items.slice().sort((a, b) => b.cutLengthM - a.cutLengthM);
    const coils = [];
    const oversized = [];
    for (const item of sorted) {
      if (item.cutLengthM > coilLengthM + 1e-6) {
        oversized.push(item);
        continue;
      }
      let bestIdx = -1;
      let bestRemain = Infinity;
      for (let i = 0; i < coils.length; i++) {
        const remain = coils[i].remainingM - item.cutLengthM;
        if (remain >= -1e-6 && remain < bestRemain) {
          bestRemain = remain;
          bestIdx = i;
        }
      }
      if (bestIdx === -1) {
        coils.push({
          lengthM: coilLengthM,
          usedM: item.cutLengthM,
          remainingM: Math.max(0, coilLengthM - item.cutLengthM),
          items: [item]
        });
      } else {
        coils[bestIdx].items.push(item);
        coils[bestIdx].usedM += item.cutLengthM;
        coils[bestIdx].remainingM = Math.max(0, coilLengthM - coils[bestIdx].usedM);
      }
    }
    return { coils, oversized };
  }

  /**
   * Комбинированный раскрой для набора длин бухт (например, 400 + 200 + 100 м).
   * Минимизирует общий закупленный метраж, при равенстве — число бухт.
   */
  function packCoils(items, sizesDesc) {
    const sizes = sizesDesc.slice().sort((a, b) => b - a);
    if (sizes.length === 1) {
      const res = packSingleCoilSize(items, sizes[0]);
      return finalizeCoilPlan(res.coils, res.oversized);
    }

    const sorted = items.slice().sort((a, b) => b.cutLengthM - a.cutLengthM);
    const maxAllowed = sizes[0];
    const oversized = sorted.filter(x => x.cutLengthM > maxAllowed + 1e-6);
    const fitItems = sorted.filter(x => x.cutLengthM <= maxAllowed + 1e-6);

    // Рекурсивный BFD по возрастающим размерам остатка: для типовых 5–30 контуров выполняется за < 1 мс.
    let bestCoils = null;
    let bestPurchased = Infinity;
    let bestCount = Infinity;

    function chooseBetter(candidate) {
      const purchased = candidate.reduce((s, c) => s + c.lengthM, 0);
      const count = candidate.length;
      if (purchased < bestPurchased - 1e-6 || (Math.abs(purchased - bestPurchased) <= 1e-6 && count < bestCount)) {
        bestPurchased = purchased;
        bestCount = count;
        bestCoils = candidate.map(c => ({ ...c, items: c.items.slice() }));
      }
    }

    // Кандидат 1: все бухты одного размера.
    for (const sz of sizes) {
      const packed = packSingleCoilSize(fitItems, sz);
      if (packed.oversized.length === 0) chooseBetter(packed.coils);
    }

    // Кандидат 2: жадная упаковка — открываем минимальную бухту, но при хорошем заполнении пробуем большую.
    function tryMix(remaining, acc) {
      if (remaining.length === 0) { chooseBetter(acc); return; }
      const totalRem = remaining.reduce((s, x) => s + x.cutLengthM, 0);
      const smallest = sizes[sizes.length - 1];
      if (totalRem <= smallest + 1e-6) {
        const last = { lengthM: smallest, usedM: totalRem, remainingM: Math.max(0, smallest - totalRem), items: remaining.slice() };
        chooseBetter(acc.concat([last]));
        return;
      }

      // Пробуем каждый допустимый размер бухты, начиная с самого маленького, куда влезает самый длинный остаток.
      const head = remaining[0];
      const maxSz = sizes.filter(s => s >= head.cutLengthM - 1e-6);
      const minFitting = maxSz[maxSz.length - 1] || sizes[0];

      // Для скорости ветвимся только между большими бухтами (упаковав подряд самые длинные куски) и финальным BFD по малому размеру.
      const bfdSmall = packSingleCoilSize(remaining, minFitting);
      if (bfdSmall.oversized.length === 0) {
        chooseBetter(acc.concat(bfdSmall.coils));
      }

      for (const sz of maxSz) {
        if (sz === minFitting) continue;
        // Набиваем одну бухту размера sz (BFD), остаток решаем рекурсивно.
        const used = [];
        const rest = [];
        let rem = sz;
        for (const it of remaining) {
          if (it.cutLengthM <= rem + 1e-6) {
            used.push(it);
            rem = Math.max(0, rem - it.cutLengthM);
          } else {
            rest.push(it);
          }
        }
        const usedM = sz - rem;
        const coil = { lengthM: sz, usedM, remainingM: rem, items: used };
        const pruned = acc.reduce((s, c) => s + c.lengthM, 0) + sz + rest.reduce((s, x) => s + x.cutLengthM, 0);
        if (pruned <= bestPurchased + 1e-6 && acc.length < 40) {
          tryMix(rest, acc.concat([coil]));
        }
      }
    }

    tryMix(fitItems, []);
    // Фоллбэк: если комбинация не нашлась (например, большой объект > 40 бухт), используем BFD на максимальном размере.
    if (!bestCoils) {
      bestCoils = packSingleCoilSize(fitItems, maxAllowed).coils;
    }
    return finalizeCoilPlan(bestCoils, oversized);
  }

  function finalizeCoilPlan(coils, oversized) {
    // Сортируем бухты: сначала крупные, внутри — по убыванию заполнения, нумеруем 1..N.
    const ordered = coils.slice().sort((a, b) => b.lengthM - a.lengthM || b.usedM - a.usedM);
    const assignment = new Map();
    ordered.forEach((c, idx) => {
      c.number = idx + 1;
      c.items.forEach(it => assignment.set(it.key, c.number));
    });
    const purchasedM = ordered.reduce((s, c) => s + c.lengthM, 0);
    const usedM = ordered.reduce((s, c) => s + c.usedM, 0);
    const wasteM = Math.max(0, purchasedM - usedM);
    const wastePct = purchasedM > 0 ? (wasteM / purchasedM) * 100 : 0;

    // Сводка «сколько каких бухт купить».
    const byLen = new Map();
    ordered.forEach(c => byLen.set(c.lengthM, (byLen.get(c.lengthM) || 0) + 1));
    const breakdown = Array.from(byLen.entries())
      .sort((a, b) => b[0] - a[0])
      .map(([lenM, count]) => ({ lenM, count }));

    return { coils: ordered, oversized, assignment, purchasedM, usedM, wasteM, wastePct, breakdown };
  }

  function buildSpecItems(reserveM) {
    const hyd = state.lastCompute?.hydraulics || [];
    const thermalList = state.lastCompute?.thermalResults || [];
    return hyd.map(h => {
      const room = state.rooms.find(r => r.roomId === h.roomId);
      const rSet = state.settings?.rooms?.[h.roomId];
      const th = thermalList.find(t => t.roomId === h.roomId);
      const baseLenM = h.totalLengthM || 0;
      const cutLengthM = baseLenM + reserveM;
      const key = `${h.collectorId}|${h.roomId}|${h.circuitIndex}`;
      return {
        key,
        collectorId: h.collectorId,
        roomId: h.roomId,
        roomName: room ? room.name : h.roomId,
        circuitIndex: h.circuitIndex,
        pitchMm: (th && th.selectedPitchMm > 0) ? th.selectedPitchMm : (rSet?.pitchMm || 250),
        baseLenM,
        reserveM,
        cutLengthM
      };
    });
  }

  function formatBreakdown(breakdown) {
    if (!breakdown.length) return '0 бухт';
    return breakdown.map(b => `${b.count} × ${b.lenM} м`).join(' + ');
  }

  function renderSpec() {
    const box = document.getElementById('specCards');
    const selMode = document.getElementById('selCoilMode');
    const inpReserve = document.getElementById('inpCoilReserve');
    const prefs = loadCoilPrefs();
    if (selMode && selMode.dataset.init !== '1') {
      selMode.value = prefs.mode;
      selMode.dataset.init = '1';
    }
    if (inpReserve && inpReserve.dataset.init !== '1') {
      inpReserve.value = String(prefs.reserveM);
      inpReserve.dataset.init = '1';
    }

    const mode = selMode ? selMode.value : prefs.mode;
    const reserveM = Math.max(0, parseFloat(inpReserve ? inpReserve.value : String(prefs.reserveM)) || 0);
    const items = buildSpecItems(reserveM);
    const rv = state.lastRevitSpec;

    if (!items.length) {
      box.innerHTML = '<div class="muted">Нет данных — выполните расчёт контуров.</div>';
      return;
    }

    const sizes = parseCoilSizes(mode);
    const plan = packCoils(items, sizes);
    const netTotalM = items.reduce((s, x) => s + x.baseLenM, 0);
    const cutTotalM = items.reduce((s, x) => s + x.cutLengthM, 0);
    const reserveTotalM = reserveM * items.length;
    const dia = state.settings?.pipeOuterDiameterMm || 16;
    const wall = state.settings?.pipeWallThicknessMm || wallThicknessForDia(dia);
    const pipeLabel = `Ø${dia}×${wall}`;

    // Подсказка, если комбинированный раскрой 100/200/400 м заметно дешевле текущего выбора.
    let tipHtml = '';
    if (sizes.length === 1 && !plan.oversized.length) {
      const alt = packCoils(items, [400, 200, 100]);
      if (alt.oversized.length === 0 && alt.purchasedM < plan.purchasedM - 20) {
        tipHtml = `<div class="spec-tip">Совет: комбинированная закупка <b>${formatBreakdown(alt.breakdown)}</b> (${alt.purchasedM.toFixed(0)} м) сэкономит <b>${(plan.purchasedM - alt.purchasedM).toFixed(0)} м</b> трубы (переключите «Бухта» → «Авто: 100 + 200 + 400 м»).</div>`;
      }
    }

    let warnHtml = '';
    if (plan.oversized.length > 0) {
      const names = plan.oversized.map(o => `${escapeHtml(o.roomName)} #${o.circuitIndex + 1} (${o.cutLengthM.toFixed(1)} м)`).join(', ');
      warnHtml = `<div class="spec-warn">⚠ Контуры длиннее максимальной выбранной бухты (${sizes[0]} м): <b>${names}</b>. Выберите бухту длиннее или разделите контур.</div>`;
    }

    const kpiHtml = `
      <div class="spec-kpi-grid">
        <div class="spec-kpi">
          <span class="spec-kpi-label">Чистая длина контуров</span>
          <span class="spec-kpi-value">${netTotalM.toFixed(1)} м</span>
          <span class="spec-kpi-sub">${items.length} конт. · труба ${pipeLabel}</span>
        </div>
        <div class="spec-kpi">
          <span class="spec-kpi-label">К нарезке (с запасом)</span>
          <span class="spec-kpi-value">${cutTotalM.toFixed(1)} м</span>
          <span class="spec-kpi-sub">+${reserveTotalM.toFixed(1)} м (по ${reserveM.toFixed(1)} м на контур)</span>
        </div>
        <div class="spec-kpi accent">
          <span class="spec-kpi-label">К покупке (${plan.coils.length} бухт)</span>
          <span class="spec-kpi-value">${formatBreakdown(plan.breakdown)}</span>
          <span class="spec-kpi-sub">Всего в бухтах: ${plan.purchasedM.toFixed(0)} м</span>
        </div>
        <div class="spec-kpi">
          <span class="spec-kpi-label">Остаток / отход</span>
          <span class="spec-kpi-value">${plan.wasteM.toFixed(1)} м</span>
          <span class="spec-kpi-sub">${plan.wastePct.toFixed(1)} % от закупаемого метража</span>
        </div>
      </div>`;

    let coilsHtml = '';
    if (plan.coils.length > 0) {
      const rows = plan.coils.map(c => {
        const segs = c.items.map((it, idx) => {
          const pct = (it.cutLengthM / c.lengthM) * 100;
          const color = COIL_COLORS[(c.number * 3 + idx) % COIL_COLORS.length];
          const label = pct >= 14 ? `${escapeHtml(it.roomName)} #${it.circuitIndex + 1} · ${it.cutLengthM.toFixed(1)} м` : (pct >= 7 ? `${it.cutLengthM.toFixed(0)} м` : '');
          const title = `${it.collectorId} · ${it.roomName} #${it.circuitIndex + 1}: ${it.baseLenM.toFixed(2)} м + запас ${it.reserveM.toFixed(1)} м = ${it.cutLengthM.toFixed(2)} м`;
          return `<div class="coil-seg" style="width:${pct.toFixed(3)}%;background:${color};" title="${escapeHtml(title)}">${label}</div>`;
        }).join('');
        const remPct = (c.remainingM / c.lengthM) * 100;
        const wasteSeg = remPct > 0.2
          ? `<div class="coil-waste" style="width:${remPct.toFixed(3)}%;" title="Остаток бухты: ${c.remainingM.toFixed(2)} м">${remPct >= 10 ? c.remainingM.toFixed(1) + ' м' : ''}</div>`
          : '';
        const legend = c.items.map(it => `${escapeHtml(it.roomName)} #${it.circuitIndex + 1} (${it.cutLengthM.toFixed(1)} м)`).join(' · ');
        return `
          <div class="coil-item">
            <div class="coil-head">
              <b>Бухта ${c.number} · ${c.lengthM} м</b>
              <span>Использовано ${c.usedM.toFixed(1)} м · остаток ${c.remainingM.toFixed(1)} м</span>
            </div>
            <div class="coil-bar">${segs}${wasteSeg}</div>
            <div class="coil-legend">${legend}</div>
          </div>`;
      }).join('');
      coilsHtml = `<div class="spec-card"><h3>Карта раскроя бухт</h3><div class="coil-list">${rows}</div></div>`;
    }

    const sortedItems = items.slice().sort((a, b) => {
      const ca = plan.assignment.get(a.key) || 9999;
      const cb = plan.assignment.get(b.key) || 9999;
      return ca - cb || a.collectorId.localeCompare(b.collectorId) || a.roomName.localeCompare(b.roomName) || a.circuitIndex - b.circuitIndex;
    });

    const tableRows = sortedItems.map(it => {
      const coilNo = plan.assignment.get(it.key);
      const badge = coilNo
        ? `<span class="coil-badge">Бухта ${coilNo}</span>`
        : `<span class="coil-badge over">&gt; бухты</span>`;
      return `
        <tr>
          <td class="ctr">${escapeHtml(it.collectorId)}</td>
          <td>${escapeHtml(it.roomName)}</td>
          <td class="num">#${it.circuitIndex + 1}</td>
          <td class="num">${Math.round(it.pitchMm)}</td>
          <td class="num">${it.baseLenM.toFixed(2)}</td>
          <td class="num">${it.reserveM.toFixed(1)}</td>
          <td class="num"><b>${it.cutLengthM.toFixed(2)}</b></td>
          <td class="ctr">${badge}</td>
        </tr>`;
    }).join('');

    const tableHtml = `
      <div class="spec-card">
        <h3>Ведомость контуров (цельная труба ${pipeLabel})</h3>
        <div class="spec-table-wrap">
          <table class="data-table">
            <thead>
              <tr>
                <th class="ctr">Колл.</th>
                <th>Помещение</th>
                <th class="num">Контур</th>
                <th class="num">Шаг, мм</th>
                <th class="num">Длина, м</th>
                <th class="num">Запас, м</th>
                <th class="num">К нарезке, м</th>
                <th class="ctr">Бухта</th>
              </tr>
            </thead>
            <tbody>${tableRows}</tbody>
          </table>
        </div>
      </div>`;

    let revitHtml = '';
    if (rv && rv.pipeCount > 0) {
      const totalFact = rv.pipeLengthM + rv.elbowsAdskM + rv.uTurnsAdskM + (rv.sBendsAdskM || 0);
      const diffM = totalFact - netTotalM;
      revitHtml = `
        <details class="spec-details">
          <summary>Техническая сверка с построенной моделью Revit (${totalFact.toFixed(2)} м)</summary>
          <div class="spec-row"><span>Расчётная чистая длина контуров</span><b>${netTotalM.toFixed(2)} м</b></div>
          <div class="spec-row"><span>Фактическая суммарная длина в модели Revit</span><b>${totalFact.toFixed(2)} м</b></div>
          <div class="spec-row total"><span>Расхождение</span><b>${diffM >= 0 ? '+' : ''}${diffM.toFixed(2)} м</b></div>
        </details>`;
    }

    box.innerHTML = kpiHtml + warnHtml + tipHtml + coilsHtml + tableHtml + revitHtml;
  }

  function exportSpecCsv() {
    const selMode = document.getElementById('selCoilMode');
    const inpReserve = document.getElementById('inpCoilReserve');
    const mode = selMode ? selMode.value : '200';
    const reserveM = Math.max(0, parseFloat(inpReserve ? inpReserve.value : '2') || 0);
    const items = buildSpecItems(reserveM);
    if (!items.length) return;
    const plan = packCoils(items, parseCoilSizes(mode));
    const header = 'Бухта;Длина_бухты_м;Коллектор;Помещение;Контур;Шаг_мм;Длина_м;Запас_м;К_нарезке_м';
    const rows = items.slice().sort((a, b) => (plan.assignment.get(a.key) || 9999) - (plan.assignment.get(b.key) || 9999)).map(it => {
      const coilNo = plan.assignment.get(it.key) || 0;
      const coilObj = plan.coils.find(c => c.number === coilNo);
      return [coilNo || 'ОШИБКА', coilObj ? coilObj.lengthM : '', it.collectorId, it.roomName, it.circuitIndex + 1, Math.round(it.pitchMm), it.baseLenM.toFixed(2), it.reserveM.toFixed(1), it.cutLengthM.toFixed(2)].map(csvCell).join(';');
    });
    const summary = ['', `ИТОГО К ПОКУПКЕ;${formatBreakdown(plan.breakdown)};Всего м;${plan.purchasedM.toFixed(0)};Остаток м;${plan.wasteM.toFixed(1)};Отход %;${plan.wastePct.toFixed(1)}`];
    const blob = new Blob(['\uFEFF' + [header, ...rows, ...summary].join('\r\n')], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = 'smartcon_floor_heating_coils.csv';
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  function exportCsv() {
    const list = state.lastCompute?.hydraulics || [];
    if (!list.length) return;
    const colById = new Map((state.settings?.collectors || []).map(c => [String(c.collectorId || '').toUpperCase(), c]));
    const header = 'Коллектор;Теплоноситель;Помещение;Контур;Длина_м;Q_Вт;dT_K;G_кгч;G_лмин;v_мс;Re;Режим;R_Пам;dP_лин_кПа;SumZeta;dP_мест_кПа;dP_клап_кПа;dP_общ_кПа;Kv_предн';
    const rows = list.map(h => {
      const room = state.rooms.find(r => r.roomId === h.roomId);
      const col = colById.get(String(h.collectorId || '').toUpperCase());
      const hcMeta = HEAT_CARRIERS.find(x => x.id === (col?.heatCarrier || 'Water')) || HEAT_CARRIERS[0];
      return [h.collectorId, hcMeta.label, room ? room.name : h.roomId, h.circuitIndex + 1, h.totalLengthM, h.heatLoadWatts, h.deltaTC, h.massFlowKgH, h.flowRateLpm, h.velocityMs, h.reynolds, h.flowRegime, h.linearLossPaPerM, h.linearPressureDropKpa, h.sumZeta, h.localPressureDropKpa, h.valvePressureDropKpa, h.totalPressureDropKpa, h.recommendedKv].map(csvCell).join(';');
    });
    const blob = new Blob(['\uFEFF' + [header, ...rows].join('\r\n')], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = 'smartcon_floor_heating_hydraulics.csv';
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  async function runButtonAction(btn, fn) {
    btn.disabled = true;
    try { await fn(); } finally { btn.disabled = false; }
  }

  document.querySelectorAll('#mainTabs .tab').forEach(btn => {
    btn.addEventListener('click', () => {
      document.querySelectorAll('#mainTabs .tab').forEach(b => b.classList.remove('active'));
      document.querySelectorAll('.tab-pane').forEach(p => p.classList.remove('active'));
      btn.classList.add('active');
      document.getElementById('pane-' + btn.dataset.tab).classList.add('active');
      if (btn.dataset.tab === 'plan') viewer.fitView();
      if (btn.dataset.tab === 'pie') renderPieEditor();
      if (btn.dataset.tab === 'piping') renderPipingSettings();
    });
  });

  document.querySelectorAll('#routingModeSwitch button').forEach(b => {
    b.addEventListener('click', () => {
      state.settings.routingMode = b.dataset.mode;
      syncGlobalInputs();
      renderPieEditor();
      scheduleCompute();
    });
  });

  document.getElementById('modalBtnOk').onclick = () => {
    document.getElementById('resultModal').style.display = 'none';
  };
  document.getElementById('modalBtnSpec').onclick = () => {
    document.getElementById('resultModal').style.display = 'none';
    const specTab = document.querySelector('#mainTabs .tab[data-tab="spec"]');
    if (specTab) specTab.click();
  };
  document.getElementById('resultModal').addEventListener('click', (e) => {
    if (e.target.id === 'resultModal') e.currentTarget.style.display = 'none';
  });

  document.getElementById('btnLicenseBadge').onclick = () => openLicenseModal();
  document.getElementById('btnLicClose').onclick = () => {
    document.getElementById('licenseModal').style.display = 'none';
  };
  document.getElementById('btnLicCloseX').onclick = () => {
    document.getElementById('licenseModal').style.display = 'none';
  };
  document.getElementById('licenseModal').addEventListener('click', (e) => {
    if (e.target.id === 'licenseModal') e.currentTarget.style.display = 'none';
  });
  document.getElementById('btnLicCopyRequest').onclick = (e) => runButtonAction(e.currentTarget, () => refreshLicenseRequestCode(true));
  document.getElementById('btnLicOpenTelegram').onclick = () => {
    bridge('opentelegram').catch(() => {});
  };
  document.getElementById('btnLicActivate').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    const code = (document.getElementById('licCodeInput').value || '').trim();
    if (!code) {
      showLicMsg('Вставьте ключ лицензии, начинающийся с SC-LIC-.', false);
      return;
    }
    showLicMsg('', false);
    try {
      const r = await bridge('licenseActivate', null, { licenseCode: code });
      if (r.licenseStatus) state.license = r.licenseStatus;
      syncLicenseUi();
      renderLicenseModalStatus();
      showLicMsg('Лицензия успешно активирована! Теперь можно строить модель в Revit.', true);
      scheduleCompute(40);
    } catch (err) {
      renderLicenseModalStatus(err.errorCode, err.message);
      showLicMsg(humanizeLicenseError(err.errorCode, err.message), false);
    }
  });

  ['chkTransits', 'chkLoops', 'chkLabels', 'chkThermalMap'].forEach(id => {
    document.getElementById(id).addEventListener('change', syncViewer);
  });

  document.getElementById('selPipeDia').onchange = (e) => {
    const d = parseFloat(e.target.value);
    state.settings.pipeOuterDiameterMm = d;
    state.settings.pipeWallThicknessMm = wallThicknessForDia(d);
    (state.settings.collectors || []).forEach(c => {
      c.spanMm = calcSpanFromCircuits(c.maxCircuits || 12, c.portPitchMm || 50, d);
    });
    renderPipingSettings();
    renderPiePreview();
    syncViewer();
    scheduleCompute();
  };
  document.getElementById('selRevitPipeType').onchange = (e) => {
    state.settings.pipeTypeName = e.target.value || '';
    state.settings.revitPipingConfigured = true;
    renderPipingSettings();
  };
  document.getElementById('selRevitSupplySystem').onchange = (e) => {
    state.settings.pipingSystemTypeName = e.target.value || '';
    state.settings.revitPipingConfigured = true;
    renderPipingSettings();
  };
  document.getElementById('selRevitReturnSystem').onchange = (e) => {
    state.settings.returnPipingSystemTypeName = e.target.value || '';
    state.settings.revitPipingConfigured = true;
    renderPipingSettings();
  };
  document.getElementById('inpRevitElevOffset').onchange = (e) => {
    state.settings.elevationOffsetMm = Math.max(-500, Math.min(1000, parseNumOr(e.target.value, 50)));
    state.settings.revitPipingConfigured = true;
    renderPipingSettings();
  };
  document.getElementById('btnPipingCancel').onclick = () => {
    document.getElementById('pipingConfirmModal').style.display = 'none';
  };
  document.getElementById('pipingConfirmModal').addEventListener('click', (e) => {
    if (e.target.id === 'pipingConfirmModal') e.currentTarget.style.display = 'none';
  });
  document.getElementById('btnPipingConfirmBuild').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    const s = state.settings;
    if (!s) return;
    s.pipeTypeName = document.getElementById('modalPipeType').value || '';
    s.pipingSystemTypeName = document.getElementById('modalSupplySystem').value || '';
    s.returnPipingSystemTypeName = document.getElementById('modalReturnSystem').value || '';
    s.elevationOffsetMm = Math.max(-500, Math.min(1000, parseNumOr(document.getElementById('modalElevOffset').value, 50)));
    s.revitPipingConfigured = true;
    document.getElementById('pipingConfirmModal').style.display = 'none';
    renderPipingSettings();
    await executeBuildInRevit();
  });
  document.getElementById('inpMaxLoop').onchange = (e) => { state.settings.maxLoopLengthMm = (parseFloat(e.target.value) || 100) * 1000; scheduleCompute(); };
  document.getElementById('selThermalMethod').onchange = (e) => { state.settings.thermalMethod = e.target.value; syncGlobalInputs(); scheduleCompute(); };
  document.getElementById('inpElevShift').onchange = (e) => { state.settings.elevationShiftMm = Math.max(35, parseFloat(e.target.value) || 100); updatePipingTransitElevCaption(); scheduleCompute(); };
  document.getElementById('chkLimitDp').onchange = (e) => {
    state.settings.limitLoopByPressureDrop = e.target.checked;
    document.getElementById('inpMaxDp').disabled = !e.target.checked;
    scheduleCompute();
  };
  document.getElementById('inpMaxDp').onchange = (e) => {
    state.settings.maxLoopPressureDropKpa = Math.max(5, Math.min(60, parseFloat(e.target.value) || 20));
    scheduleCompute();
  };
  document.getElementById('chkWallPenetration').onchange = (e) => { state.settings.allowWallPenetrationFallback = e.target.checked; scheduleCompute(); };

  if (window.FloorPieEditor) {
    window.FloorPieEditor.init({
      getSettings: () => state.settings,
      onChange: () => scheduleCompute()
    });
  }

  document.getElementById('btnAutoPitchAll').onclick = () => {
    state.rooms.forEach(r => {
      const rs = ensureRoomSetting(r.roomId);
      if (rs.isHeated) rs.autoPitch = true;
    });
    renderRoomsTable();
    renderInspector();
    scheduleCompute();
  };
  document.getElementById('btnApplyNorms').onclick = () => {
    state.rooms.forEach(r => {
      const rs = ensureRoomSetting(r.roomId);
      const kind = classifyRoomName(r.name);
      const m = OCCUPANCY_META[kind] || OCCUPANCY_META.Permanent;
      const preset = state.coveringPresets.find(p => p.id === rs.coveringPresetId);
      rs.occupancyKind = kind;
      rs.isHeated = m.heated;
      rs.heatLossMode = 'SpecificWPerM2';
      rs.heatLossValue = m.q;
      rs.indoorTempC = m.tAir;
      rs.maxSurfaceTempC = preset ? Math.min(m.tFloor, preset.defaultMaxSurfaceTempC) : m.tFloor;
      rs.autoPitch = true;
    });
    renderRoomsTable();
    renderInspector();
    scheduleCompute();
  };
  document.getElementById('btnApply80').onclick = () => { state.rooms.forEach(r => { const rs = ensureRoomSetting(r.roomId); if (rs.isHeated) { rs.heatLossMode = 'SpecificWPerM2'; rs.heatLossValue = 80; } }); renderRoomsTable(); scheduleCompute(); };
  document.getElementById('btnApplyPitch150').onclick = () => { state.rooms.forEach(r => { const rs = ensureRoomSetting(r.roomId); if (rs.isHeated) { rs.autoPitch = false; rs.pitchMm = 150; } }); renderRoomsTable(); renderInspector(); scheduleCompute(); };
  document.getElementById('btnApplyPitch200').onclick = () => { state.rooms.forEach(r => { const rs = ensureRoomSetting(r.roomId); if (rs.isHeated) { rs.autoPitch = false; rs.pitchMm = 200; } }); renderRoomsTable(); renderInspector(); scheduleCompute(); };

  document.getElementById('btnFitView').onclick = () => viewer.fitView();
  document.getElementById('btnAnimate').onclick = () => {
    if (viewer.animating) viewer.stopAnimation();
    else viewer.playBuildAnimation();
  };
  function deleteExclusion(roomId, exclId) {
    const rs = state.settings?.rooms?.[roomId];
    if (!rs || !Array.isArray(rs.manualExclusions)) return;
    rs.manualExclusions = rs.manualExclusions.filter(x => x.id !== exclId);
    if (state.selectedExclusion && state.selectedExclusion.id === exclId) state.selectedExclusion = null;
    renderInspector();
    syncViewer();
    scheduleCompute(30, { suppressAnim: true, silent: true });
  }

  document.getElementById('btnAddCollector').onclick = () => setPlacingMode(!state.placingCollector);
  const btnAddExcl = document.getElementById('btnAddExclusion');
  if (btnAddExcl) btnAddExcl.onclick = () => setExclusionMode(!state.addingExclusion);
  document.getElementById('btnTheme').onclick = () => {
    const cur = document.documentElement.getAttribute('data-theme');
    document.documentElement.setAttribute('data-theme', cur === 'dark' ? 'light' : 'dark');
    renderPiePreview();
    syncViewer();
  };
  document.getElementById('btnExportCsv').onclick = exportCsv;
  document.getElementById('btnExportSpecCsv').onclick = exportSpecCsv;
  document.getElementById('selCoilMode').onchange = (e) => {
    const reserveM = Math.max(0, parseFloat(document.getElementById('inpCoilReserve').value) || 0);
    saveCoilPrefs(e.target.value, reserveM);
    renderSpec();
  };
  document.getElementById('inpCoilReserve').onchange = (e) => {
    const reserveM = Math.max(0, Math.min(20, parseFloat(e.target.value) || 0));
    e.target.value = String(reserveM);
    saveCoilPrefs(document.getElementById('selCoilMode').value, reserveM);
    renderSpec();
  };

  document.getElementById('btnSave').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    try {
      const r = await bridge('save', state.settings);
      setStatus(r.message || 'Сохранено в проекте', 'ok');
    } catch (err) { setStatus(err.message, 'err'); }
  });
  document.getElementById('btnExportJson').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    try {
      const r = await bridge('exportJson', state.settings);
      setStatus('JSON: ' + (r.message || 'сохранён'), 'ok');
    } catch (err) { setStatus(err.message, 'err'); }
  });
  document.getElementById('btnRepick').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    try {
      setStatus('Выбор в Revit…', '');
      const r = await bridge('repick');
      if (r.initPayload) applyInit(r.initPayload);
    } catch (err) { setStatus(err.message, 'err'); }
  });
  document.getElementById('btnPickCollector').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    try {
      setStatus('Выберите коллектор в Revit…', '');
      const r = await bridge('pickCollector');
      const col = r.collectorPayload;
      if (!col) {
        setStatus(r.message || 'Выбор коллектора отменён', 'warn');
        return;
      }
      // Ширину створа всегда считаем от числа контуров, а не от физической ширины шкафа семейства.
      col.spanMm = calcSpanFromCircuits(col.maxCircuits || 12, col.portPitchMm || 50, state.settings.pipeOuterDiameterMm);
      // Если коллектор с таким LinkedElementId уже добавлен — обновляем его, иначе добавляем (или заменяем пустой C1).
      const cols = state.settings.collectors;
      const existing = cols.find(c => c.linkedElementId && c.linkedElementId === col.linkedElementId);
      if (existing) {
        Object.assign(existing, col, {
          collectorId: existing.collectorId,
          supplyTempC: existing.supplyTempC,
          returnTempC: existing.returnTempC,
          loopValveKv: existing.loopValveKv,
          heatCarrier: existing.heatCarrier || 'Water'
        });
        state.selectedCollectorId = existing.collectorId;
      } else {
        const cid = nextFreeCollectorId();
        col.collectorId = cid;
        col.supplyTempC = parseNumOr(col.supplyTempC, 42);
        col.returnTempC = parseNumOr(col.returnTempC, 35);
        col.loopValveKv = parseNumOr(col.loopValveKv, 1.2);
        col.heatCarrier = col.heatCarrier || 'Water';
        cols.push(col);
        state.selectedCollectorId = cid;
      }
      setPlacingMode(false);
      renderCollectors();
      syncViewer();
      setStatus(r.message || 'Коллектор привязан', 'ok');
      scheduleCompute(40);
    } catch (err) { setStatus(err.message, 'err'); }
  });
  document.getElementById('btnClearRevit').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    try {
      const r = await bridge('clear');
      state.lastRevitSpec = null;
      renderSpec();
      syncBuildButtonLabel();
      setStatus(r.message || 'Очищено', 'ok');
      showResultModal({
        title: 'Модель очищена',
        badge: 'Очищено',
        badgeKind: 'ok',
        html: `<p>${escapeHtml(r.message || 'Сгенерированные элементы тёплого пола удалены из модели Revit.')}</p>`,
        showSpec: false
      });
    } catch (err) { setStatus(err.message, 'err'); }
  });
  let buildInFlight = false;

  async function executeBuildInRevit() {
    if (buildInFlight) return;
    buildInFlight = true;
    const buildBtn = document.getElementById('btnBuildRevit');
    if (buildBtn) buildBtn.disabled = true;
    if (state.computeTimer) { clearTimeout(state.computeTimer); state.computeTimer = null; }
    computeSeq++;
    setStatus('Построение в Revit…', '');
    setBusyIndicator(true, 'Построение труб и фитингов в Revit…');
    try {
      const r = await bridge('build', state.settings);
      setBusyIndicator(false);
      const c = r.computePayload;
      state.settings.revitPipingConfigured = true;
      state.suppressNextAutoAnim = true;
      applyComputeResult(c);
      renderPipingSettings();
      const rv = c?.revitSpec;
      const sp = c?.specTotals;
      const totalFact = rv ? (rv.pipeLengthM + rv.elbowsAdskM + rv.uTurnsAdskM + (rv.sBendsAdskM || 0)) : 0;
      const missingQtyWarn = rv && rv.missingAdskQuantityCount > 0
        ? `<div class="piping-hint warn" style="margin-top:8px;">⚠ У ${rv.missingAdskQuantityCount} фитингов отсутствует параметр <b>ADSK_Количество</b>${rv.usedAnalyticalFallback ? ' — применена аналитическая оценка длин' : ''}. Для точного учёта выберите «Авто — SmartCon_ТП_PEX» на вкладке «Трубы и системы».</div>`
        : '';
      showResultModal({
        title: rv && rv.pipeCount > 0 ? 'Построение в Revit завершено' : 'Модель не построена',
        badge: rv && rv.pipeCount > 0 ? 'Готово' : 'Замечания',
        badgeKind: rv && rv.pipeCount > 0 ? 'ok' : 'warn',
        html: `
          <p>${escapeHtml(c?.statusMessage || r.message || '')}</p>
          ${rv && rv.pipeCount > 0 ? `
            <div class="modal-grid">
              <div class="modal-stat"><span>Трубы</span><b>${rv.pipeCount} шт. · ${rv.pipeLengthM.toFixed(1)} м</b></div>
              <div class="modal-stat"><span>Отводы</span><b>${rv.elbowCount} шт. · ${rv.elbowsAdskM.toFixed(1)} м</b></div>
              <div class="modal-stat"><span>U-калачи</span><b>${rv.uTurnCount} шт. · ${rv.uTurnsAdskM.toFixed(1)} м</b></div>
            </div>
            <div class="kv-line"><span>Итого по Revit (ADSK_Количество):</span><b>${totalFact.toFixed(2)} м</b></div>
            ${sp ? `<div class="kv-line"><span>Итого по предрасчёту:</span><b>${sp.totalM.toFixed(2)} м</b></div>` : ''}
            ${missingQtyWarn}
          ` : ''}`,
        showSpec: Boolean(rv && rv.pipeCount > 0)
      });
    } catch (err) {
      setBusyIndicator(false);
      if (err && err.errorCode && err.errorCode.startsWith('LICENSE_')) {
        openLicenseModal(err.errorCode, err.message);
        setStatus('Требуется лицензия для построения в Revit', 'warn');
        return;
      }
      setStatus('Ошибка: ' + err.message, 'err');
    } finally {
      buildInFlight = false;
      if (buildBtn) buildBtn.disabled = false;
    }
  }

  document.getElementById('btnBuildRevit').onclick = (e) => runButtonAction(e.currentTarget, async () => {
    if (state.license && state.license.supportsLicensing && !state.license.active) {
      openLicenseModal(state.license.error, state.license.detail);
      return;
    }
    if (state.settings && !state.settings.revitPipingConfigured) {
      openPipingConfirmModal();
      return;
    }
    await executeBuildInRevit();
  });

  enableResizableColumns(document.getElementById('roomsTable'));
  enableResizableColumns(document.getElementById('hydroTable'));

  window.addEventListener('keydown', (e) => {
    const tag = (document.activeElement?.tagName || '').toUpperCase();
    if ((e.key === 'f' || e.key === 'F') && tag !== 'INPUT' && tag !== 'SELECT' && tag !== 'TEXTAREA') {
      viewer.fitView();
    } else if (e.key === 'Escape' && (state.placingCollector || state.addingExclusion)) {
      if (state.placingCollector) setPlacingMode(false);
      if (state.addingExclusion) setExclusionMode(false);
    } else if ((e.key === 'Delete' || e.key === 'Backspace') && state.selectedExclusion && tag !== 'INPUT' && tag !== 'SELECT' && tag !== 'TEXTAREA') {
      e.preventDefault();
      deleteExclusion(state.selectedExclusion.roomId, state.selectedExclusion.id);
    }
  });

  (async function boot() {
    try {
      const r = await bridge('init');
      applyInit(r.initPayload);
      // Показываем WebView2 только после рендера SVG-плана, чтобы убрать чёрный экран.
      requestAnimationFrame(() => bridge('ready').catch(() => {}));
    } catch (err) {
      setStatus('Ошибка инициализации: ' + err.message, 'err');
      bridge('ready').catch(() => {});
    }
  })();
})();
