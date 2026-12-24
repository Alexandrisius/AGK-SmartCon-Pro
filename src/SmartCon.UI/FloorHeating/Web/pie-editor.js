/**
 * Интерактивный редактор и SVG-визуализатор конструкции «Пирог тёплого пола»
 * (послойная модель Valtec 6.3 + СП 61.13330 + прокладка транзитов в 1 и 2 слоях).
 */
window.FloorPieEditor = (() => {
  'use strict';

  /** Типовые конструкции пирога тёплого пола для быстрого выбора в 1 клик. */
  const PIE_PRESETS = [
    {
      id: 'interfloor',
      label: 'Межэтажное перекрытие',
      desc: 'ЦПС 45 мм + ЭППС 50 мм + Ж/Б 160 мм',
      pie: {
        screedAbovePipeMm: 45,
        screedLambda: 1.2,
        extraLayersAbove: [],
        layersBelow: [
          { name: 'ЭППС (пеноплекс)', thicknessMm: 50, lambda: 0.035 },
          { name: 'Ж/б плита перекрытия', thicknessMm: 160, lambda: 1.69 }
        ],
        isOnGround: false,
        groundZone: 1,
        belowTempC: 18,
        transitInsulation: 'PeFoam6mm',
        dualLayerTransitInsulAboveMm: 30
      }
    },
    {
      id: 'cold_basement',
      label: 'Над холодным подвалом',
      desc: 'ЦПС 50 мм + ЭППС 100 мм + Ж/Б 200 мм (t⁻ = +5 °C)',
      pie: {
        screedAbovePipeMm: 50,
        screedLambda: 1.4,
        extraLayersAbove: [],
        layersBelow: [
          { name: 'ЭППС (пеноплекс)', thicknessMm: 100, lambda: 0.035 },
          { name: 'Ж/б плита перекрытия', thicknessMm: 200, lambda: 1.69 }
        ],
        isOnGround: false,
        groundZone: 1,
        belowTempC: 5,
        transitInsulation: 'PeFoam6mm',
        dualLayerTransitInsulAboveMm: 50
      }
    },
    {
      id: 'on_ground',
      label: 'Пол по грунту',
      desc: 'Бетон 55 мм + ЭППС 100 мм + подбетонка 80 мм',
      pie: {
        screedAbovePipeMm: 55,
        screedLambda: 1.51,
        extraLayersAbove: [],
        layersBelow: [
          { name: 'ЭППС (пеноплекс)', thicknessMm: 100, lambda: 0.035 },
          { name: 'Черновая стяжка (подбетонка)', thicknessMm: 80, lambda: 1.51 }
        ],
        isOnGround: true,
        groundZone: 1,
        belowTempC: -15,
        transitInsulation: 'PeFoam6mm',
        dualLayerTransitInsulAboveMm: 50
      }
    },
    {
      id: 'semidry',
      label: 'Полусухая стяжка',
      desc: 'Полусухая 55 мм (λ=0.93) + ЭППС 50 мм + Ж/Б',
      pie: {
        screedAbovePipeMm: 55,
        screedLambda: 0.93,
        extraLayersAbove: [],
        layersBelow: [
          { name: 'ЭППС (пеноплекс)', thicknessMm: 50, lambda: 0.035 },
          { name: 'Ж/б плита перекрытия', thicknessMm: 160, lambda: 1.69 }
        ],
        isOnGround: false,
        groundZone: 1,
        belowTempC: 18,
        transitInsulation: 'PeFoam6mm',
        dualLayerTransitInsulAboveMm: 30
      }
    }
  ];

  /** Справочник типовых материалов стяжки (λ, Вт/(м·°C)). */
  const SCREED_TYPES = [
    { label: 'ЦПС (М150–М200)', lambda: 1.2 },
    { label: 'Тяжёлый бетон', lambda: 1.51 },
    { label: 'Полусухая стяжка', lambda: 0.93 },
    { label: 'Ангидритная / гипсовая', lambda: 1.0 }
  ];

  /** Справочник дополнительных слоёв над стяжкой. */
  const MATERIALS_ABOVE = [
    { name: 'Наливной выравнивающий пол', thicknessMm: 5, lambda: 1.0 },
    { name: 'Клей плиточный', thicknessMm: 5, lambda: 0.9 },
    { name: 'Подложка под ламинат (ПЭ/ХПС)', thicknessMm: 3, lambda: 0.045 },
    { name: 'Подложка пробковая', thicknessMm: 3, lambda: 0.065 },
    { name: 'ГВЛВ (сухая стяжка)', thicknessMm: 20, lambda: 0.22 },
    { name: 'Свой слой…', thicknessMm: 10, lambda: 0.5 }
  ];

  /** Справочник материалов слоёв под трубой. */
  const MATERIALS_BELOW = [
    { name: 'ЭППС (пеноплекс)', thicknessMm: 50, lambda: 0.035 },
    { name: 'ПСБ-С-35 (пенополистирол)', thicknessMm: 50, lambda: 0.039 },
    { name: 'Минвата плотная (под стяжку)', thicknessMm: 40, lambda: 0.042 },
    { name: 'Ж/б плита перекрытия', thicknessMm: 160, lambda: 1.69 },
    { name: 'Плита пустотная (Ж/Б)', thicknessMm: 220, lambda: 1.15 },
    { name: 'Черновая стяжка (подбетонка)', thicknessMm: 80, lambda: 1.51 },
    { name: 'Керамзитобетон', thicknessMm: 100, lambda: 0.45 },
    { name: 'Деревянный настил / ОСП', thicknessMm: 22, lambda: 0.13 },
    { name: 'Свой слой…', thicknessMm: 30, lambda: 0.04 }
  ];

  /** Варианты теплоизоляции транзитных труб (соответствуют enum FhTransitInsulation). */
  const TRANSIT_INSULATIONS = [
    { id: 'None', title: 'Без изоляции', sub: 'Голая в стяжке', badge: 'Макс. прогрев' },
    { id: 'CorrugatedSleeve', title: 'Гофра ПНД', sub: '~2 мм защита', badge: 'Защита' },
    { id: 'PeFoam6mm', title: 'Энергофлекс 6 мм', sub: 'λ = 0.040', badge: 'Реком. EN 1264' },
    { id: 'PeFoam9mm', title: 'Энергофлекс 9 мм', sub: 'λ = 0.040', badge: 'Усиленная' }
  ];

  const GROUND_ZONE_TEMPS = { 2: -7, 3: 5, 4: 14 };

  let _ctx = null;

  function esc(s) {
    return String(s == null ? '' : s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;')
      .replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  }

  function clamp(v, lo, hi) { return v < lo ? lo : (v > hi ? hi : v); }

  /** Безопасно парсит вещественное число (сохраняя 0 и защищая мост WebView2 от NaN → null). */
  function parseClamped(raw, fallback, lo, hi) {
    const v = parseFloat(raw);
    if (!Number.isFinite(v)) return fallback;
    return clamp(v, lo, hi);
  }

  /** Гарантирует наличие новых полей в pie при загрузке старых настроек из ExtensibleStorage. */
  function ensurePieDefaults(pie) {
    if (!pie) return;
    if (!Array.isArray(pie.extraLayersAbove)) pie.extraLayersAbove = [];
    if (!Array.isArray(pie.layersBelow)) pie.layersBelow = [];
    if (!pie.transitInsulation) pie.transitInsulation = 'PeFoam6mm';
    if (!Number.isFinite(pie.dualLayerTransitInsulAboveMm)) pie.dualLayerTransitInsulAboveMm = 30;
  }

  /** Суммарная толщина утеплительных слоёв (λ < 0.15) под трубой, мм. */
  function getTotalInsulationBelowMm(pie) {
    return (pie.layersBelow || []).reduce((acc, l) =>
      acc + ((l.thicknessMm > 0 && l.lambda > 0 && l.lambda < 0.15) ? Number(l.thicknessMm) : 0), 0);
  }

  /**
   * Оперативный теплофизический расчёт KPI пирога (полностью повторяет Valtec 6.3 + СП 61.13330 из C#)
   * для мгновенного отклика в UI при редактировании каждого миллиметра.
   */
  function computePieKpi(settings) {
    const pie = settings.pie;
    ensurePieDefaults(pie);

    const dOuterMm = clamp(Number(settings.pipeOuterDiameterMm) || 16, 8, 32);
    const wallMm = clamp(Number(settings.pipeWallThicknessMm) || 2.2, 0.5, dOuterMm * 0.4);
    const dOuterM = dOuterMm / 1000;
    const dInnerM = Math.max(0.004, (dOuterMm - 2 * wallMm) / 1000);
    const lamPipe = Math.max(0.05, Number(settings.pipeLambda) || 0.38);
    const screedMm = Math.max(10, Number(pie.screedAbovePipeMm) || 45);
    const lamScreed = Math.max(0.1, Number(pie.screedLambda) || 1.2);
    const rCovSample = 0.010; // типовая керамическая плитка для оценки пирога

    const sumR = (arr) => (arr || []).reduce((s, l) =>
      s + ((l.thicknessMm > 0 && l.lambda > 1e-4) ? (l.thicknessMm / 1000) / l.lambda : 0), 0);
    const sumMm = (arr) => (arr || []).reduce((s, l) =>
      s + (l.thicknessMm > 0 ? Number(l.thicknessMm) : 0), 0);

    const rExtraAbove = sumR(pie.extraLayersAbove);
    const rUp = (screedMm / 1000) / lamScreed + rExtraAbove + rCovSample + 1 / 10.8;

    let rDown;
    if (pie.isOnGround) {
      const insul = (pie.layersBelow || []).reduce((s, l) =>
        s + ((l.thicknessMm > 0 && l.lambda > 1e-4 && l.lambda < 1.2) ? (l.thicknessMm / 1000) / l.lambda : 0), 0);
      rDown = 2.1 + insul;
    } else {
      rDown = sumR(pie.layersBelow) + 1 / 8.7;
    }

    const tBelow = pie.isOnGround && GROUND_ZONE_TEMPS[pie.groundZone] !== undefined
      ? GROUND_ZONE_TEMPS[pie.groundZone]
      : (Number.isFinite(pie.belowTempC) ? pie.belowTempC : 18);

    // Оценочные температуры коллектора для расчёта % потерь вниз и q_тр (берём с первого коллектора или 42/35).
    const col0 = (settings.collectors && settings.collectors[0]) || null;
    const t1 = col0 && Number.isFinite(col0.supplyTempC) ? col0.supplyTempC : 42;
    const t2 = col0 && Number.isFinite(col0.returnTempC) ? col0.returnTempC : 35;
    const tFluid = 0.5 * (t1 + t2);
    const tRoom = 20;

    // Valtec 6.3 — оценка потерь вниз в % от общего потока трубы (при шаге 200 мм).
    const rPipe = 1 / (Math.PI * 400 * dInnerM) + Math.log(dOuterM / dInnerM) / (2 * Math.PI * lamPipe);
    const pitchM = 0.20;
    const num = rDown * (tFluid - tRoom) + rUp * (tFluid - tBelow);
    const den = rUp * rDown + pitchM * rPipe * (rUp + rDown);
    const qTot = den > 1e-12 ? num / den : 0;
    const tWall = tFluid - qTot * pitchM * rPipe;
    const qUp = Math.max(0, (tWall - tRoom) / rUp);
    const qDown = Math.max(0, (tWall - tBelow) / rDown);
    const lossDownPct = (qUp + qDown) > 0.5 ? (100 * qDown / (qUp + qDown)) : 0;

    // Погонная теплоотдача транзита (1 слой в стяжке или 2 слоя внутри ЭППС).
    const isDual = settings.routingMode === 'DualLayerSubSlab';
    let rInsLin = 0;
    if (pie.transitInsulation === 'CorrugatedSleeve') {
      rInsLin = Math.log((dOuterM + 0.004) / dOuterM) / (2 * Math.PI * 0.14);
    } else if (pie.transitInsulation === 'PeFoam6mm') {
      rInsLin = Math.log((dOuterM + 0.012) / dOuterM) / (2 * Math.PI * 0.040);
    } else if (pie.transitInsulation === 'PeFoam9mm') {
      rInsLin = Math.log((dOuterM + 0.018) / dOuterM) / (2 * Math.PI * 0.040);
    }

    let rUpTr = rUp;
    let rDownTr = rDown;
    let actualInsulAboveMm = 0;
    if (isDual) {
      let rem = Math.max(0, Number(pie.dualLayerTransitInsulAboveMm) || 0);
      let rInsAbove = 0;
      for (const l of (pie.layersBelow || [])) {
        if (rem <= 0.01) break;
        if (l.thicknessMm > 0 && l.lambda > 1e-4 && l.lambda < 0.15) {
          const take = Math.min(rem, Number(l.thicknessMm));
          rInsAbove += (take / 1000) / l.lambda;
          actualInsulAboveMm += take;
          rem -= take;
        }
      }
      rUpTr = rUp + rInsAbove;
      rDownTr = Math.max(0.15, rDown - rInsAbove);
    }

    const bEff = isDual ? 0.10 : 0.07; // плотный пучок в 1 слое (70 мм) или трасса в ЭППС (100 мм)
    const gPipe = 1 / (rPipe + rInsLin);
    const gUp = bEff / rUpTr;
    const gDown = bEff / rDownTr;
    const tOuterTr = (tFluid * gPipe + tRoom * gUp + tBelow * gDown) / (gPipe + gUp + gDown);
    const qTrUpWPerM = Math.max(0, (tOuterTr - tRoom) * gUp);
    const qTrDownWPerM = Math.max(0, (tOuterTr - tBelow) * gDown);
    const tSurfAboveTransit = tRoom + (qTrUpWPerM / bEff) / 10.8;

    const totalScreedMm = screedMm + dOuterMm;
    const totalAboveSlabMm = sumMm(pie.extraLayersAbove) + totalScreedMm +
      (pie.layersBelow || []).reduce((s, l) => s + ((l.lambda < 0.8 && l.thicknessMm > 0) ? Number(l.thicknessMm) : 0), 0);
    const totalFullMm = sumMm(pie.extraLayersAbove) + totalScreedMm + sumMm(pie.layersBelow);

    return {
      totalFullMm,
      totalAboveSlabMm,
      totalScreedMm,
      rUp,
      rDown,
      lossDownPct,
      qTrUpWPerM,
      qTrDownWPerM,
      tSurfAboveTransit,
      tBelow,
      tFluid,
      isDual,
      actualInsulAboveMm,
      totalInsulBelowMm: getTotalInsulationBelowMm(pie)
    };
  }

  /** Определяет визуальный стиль (цвет и штриховку) для конструктивного слоя по его λ и имени. */
  function classifyLayerVisual(layer, isLight) {
    const name = String(layer.name || '').toLowerCase();
    const lam = Number(layer.lambda) || 0.5;
    if (lam < 0.15 || name.includes('эппс') || name.includes('пенопл') || name.includes('псб') || name.includes('ват') || name.includes('утепл')) {
      return {
        kind: 'insulation',
        fill: isLight ? '#fef3c7' : '#3a2e14',
        pattern: 'pat-eps',
        stroke: isLight ? '#d97706' : '#b45309',
        text: isLight ? '#78350f' : '#fde68a'
      };
    }
    if (lam >= 1.0 || name.includes('плит') || name.includes('бетон') || name.includes('ж/б') || name.includes('подбет')) {
      return {
        kind: 'concrete',
        fill: isLight ? '#cbd5e1' : '#263042',
        pattern: 'pat-rc',
        stroke: isLight ? '#64748b' : '#475569',
        text: isLight ? '#1e293b' : '#cbd5e1'
      };
    }
    return {
      kind: 'generic',
      fill: isLight ? '#e2e8f0' : '#2c3648',
      pattern: 'pat-hatch',
      stroke: isLight ? '#94a3b8' : '#475569',
      text: isLight ? '#334155' : '#e2e8f0'
    };
  }

  /** Генерирует интерактивный масштабируемый SVG-разрез пирога пола с трубами и транзитами. */
  function buildCrossSectionSvg(settings, kpi) {
    const pie = settings.pie;
    const isLight = document.documentElement.getAttribute('data-theme') === 'light';
    const dOuter = clamp(Number(settings.pipeOuterDiameterMm) || 16, 10, 26);
    const screedAbove = Math.max(15, Number(pie.screedAbovePipeMm) || 45);
    const screedTotal = screedAbove + dOuter;

    // Визуальные полосы сверху вниз с мягким логарифмическим/сжатым масштабированием, чтобы тонкие слои были читаемы.
    const visualLayers = [];
    visualLayers.push({
      id: 'finish',
      name: 'Чистовое покрытие',
      mm: 10,
      meta: 'по комнате',
      h: 20,
      fill: isLight ? '#dbeafe' : '#1e304a',
      pattern: 'pat-tile',
      stroke: isLight ? '#60a5fa' : '#3b82f6',
      text: isLight ? '#1e3a8a' : '#bfdbfe'
    });

    for (const l of (pie.extraLayersAbove || [])) {
      const rawMm = Number(l.thicknessMm);
      const mm = Number.isFinite(rawMm) && rawMm >= 0 ? rawMm : 5;
      const vis = classifyLayerVisual(l, isLight);
      visualLayers.push({
        id: 'extra',
        name: l.name || 'Слой',
        mm,
        meta: `λ=${Number(l.lambda).toFixed(2)}`,
        h: clamp(18 + mm * 0.55, 20, 34),
        ...vis
      });
    }

    // Стяжка с трубами тёплого пола: гарантируем чистый зазор между заголовком, выноской δ⁺ и трубами.
    const screedH = clamp(72 + (screedAbove - 35) * 0.5, 74, 102);
    visualLayers.push({
      id: 'screed',
      name: `Стяжка`,
      mm: screedTotal,
      meta: `λ=${Number(pie.screedLambda).toFixed(2)}`,
      h: screedH,
      fill: isLight ? '#e5e7eb' : '#313a4a',
      pattern: 'pat-screed',
      stroke: isLight ? '#64748b' : '#5b6b86',
      text: isLight ? '#1f2937' : '#e2e8f0'
    });

    let firstInsulIndex = -1;
    (pie.layersBelow || []).forEach((l, idx) => {
      const rawMm = Number(l.thicknessMm);
      const mm = Number.isFinite(rawMm) && rawMm >= 0 ? rawMm : 30;
      const vis = classifyLayerVisual(l, isLight);
      const isHostInsul = vis.kind === 'insulation' && firstInsulIndex < 0;
      if (isHostInsul) firstInsulIndex = visualLayers.length;
      const baseH = vis.kind === 'insulation'
        ? (isHostInsul && kpi.isDual ? clamp(64 + mm * 0.3, 66, 92) : clamp(42 + mm * 0.35, 46, 78))
        : clamp(26 + mm * 0.22, 28, 62);
      visualLayers.push({
        id: 'below_' + idx,
        name: l.name || 'Слой',
        mm,
        meta: `λ=${Number(l.lambda).toFixed(3).replace(/0+$/, '').replace(/\.$/, '')}`,
        h: baseH,
        isTransitHost: isHostInsul && kpi.isDual,
        ...vis
      });
    });

    const W = 440;
    const xL = 24;
    const xR = 352;
    const boxW = xR - xL;
    const topY = 44;
    const groundExtra = pie.isOnGround ? 36 : 26;

    let curY = topY;
    visualLayers.forEach(vl => {
      vl.y = curY;
      curY += vl.h;
    });
    const bottomY = curY;
    const H = bottomY + groundExtra + 16;

    const cAxis = isLight ? '#64748b' : '#8e9cb2';
    const cLabel = isLight ? '#0f172a' : '#e6ecf5';
    const cDim = isLight ? '#475569' : '#94a3b8';
    const cWarm = '#f97316';
    const cHot = '#ef4444';
    const cCold = '#38bdf8';
    const cAccent = '#3b82f6';

    const parts = [];
    parts.push(`<svg viewBox="0 0 ${W} ${H}" class="pie-svg" xmlns="http://www.w3.org/2000/svg">`);
    parts.push(`<defs>
      <pattern id="pat-tile" width="16" height="8" patternUnits="userSpaceOnUse">
        <path d="M0 8 H16 M8 0 V8" stroke="${isLight ? 'rgba(37,99,235,0.22)' : 'rgba(96,165,250,0.22)'}" stroke-width="1" fill="none"/>
      </pattern>
      <pattern id="pat-screed" width="14" height="14" patternUnits="userSpaceOnUse">
        <circle cx="3" cy="4" r="0.9" fill="${isLight ? 'rgba(71,85,105,0.35)' : 'rgba(203,213,225,0.22)'}"/>
        <circle cx="10" cy="10" r="1.1" fill="${isLight ? 'rgba(71,85,105,0.30)' : 'rgba(203,213,225,0.18)'}"/>
        <circle cx="11" cy="3" r="0.7" fill="${isLight ? 'rgba(71,85,105,0.25)' : 'rgba(203,213,225,0.15)'}"/>
      </pattern>
      <pattern id="pat-eps" width="12" height="12" patternUnits="userSpaceOnUse">
        <path d="M0 12 L12 0 M-3 3 L3 -3 M9 15 L15 9" stroke="${isLight ? 'rgba(217,119,6,0.34)' : 'rgba(251,191,36,0.24)'}" stroke-width="1"/>
        <path d="M0 0 L12 12 M-3 9 L3 15 M9 -3 L15 3" stroke="${isLight ? 'rgba(217,119,6,0.20)' : 'rgba(251,191,36,0.14)'}" stroke-width="0.8"/>
      </pattern>
      <pattern id="pat-rc" width="14" height="14" patternUnits="userSpaceOnUse">
        <path d="M0 14 L14 0" stroke="${isLight ? 'rgba(71,85,105,0.32)' : 'rgba(148,163,184,0.24)'}" stroke-width="1.2"/>
        <path d="M0 7 L7 0 M7 14 L14 7" stroke="${isLight ? 'rgba(71,85,105,0.18)' : 'rgba(148,163,184,0.14)'}" stroke-width="0.8" stroke-dasharray="2 2"/>
      </pattern>
      <pattern id="pat-hatch" width="10" height="10" patternUnits="userSpaceOnUse">
        <path d="M0 10 L10 0" stroke="${isLight ? 'rgba(100,116,139,0.25)' : 'rgba(148,163,184,0.2)'}" stroke-width="1"/>
      </pattern>
      <pattern id="pat-ground" width="18" height="14" patternUnits="userSpaceOnUse">
        <path d="M0 14 L7 4 L14 14 M10 9 L14 4 L18 9" stroke="${isLight ? 'rgba(120,53,15,0.35)' : 'rgba(180,130,80,0.32)'}" stroke-width="1" fill="none"/>
      </pattern>
      <radialGradient id="pipeHeatGlow" cx="50%" cy="50%" r="50%">
        <stop offset="0%" stop-color="${cWarm}" stop-opacity="0.42"/>
        <stop offset="100%" stop-color="${cWarm}" stop-opacity="0"/>
      </radialGradient>
    </defs>`);

    // Верхняя зона: воздух помещения и стрелки теплового потока вверх q+.
    parts.push(`<text x="${xL}" y="16" font-size="11" font-weight="600" fill="${cLabel}">Помещение · t_в = 20 °C</text>`);
    parts.push(`<text x="${xR}" y="16" text-anchor="end" font-size="10.5" font-weight="600" fill="${cWarm}">q⁺ вверх</text>`);
    [88, 152, 216].forEach(ax => {
      parts.push(`<path d="M${ax} ${topY - 4} Q${ax - 4} ${topY - 13} ${ax} ${topY - 22}" stroke="${cWarm}" stroke-width="1.6" fill="none" stroke-linecap="round"/>`);
      parts.push(`<path d="M${ax - 3.5} ${topY - 18} L${ax} ${topY - 24} L${ax + 3.5} ${topY - 18}" stroke="${cWarm}" stroke-width="1.5" fill="none" stroke-linecap="round" stroke-linejoin="round"/>`);
    });

    // Отрисовка каждого слоя пирога + выноски толщин справа.
    let screedLayer = null;
    visualLayers.forEach(vl => {
      if (vl.id === 'screed') screedLayer = vl;
      parts.push(`<rect x="${xL}" y="${vl.y}" width="${boxW}" height="${vl.h}" fill="${vl.fill}" stroke="${vl.stroke}" stroke-width="1"/>`);
      parts.push(`<rect x="${xL}" y="${vl.y}" width="${boxW}" height="${vl.h}" fill="url(#${vl.pattern})"/>`);

      // Подпись слоя внутри: для стяжки и хост-слоя транзитов в ЭППС оставляем правую половину свободной под трубы.
      const textY = (vl.id === 'screed' || vl.isTransitHost) ? (vl.y + 15) : (vl.y + vl.h * 0.5 + 4);
      if (vl.h >= 18) {
        const maxChars = vl.isTransitHost ? 20 : 28;
        const label = vl.name.length > maxChars ? vl.name.slice(0, maxChars - 1) + '…' : vl.name;
        parts.push(`<text x="${xL + 8}" y="${textY}" font-size="10.5" font-weight="600" fill="${vl.text}">${esc(label)}</text>`);
        if (vl.id === 'screed') {
          parts.push(`<text x="${xL + 8}" y="${vl.y + 27}" font-size="9" fill="${vl.text}" opacity="0.78">${esc(vl.meta)}</text>`);
        } else if (vl.isTransitHost) {
          parts.push(`<text x="${xL + 8}" y="${vl.y + 28}" font-size="9.5" fill="${vl.text}" opacity="0.82">${esc(vl.meta)}</text>`);
        } else if (vl.id !== 'finish') {
          parts.push(`<text x="${xR - 8}" y="${textY}" text-anchor="end" font-size="9.5" fill="${vl.text}" opacity="0.82">${esc(vl.meta)}</text>`);
        }
      }

      // Размерная выноска справа.
      const dimX = xR + 14;
      parts.push(`<line x1="${xR + 4}" y1="${vl.y}" x2="${dimX + 4}" y2="${vl.y}" stroke="${cDim}" stroke-width="0.8" opacity="0.55"/>`);
      parts.push(`<line x1="${dimX}" y1="${vl.y}" x2="${dimX}" y2="${vl.y + vl.h}" stroke="${cDim}" stroke-width="0.9" opacity="0.65"/>`);
      const dimText = vl.id === 'finish' ? '~10' : `${Math.round(vl.mm)}`;
      parts.push(`<text x="${dimX + 7}" y="${vl.y + vl.h * 0.5 + 3.5}" font-size="10" fill="${cDim}" font-variant-numeric="tabular-nums">${dimText}</text>`);
    });
    parts.push(`<line x1="${xR + 4}" y1="${bottomY}" x2="${xR + 18}" y2="${bottomY}" stroke="${cDim}" stroke-width="0.8" opacity="0.55"/>`);

    // Общая габаритная скобка справа.
    const totX = xR + 54;
    parts.push(`<line x1="${totX}" y1="${topY}" x2="${totX}" y2="${bottomY}" stroke="${cAccent}" stroke-width="1.3"/>`);
    parts.push(`<line x1="${totX - 4}" y1="${topY}" x2="${totX + 4}" y2="${topY}" stroke="${cAccent}" stroke-width="1.3"/>`);
    parts.push(`<line x1="${totX - 4}" y1="${bottomY}" x2="${totX + 4}" y2="${bottomY}" stroke="${cAccent}" stroke-width="1.3"/>`);
    const midTotY = (topY + bottomY) * 0.5;
    parts.push(`<text x="${totX + 6}" y="${midTotY - 2}" font-size="10" font-weight="700" fill="${cAccent}">H</text>`);
    parts.push(`<text x="${totX + 6}" y="${midTotY + 11}" font-size="10" font-weight="700" fill="${cAccent}" font-variant-numeric="tabular-nums">${Math.round(kpi.totalFullMm)}</text>`);

    // Трубы греющего контура (левая часть стяжки) + размер δ_ст+.
    if (screedLayer) {
      const pipeR = dOuter >= 20 ? 9.5 : 8;
      const pipeCy = screedLayer.y + screedLayer.h - pipeR - 3;
      const p1x = xL + 66;
      const p2x = xL + 138;

      // Ореол прогрева и сами греющие трубы (подача + обратка).
      [
        { x: p1x, core: cHot, tag: 't₁' },
        { x: p2x, core: '#2563eb', tag: 't₂' }
      ].forEach(p => {
        parts.push(`<circle cx="${p.x}" cy="${pipeCy}" r="${pipeR * 2.4}" fill="url(#pipeHeatGlow)"/>`);
        parts.push(`<circle cx="${p.x}" cy="${pipeCy}" r="${pipeR}" fill="${isLight ? '#e2e8f0' : '#cbd5e1'}" stroke="${isLight ? '#334155' : '#0f172a'}" stroke-width="1.5"/>`);
        parts.push(`<circle cx="${p.x}" cy="${pipeCy}" r="${pipeR * 0.56}" fill="${p.core}"/>`);
      });

      // Подпись греющих труб и размерная линия δ_ст+ (смещена в центр между трубами без наложения на левый заголовок).
      const dimScrX = xL + 102;
      const pipeTopY = pipeCy - pipeR;
      const midDimY = Math.max(screedLayer.y + 17, (screedLayer.y + pipeTopY) * 0.5);
      parts.push(`<line x1="${dimScrX}" y1="${screedLayer.y + 1}" x2="${dimScrX}" y2="${pipeTopY}" stroke="${cWarm}" stroke-width="1.1" stroke-dasharray="2 2"/>`);
      parts.push(`<line x1="${dimScrX - 4}" y1="${pipeTopY}" x2="${dimScrX + 4}" y2="${pipeTopY}" stroke="${cWarm}" stroke-width="1.1"/>`);
      parts.push(`<rect x="${dimScrX - 24}" y="${midDimY - 7}" width="48" height="14" rx="3" fill="${screedLayer.fill}" opacity="0.94"/>`);
      parts.push(`<text x="${dimScrX}" y="${midDimY + 3.2}" text-anchor="middle" font-size="9.5" font-weight="700" fill="${cWarm}">δ⁺ ${screedAbove}</text>`);
      parts.push(`<text x="${(p1x + p2x) * 0.5}" y="${screedLayer.y + screedLayer.h - 2}" text-anchor="middle" font-size="8.5" fill="${cDim}">Контур Ø${dOuter}</text>`);

      // Разделитель и отрисовка ТРАНЗИТНЫХ труб (1 слой = справа в стяжке, 2 слоя = в толще ЭППС!).
      const trX1 = xR - 92;
      const trX2 = xR - 46;
      const ins = pie.transitInsulation || 'PeFoam6mm';
      const insPad = ins === 'PeFoam9mm' ? 6.0 : ins === 'PeFoam6mm' ? 4.5 : ins === 'CorrugatedSleeve' ? 2.6 : 0;

      const drawTransitPair = (hostLayer, cy, zoneLabel) => {
        const effR = pipeR * 0.88 + insPad;
        // Плашка всегда лежит внутри границ слоя hostLayer и имеет достаточную ширину под текст.
        const pillW = Math.min(144, Math.max(106, zoneLabel.length * 5.6 + 14));
        const pillX = clamp((trX1 + trX2) * 0.5 - pillW * 0.5, xL + 148, xR - pillW - 5);
        const pillY = hostLayer.y + 4;
        const safeCy = clamp(cy, pillY + 17 + effR, hostLayer.y + hostLayer.h - effR - 3);

        [
          { x: trX1, core: cHot },
          { x: trX2, core: '#2563eb' }
        ].forEach(tp => {
          if (insPad > 0) {
            const insFill = ins === 'CorrugatedSleeve'
              ? (isLight ? '#64748b' : '#475569')
              : (isLight ? '#334155' : '#64748b');
            const insDash = ins === 'CorrugatedSleeve' ? ' stroke-dasharray="2.5 1.8"' : '';
            parts.push(`<circle cx="${tp.x}" cy="${safeCy}" r="${effR}" fill="${insFill}" fill-opacity="0.45" stroke="${insFill}" stroke-width="1.4"${insDash}/>`);
          } else {
            parts.push(`<circle cx="${tp.x}" cy="${safeCy}" r="${pipeR * 2.1}" fill="url(#pipeHeatGlow)"/>`);
          }
          parts.push(`<circle cx="${tp.x}" cy="${safeCy}" r="${pipeR * 0.88}" fill="${isLight ? '#f1f5f9' : '#cbd5e1'}" stroke="${isLight ? '#334155' : '#0f172a'}" stroke-width="1.3"/>`);
          parts.push(`<circle cx="${tp.x}" cy="${safeCy}" r="${pipeR * 0.48}" fill="${tp.core}"/>`);
        });

        parts.push(`<rect x="${pillX}" y="${pillY}" width="${pillW}" height="14" rx="4" fill="${isLight ? 'rgba(255,255,255,0.92)' : 'rgba(15,23,42,0.88)'}" stroke="${cAccent}" stroke-width="0.9"/>`);
        parts.push(`<text x="${pillX + pillW * 0.5}" y="${pillY + 10.2}" text-anchor="middle" font-size="9" font-weight="600" fill="${cAccent}">${esc(zoneLabel)}</text>`);
      };

      if (!kpi.isDual) {
        const insShort = ins === 'None' ? 'без изол.' : ins === 'CorrugatedSleeve' ? 'гофра' : ins === 'PeFoam9mm' ? 'изол. 9 мм' : 'изол. 6 мм';
        drawTransitPair(screedLayer, pipeCy, `Транзит (${insShort})`);
      } else if (firstInsulIndex >= 0) {
        const insLayer = visualLayers[firstInsulIndex];
        const ratio = clamp((kpi.actualInsulAboveMm || 0) / Math.max(10, insLayer.mm), 0.35, 0.78);
        const trCy = insLayer.y + insLayer.h * ratio;
        const lbl = kpi.actualInsulAboveMm > 0
          ? `Транзит −${Math.round(kpi.actualInsulAboveMm)} мм ЭППС`
          : 'Транзит (2-й слой)';
        drawTransitPair(insLayer, trCy, lbl);
      } else {
        drawTransitPair(screedLayer, pipeCy, 'Транзит (нет ЭППС!)');
      }
    }

    // Нижняя зона: грунт или нижележащее помещение + стрелка потерь вниз q-.
    if (pie.isOnGround) {
      parts.push(`<rect x="${xL}" y="${bottomY}" width="${boxW}" height="24" fill="${isLight ? '#efe5d8' : '#241d17'}" stroke="${isLight ? '#a16207' : '#78350f'}" stroke-width="0.8"/>`);
      parts.push(`<rect x="${xL}" y="${bottomY}" width="${boxW}" height="24" fill="url(#pat-ground)"/>`);
      parts.push(`<text x="${xL + 8}" y="${bottomY + 15.5}" font-size="10.5" font-weight="600" fill="${isLight ? '#78350f' : '#fcd34d'}">Грунт · зона ${pie.groundZone || 1} (t⁻ = ${kpi.tBelow} °C)</text>`);
    } else {
      parts.push(`<text x="${xL}" y="${bottomY + 17}" font-size="10.5" font-weight="600" fill="${cAxis}">Снизу: t⁻ = ${kpi.tBelow} °C</text>`);
    }

    const qdColor = kpi.lossDownPct > 15 ? '#ef4444' : kpi.lossDownPct > 10 ? '#f59e0b' : cCold;
    parts.push(`<text x="${xR}" y="${bottomY + (pie.isOnGround ? 38 : 17)}" text-anchor="end" font-size="10.5" font-weight="600" fill="${qdColor}">q⁻ вниз: ${kpi.lossDownPct.toFixed(1)}%</text>`);
    parts.push('</svg>');
    return parts.join('');
  }

  /** Рендерит список конструктивных слоёв с кнопками порядка, справочником и живым R = δ/λ. */
  function renderLayersBlock(containerId, layers, isAbove) {
    const box = document.getElementById(containerId);
    if (!box) return;
    box.innerHTML = '';

    if (!layers || layers.length === 0) {
      box.innerHTML = `<div class="pie-empty-layers">${isAbove
        ? 'Дополнительных слоёв над стяжкой нет (чистовое покрытие задаётся индивидуально в каждой комнате).'
        : 'Слоёв под трубой нет — добавьте утеплитель (ЭППС) и перекрытие.'}</div>`;
      return;
    }

    layers.forEach((layer, idx) => {
      const rVal = (layer.thicknessMm > 0 && layer.lambda > 1e-4)
        ? (layer.thicknessMm / 1000) / layer.lambda
        : 0;
      const row = document.createElement('div');
      row.className = 'pie-layer-row';
      row.innerHTML = `
        <input type="text" class="pie-l-name" value="${esc(layer.name)}" data-f="name" placeholder="Название слоя">
        <div class="pie-num-wrap" title="Толщина слоя, мм">
          <input type="number" step="5" min="1" max="500" value="${Number(layer.thicknessMm) || 0}" data-f="thicknessMm">
          <span>мм</span>
        </div>
        <div class="pie-num-wrap" title="Теплопроводность λ, Вт/(м·°C)">
          <input type="number" step="0.005" min="0.01" max="5" value="${Number(layer.lambda) || 0}" data-f="lambda">
          <span>λ</span>
        </div>
        <span class="pie-r-pill" title="Термическое сопротивление слоя R = δ/λ, м²·°C/Вт">R ${rVal.toFixed(2)}</span>
        <div class="pie-row-acts">
          <button type="button" class="pie-icon-btn" data-act="up" ${idx === 0 ? 'disabled' : ''} title="Поднять выше">↑</button>
          <button type="button" class="pie-icon-btn" data-act="down" ${idx === layers.length - 1 ? 'disabled' : ''} title="Опустить ниже">↓</button>
          <button type="button" class="pie-icon-btn danger" data-act="del" title="Удалить слой">✕</button>
        </div>`;

      row.querySelectorAll('input').forEach(inp => {
        inp.onchange = () => {
          const f = inp.dataset.f;
          if (f === 'name') {
            layer.name = inp.value;
          } else if (f === 'thicknessMm') {
            layer.thicknessMm = parseClamped(inp.value, 0, 0, 500);
            inp.value = String(layer.thicknessMm);
          } else if (f === 'lambda') {
            layer.lambda = parseClamped(inp.value, 0.04, 0.01, 5.0);
            inp.value = String(layer.lambda);
          }
          render();
          _ctx.onChange();
        };
      });
      row.querySelector('[data-act="up"]').onclick = () => {
        if (idx <= 0) return;
        const tmp = layers[idx - 1]; layers[idx - 1] = layers[idx]; layers[idx] = tmp;
        render(); _ctx.onChange();
      };
      row.querySelector('[data-act="down"]').onclick = () => {
        if (idx >= layers.length - 1) return;
        const tmp = layers[idx + 1]; layers[idx + 1] = layers[idx]; layers[idx] = tmp;
        render(); _ctx.onChange();
      };
      row.querySelector('[data-act="del"]').onclick = () => {
        layers.splice(idx, 1);
        render(); _ctx.onChange();
      };
      box.appendChild(row);
    });
  }

  /** Обновляет левую колонку: SVG-разрез, бейдж режима и 4 KPI-плитки. */
  function renderVisualOnly() {
    if (!_ctx) return;
    const settings = _ctx.getSettings();
    if (!settings || !settings.pie) return;
    ensurePieDefaults(settings.pie);

    const kpi = computePieKpi(settings);

    const modeBadge = document.getElementById('pieModeBadge');
    if (modeBadge) {
      modeBadge.textContent = kpi.isDual
        ? `2 слоя · транзит в ЭППС (−${Math.round(kpi.actualInsulAboveMm)} мм)`
        : '1 слой · транзит в стяжке';
      modeBadge.className = 'pie-mode-badge ' + (kpi.isDual ? 'dual' : 'single');
    }

    const svgHost = document.getElementById('pieSvgHost');
    if (svgHost) svgHost.innerHTML = buildCrossSectionSvg(settings, kpi);

    const kpiHost = document.getElementById('pieKpiGrid');
    if (kpiHost) {
      const lossCls = kpi.lossDownPct > 15 ? 'err' : kpi.lossDownPct > 10 ? 'warn' : 'ok';
      const lossNote = kpi.lossDownPct <= 10
        ? 'В норме Valtec (≤ 10%)'
        : (kpi.lossDownPct <= 15 ? 'Умеренные (рек. ≤ 10%)' : 'Высокие — добавьте ЭППС!');
      const trSub = kpi.isDual
        ? `2 слоя · над тр. ${Math.round(kpi.actualInsulAboveMm)} мм ЭППС`
        : `1 слой · t_п пучка ~${kpi.tSurfAboveTransit.toFixed(1)} °C`;
      const trCls = (!kpi.isDual && kpi.tSurfAboveTransit > 29.5) ? 'warn' : '';

      kpiHost.innerHTML = `
        <div class="pie-kpi">
          <span class="pie-kpi-label">Толщина пирога</span>
          <b class="pie-kpi-val">${Math.round(kpi.totalAboveSlabMm)} мм</b>
          <span class="pie-kpi-sub">Всего с плитой: ${Math.round(kpi.totalFullMm)} мм</span>
        </div>
        <div class="pie-kpi">
          <span class="pie-kpi-label">Сопротивление R⁺ / R⁻</span>
          <b class="pie-kpi-val">${kpi.rUp.toFixed(2)} / ${kpi.rDown.toFixed(2)}</b>
          <span class="pie-kpi-sub">м²·°C/Вт (с α⁺ и α⁻)</span>
        </div>
        <div class="pie-kpi ${lossCls}">
          <span class="pie-kpi-label">Потери тепла вниз</span>
          <b class="pie-kpi-val">${kpi.lossDownPct.toFixed(1)}%</b>
          <span class="pie-kpi-sub">${lossNote}</span>
        </div>
        <div class="pie-kpi ${trCls}">
          <span class="pie-kpi-label">Теплоотдача транзита</span>
          <b class="pie-kpi-val">${kpi.qTrUpWPerM.toFixed(1)} Вт/м</b>
          <span class="pie-kpi-sub">${trSub}</span>
        </div>`;
    }

    // Блок настройки глубины ЭППС над транзитом показываем всегда, но подсвечиваем активность в 2 слоях.
    const dualRow = document.getElementById('pieDualInsulRow');
    const dualHint = document.getElementById('pieDualInsulHint');
    if (dualRow) dualRow.classList.toggle('muted-block', !kpi.isDual);
    if (dualHint) {
      if (!kpi.isDual) {
        dualHint.textContent = 'Применяется в режиме «2 слоя» (сейчас выбран «1 слой — транзиты в стяжке»).';
      } else if (kpi.totalInsulBelowMm < (settings.pie.dualLayerTransitInsulAboveMm ?? 30)) {
        dualHint.textContent = `В пироге только ${Math.round(kpi.totalInsulBelowMm)} мм утеплителя — в расчёте учтено ${Math.round(kpi.actualInsulAboveMm)} мм.`;
      } else {
        dualHint.textContent = `Из ${Math.round(kpi.totalInsulBelowMm)} мм ЭППС: ${Math.round(kpi.actualInsulAboveMm)} мм над транзитом, ${Math.round(kpi.totalInsulBelowMm - kpi.actualInsulAboveMm)} мм под ним.`;
      }
    }
  }

  /** Полностью перерисовывает вкладку «Пирог пола». */
  function render() {
    if (!_ctx) return;
    const settings = _ctx.getSettings();
    if (!settings || !settings.pie) return;
    const pie = settings.pie;
    ensurePieDefaults(pie);

    // Стяжка и труба.
    const elScrMm = document.getElementById('inpScreedMm');
    const elScrLam = document.getElementById('inpScreedLambda');
    const elPipeLam = document.getElementById('inpPipeLambda');
    const elPipeRough = document.getElementById('inpPipeRough');
    const elDualIns = document.getElementById('inpDualTransitInsulMm');
    if (elScrMm) elScrMm.value = String(pie.screedAbovePipeMm);
    if (elScrLam) elScrLam.value = String(pie.screedLambda);
    if (elPipeLam) elPipeLam.value = String(settings.pipeLambda);
    if (elPipeRough) elPipeRough.value = String(settings.pipeRoughnessMm);
    if (elDualIns) elDualIns.value = String(pie.dualLayerTransitInsulAboveMm ?? 30);

    // Подсветка активного типа стяжки.
    document.querySelectorAll('#pieScreedChips button').forEach(btn => {
      const lam = parseFloat(btn.dataset.lambda);
      btn.classList.toggle('active', Math.abs((pie.screedLambda || 1.2) - lam) < 0.03);
    });

    // Подсветка выбранной изоляции транзитов.
    document.querySelectorAll('#pieInsulCards .pie-insul-card').forEach(card => {
      card.classList.toggle('active', card.dataset.insul === pie.transitInsulation);
    });

    // Основание: Над перекрытием / Пол по грунту.
    const onGround = !!pie.isOnGround;
    document.querySelectorAll('#pieBaseSwitch button').forEach(btn => {
      btn.classList.toggle('active', (btn.dataset.base === 'ground') === onGround);
    });
    const elZoneWrap = document.getElementById('pieGroundZoneWrap');
    const elBelowWrap = document.getElementById('pieBelowTempWrap');
    const elBelowChips = document.getElementById('pieBelowTempChips');
    const elZoneSel = document.getElementById('selGroundZone');
    const elBelowInp = document.getElementById('inpBelowTemp');
    if (elZoneSel) elZoneSel.value = String(pie.groundZone || 1);
    if (elBelowInp) elBelowInp.value = String(pie.belowTempC);
    if (elZoneWrap) elZoneWrap.style.display = onGround ? '' : 'none';
    if (elBelowWrap) {
      const showTemp = !onGround || (pie.groundZone || 1) === 1;
      elBelowWrap.style.display = showTemp ? '' : 'none';
      const lbl = elBelowWrap.querySelector('span');
      if (lbl) lbl.textContent = onGround ? 'Расчётная наружная t_н (1-я зона), °C' : 'Температура нижележащего помещения t⁻, °C';
    }
    if (elBelowChips) elBelowChips.style.display = onGround ? 'none' : 'flex';

    // Списки слоёв.
    renderLayersBlock('layersAboveList', pie.extraLayersAbove, true);
    renderLayersBlock('layersBelowList', pie.layersBelow, false);

    renderVisualOnly();
  }

  /** Инициализирует статические списки справочников и обработчики событий вкладки «Пирог пола». */
  function init(ctx) {
    _ctx = ctx;

    // 1. Пресеты пирога.
    const presetsBox = document.getElementById('piePresetsBar');
    if (presetsBox) {
      presetsBox.innerHTML = PIE_PRESETS.map(p =>
        `<button type="button" class="btn sm pie-preset-btn" data-preset="${esc(p.id)}" title="${esc(p.desc)}">${esc(p.label)}</button>`
      ).join('');
      presetsBox.querySelectorAll('button').forEach(btn => {
        btn.onclick = () => {
          const preset = PIE_PRESETS.find(x => x.id === btn.dataset.preset);
          if (!preset) return;
          const s = _ctx.getSettings();
          const curInsul = s.pie?.transitInsulation || preset.pie.transitInsulation;
          s.pie = JSON.parse(JSON.stringify(preset.pie));
          s.pie.transitInsulation = curInsul;
          render();
          _ctx.onChange();
        };
      });
    }

    // 2. Чипы материала стяжки.
    const screedChips = document.getElementById('pieScreedChips');
    if (screedChips) {
      screedChips.innerHTML = SCREED_TYPES.map(st =>
        `<button type="button" class="pie-chip" data-lambda="${st.lambda}">${esc(st.label)} · ${st.lambda}</button>`
      ).join('');
      screedChips.querySelectorAll('button').forEach(btn => {
        btn.onclick = () => {
          const s = _ctx.getSettings();
          s.pie.screedLambda = parseFloat(btn.dataset.lambda) || 1.2;
          render();
          _ctx.onChange();
        };
      });
    }

    // 3. Карточки изоляции транзитов.
    const insulBox = document.getElementById('pieInsulCards');
    if (insulBox) {
      insulBox.innerHTML = TRANSIT_INSULATIONS.map(item =>
        `<button type="button" class="pie-insul-card" data-insul="${esc(item.id)}">
          <div class="pie-insul-top"><b>${esc(item.title)}</b><span class="pie-insul-badge">${esc(item.badge)}</span></div>
          <span class="pie-insul-sub">${esc(item.sub)}</span>
        </button>`
      ).join('');
      insulBox.querySelectorAll('button').forEach(btn => {
        btn.onclick = () => {
          const s = _ctx.getSettings();
          ensurePieDefaults(s.pie);
          s.pie.transitInsulation = btn.dataset.insul;
          render();
          _ctx.onChange();
        };
      });
    }

    // 4. Выпадающие справочники добавления материалов.
    const fillMatSelect = (selId, list) => {
      const sel = document.getElementById(selId);
      if (!sel) return;
      sel.innerHTML = list.map((m, i) =>
        `<option value="${i}">${esc(m.name)} (${m.thicknessMm} мм, λ=${m.lambda})</option>`
      ).join('');
    };
    fillMatSelect('selAddAboveMat', MATERIALS_ABOVE);
    fillMatSelect('selAddBelowMat', MATERIALS_BELOW);

    document.getElementById('btnAddLayerAbove').onclick = () => {
      const sel = document.getElementById('selAddAboveMat');
      const m = MATERIALS_ABOVE[Number(sel?.value) || 0] || MATERIALS_ABOVE[0];
      const s = _ctx.getSettings();
      ensurePieDefaults(s.pie);
      s.pie.extraLayersAbove.push({ name: m.name.replace('…', ''), thicknessMm: m.thicknessMm, lambda: m.lambda });
      render();
      _ctx.onChange();
    };
    document.getElementById('btnAddLayerBelow').onclick = () => {
      const sel = document.getElementById('selAddBelowMat');
      const m = MATERIALS_BELOW[Number(sel?.value) || 0] || MATERIALS_BELOW[0];
      const s = _ctx.getSettings();
      ensurePieDefaults(s.pie);
      s.pie.layersBelow.push({ name: m.name.replace('…', ''), thicknessMm: m.thicknessMm, lambda: m.lambda });
      render();
      _ctx.onChange();
    };

    // 5. Инпуты стяжки, трубы и 2-слойного ЭППС (с защитой от NaN и синхронизацией значения в поле).
    document.getElementById('inpScreedMm').onchange = (e) => {
      const v = parseClamped(e.target.value, 45, 15, 180);
      _ctx.getSettings().pie.screedAbovePipeMm = v;
      e.target.value = String(v);
      render(); _ctx.onChange();
    };
    document.getElementById('inpScreedLambda').onchange = (e) => {
      const v = parseClamped(e.target.value, 1.2, 0.3, 3.0);
      _ctx.getSettings().pie.screedLambda = v;
      e.target.value = String(v);
      render(); _ctx.onChange();
    };
    document.getElementById('inpPipeLambda').onchange = (e) => {
      const v = parseClamped(e.target.value, 0.38, 0.1, 1.5);
      _ctx.getSettings().pipeLambda = v;
      e.target.value = String(v);
      renderVisualOnly(); _ctx.onChange();
    };
    document.getElementById('inpPipeRough').onchange = (e) => {
      const v = parseClamped(e.target.value, 0.007, 0.001, 0.2);
      _ctx.getSettings().pipeRoughnessMm = v;
      e.target.value = String(v);
      _ctx.onChange();
    };
    document.getElementById('inpDualTransitInsulMm').onchange = (e) => {
      const s = _ctx.getSettings();
      ensurePieDefaults(s.pie);
      const v = parseClamped(e.target.value, 30, 0, 200);
      s.pie.dualLayerTransitInsulAboveMm = v;
      e.target.value = String(v);
      renderVisualOnly(); _ctx.onChange();
    };

    // 6. Переключатель основания и чипы температуры снизу.
    document.querySelectorAll('#pieBaseSwitch button').forEach(btn => {
      btn.onclick = () => {
        const s = _ctx.getSettings();
        s.pie.isOnGround = btn.dataset.base === 'ground';
        if (s.pie.isOnGround && s.pie.belowTempC > 0) s.pie.belowTempC = -15;
        if (!s.pie.isOnGround && s.pie.belowTempC < -5) s.pie.belowTempC = 18;
        render(); _ctx.onChange();
      };
    });
    document.getElementById('selGroundZone').onchange = (e) => {
      _ctx.getSettings().pie.groundZone = parseInt(e.target.value, 10) || 1;
      render(); _ctx.onChange();
    };
    document.getElementById('inpBelowTemp').onchange = (e) => {
      const pie = _ctx.getSettings().pie;
      const fallback = pie.isOnGround ? -15 : 18;
      const v = parseClamped(e.target.value, fallback, -45, 30);
      pie.belowTempC = v;
      e.target.value = String(v);
      renderVisualOnly(); _ctx.onChange();
    };
    document.querySelectorAll('#pieBelowTempChips button').forEach(btn => {
      btn.onclick = () => {
        _ctx.getSettings().pie.belowTempC = parseFloat(btn.dataset.temp);
        render(); _ctx.onChange();
      };
    });
  }

  return { init, render, renderVisualOnly, ensurePieDefaults };
})();
