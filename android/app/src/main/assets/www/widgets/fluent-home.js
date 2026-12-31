// Custom Fluent Daylight Mica Home dashboard widget:
// - Upper Left: 3-layer Depth-Effect Wallpaper & Giant Clock + Floating Dark Weather Pill
// - Upper Right: Blurred Album-Art Media Player + Frosted Tray with 3 Pastel Icon Radial Gauge Cards (RAM, CPU, AGY)
// - Bottom: Left-aligned Light Frosted Windows 11 Taskbar (Start + Search + Running Apps with green dot/pill indicators)
import {
  API, BUNDLED_DEPTH, D, PANEL_HEADERS, api, bridge, cfg, clockNow, degText, emit, endPlayHold, fetchDepthLayerUrl,
  fmtReset, fmtTime, gotoPageRef, gotoProcesses, h, haptic, hasProcessesPage, hour12, loadWeather,
  mediaPosMs, online, pad, phoneAudio, phoneMediaArt, phoneMediaControl, phoneMute, phoneVolume,
  quotaProviders, r1, refreshQuotas, resolveMedia, seekMedia, setMediaState, setText, t, tapPlayPause,
  toast, tp, wallNow, weatherCity, wxDeg, wxText
} from '../main.js';
import { W } from '../registry.js';
import { initTouchpadMode, isTouchpadModeActive, openTouchpadMode } from '../touchpad-mode.js';
import { deckCommand, deckState, invalidateDeckState, meterLevel } from './controls.js';
import { lineSpanMs, lyricAt, parseLrc } from './lyrics.js';

const SVG_NS = 'http://www.w3.org/2000/svg';

// Cache running-app icon blob URLs (fetched with PANEL_HEADERS so Android WebView proxy accepts them,
// matching /procs/icon in main.js). Value is either a blob: URL string or false when unavailable.
const RUNNING_ICON_CACHE = new Map();
const RUNNING_ICON_INFLIGHT = new Map();

function loadRunningAppIcon(appId) {
  if (!appId) return Promise.resolve(null);
  if (RUNNING_ICON_CACHE.has(appId)) {
    const v = RUNNING_ICON_CACHE.get(appId);
    return Promise.resolve(v || null);
  }
  if (RUNNING_ICON_INFLIGHT.has(appId)) return RUNNING_ICON_INFLIGHT.get(appId);
  const req = fetch(`${API}/controls/running-apps/icon?id=${encodeURIComponent(appId)}`, { headers: PANEL_HEADERS })
    .then((r) => (r.ok ? r.blob() : null))
    .then((blob) => {
      if (!blob || !blob.size) {
        RUNNING_ICON_CACHE.set(appId, false);
        return null;
      }
      const url = URL.createObjectURL(blob);
      if (RUNNING_ICON_CACHE.size > 96) {
        const firstKey = RUNNING_ICON_CACHE.keys().next().value;
        const old = RUNNING_ICON_CACHE.get(firstKey);
        RUNNING_ICON_CACHE.delete(firstKey);
        if (typeof old === 'string' && old.startsWith('blob:')) URL.revokeObjectURL(old);
      }
      RUNNING_ICON_CACHE.set(appId, url);
      return url;
    })
    .catch(() => null)
    .finally(() => { RUNNING_ICON_INFLIGHT.delete(appId); });
  RUNNING_ICON_INFLIGHT.set(appId, req);
  return req;
}

function svgEl(tag, attrs) {
  const el = document.createElementNS(SVG_NS, tag);
  if (attrs) {
    const keys = Object.keys(attrs);
    for (let i = 0; i < keys.length; i++) {
      el.setAttribute(keys[i], String(attrs[keys[i]]));
    }
  }
  return el;
}

function svgIcon(pathD, viewBox) {
  const s = svgEl('svg', { viewBox: viewBox || '0 0 24 24', 'aria-hidden': 'true' });
  s.appendChild(svgEl('path', { d: pathD }));
  return s;
}

const PREV_D = 'M6 6h2v12H6zm3.5 6 8.5 6V6z';
const NEXT_D = 'M6 18l8.5-6L6 6v12zM16 6v12h2V6h-2z';
const PLAY_D = 'M8 5v14l11-7z';
const PAUSE_D = 'M6 5h4v14H6zm8 0h4v14h-4z';
const NOTE_D = 'M12 3v10.55A4 4 0 1 0 14 17V7h4V3h-6z';

function winStartSvg() {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true' });
  s.appendChild(svgEl('rect', { x: 2.5, y: 2.5, width: 8.7, height: 8.7, rx: 1.4, fill: '#0078D4' }));
  s.appendChild(svgEl('rect', { x: 12.8, y: 2.5, width: 8.7, height: 8.7, rx: 1.4, fill: '#2296F3' }));
  s.appendChild(svgEl('rect', { x: 2.5, y: 12.8, width: 8.7, height: 8.7, rx: 1.4, fill: '#1584DC' }));
  s.appendChild(svgEl('rect', { x: 12.8, y: 12.8, width: 8.7, height: 8.7, rx: 1.4, fill: '#3AA7FA' }));
  return s;
}

function searchSvg() {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('circle', { cx: 10.5, cy: 10.5, r: 6.5, stroke: 'currentColor', 'stroke-width': 2.2 }));
  s.appendChild(svgEl('line', { x1: 15.6, y1: 15.6, x2: 20.5, y2: 20.5, stroke: 'currentColor', 'stroke-width': 2.2, 'stroke-linecap': 'round' }));
  return s;
}

function volumeSvg(level, muted) {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('path', {
    d: 'M11 5L6 9H3v6h3l5 4V5z',
    stroke: 'currentColor', 'stroke-width': 1.9, 'stroke-linejoin': 'round', 'stroke-linecap': 'round',
  }));
  if (muted || level <= 0) {
    s.appendChild(svgEl('path', {
      d: 'M16.5 9.5l4 5m0-5l-4 5',
      stroke: 'currentColor', 'stroke-width': 1.9, 'stroke-linecap': 'round',
    }));
  } else {
    s.appendChild(svgEl('path', {
      d: 'M15.5 8.8a4.6 4.6 0 0 1 0 6.4',
      stroke: 'currentColor', 'stroke-width': 1.9, 'stroke-linecap': 'round',
    }));
    if (level >= 45) {
      s.appendChild(svgEl('path', {
        d: 'M18.4 6.2a8.2 8.2 0 0 1 0 11.6',
        stroke: 'currentColor', 'stroke-width': 1.9, 'stroke-linecap': 'round',
      }));
    }
  }
  return s;
}

function sessionSwitchSvg() {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('path', {
    d: 'M7 7h11m0 0-3-3m3 3-3 3M17 17H6m0 0 3 3m-3-3 3-3',
    stroke: 'currentColor', 'stroke-width': 1.9, 'stroke-linecap': 'round', 'stroke-linejoin': 'round',
  }));
  return s;
}

function closeSvg() {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('path', {
    d: 'M7 7l10 10M17 7L7 17',
    stroke: 'currentColor', 'stroke-width': 2.0, 'stroke-linecap': 'round',
  }));
  return s;
}

function micSvg(muted) {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('rect', {
    x: 9, y: 3, width: 6, height: 11, rx: 3,
    stroke: 'currentColor', 'stroke-width': 2,
  }));
  s.appendChild(svgEl('path', {
    d: 'M5.5 11.5a6.5 6.5 0 0 0 13 0M12 18v3m-3.5 0h7',
    stroke: 'currentColor', 'stroke-width': 2, 'stroke-linecap': 'round',
  }));
  if (muted) {
    s.appendChild(svgEl('line', {
      x1: 4, y1: 4, x2: 20, y2: 20,
      stroke: 'currentColor', 'stroke-width': 2.2, 'stroke-linecap': 'round',
    }));
  }
  return s;
}

function micAiSvg() {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('rect', {
    x: 3, y: 5, width: 18, height: 14, rx: 3.5,
    stroke: 'currentColor', 'stroke-width': 2,
  }));
  s.appendChild(svgEl('path', {
    d: 'M7.5 15.2 9.6 8.8h.8l2.1 6.4M8.3 13.1h3.4M15.8 8.8v6.4',
    stroke: 'currentColor', 'stroke-width': 1.9, 'stroke-linecap': 'round', 'stroke-linejoin': 'round',
  }));
  return s;
}

function camSvg(active) {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('rect', {
    x: 3, y: 5.5, width: 13, height: 13, rx: 2.8,
    stroke: 'currentColor', 'stroke-width': 2,
    fill: active ? 'currentColor' : 'none',
    'fill-opacity': active ? '0.16' : '0',
  }));
  s.appendChild(svgEl('path', {
    d: 'M16 9.8 21 7.2v9.6l-5-2.6z',
    stroke: 'currentColor', 'stroke-width': 2, 'stroke-linejoin': 'round',
    fill: active ? 'currentColor' : 'none',
    'fill-opacity': active ? '0.16' : '0',
  }));
  return s;
}

function castSvg(active) {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  if (active) {
    s.appendChild(svgEl('rect', {
      x: 3.5, y: 5.5, width: 17, height: 13, rx: 2.2,
      fill: 'currentColor', 'fill-opacity': '0.16',
    }));
  }
  s.appendChild(svgEl('path', {
    d: 'M3 8.5V7a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2h-5',
    stroke: 'currentColor', 'stroke-width': 2, 'stroke-linecap': 'round', 'stroke-linejoin': 'round',
  }));
  s.appendChild(svgEl('path', {
    d: 'M3 12a7.5 7.5 0 0 1 7 7M3 15.5a4 4 0 0 1 3.5 3.5',
    stroke: 'currentColor', 'stroke-width': 2, 'stroke-linecap': 'round',
  }));
  s.appendChild(svgEl('circle', { cx: 3.5, cy: 18.5, r: 1.2, fill: 'currentColor' }));
  return s;
}

function touchpadSvg(active) {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('rect', {
    x: 3, y: 5, width: 18, height: 14, rx: 3,
    stroke: 'currentColor', 'stroke-width': 2,
    fill: active ? 'currentColor' : 'none',
    'fill-opacity': active ? '0.16' : '0',
  }));
  s.appendChild(svgEl('line', {
    x1: 3.5, y1: 14.5, x2: 20.5, y2: 14.5,
    stroke: 'currentColor', 'stroke-width': 1.7,
  }));
  s.appendChild(svgEl('line', {
    x1: 12, y1: 14.5, x2: 12, y2: 18.8,
    stroke: 'currentColor', 'stroke-width': 1.7,
  }));
  return s;
}

function flipCamSvg() {
  const s = svgEl('svg', { viewBox: '0 0 24 24', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('path', {
    d: 'M20 11a8 8 0 0 0-14.5-4.6M4 4v4.5h4.5M4 13a8 8 0 0 0 14.5 4.6M20 20v-4.5h-4.5',
    stroke: 'currentColor', 'stroke-width': 2, 'stroke-linecap': 'round', 'stroke-linejoin': 'round',
  }));
  return s;
}

function batterySvg(pct, plugged) {
  const clamped = Math.max(0, Math.min(100, Math.round(pct)));
  const fillW = Math.max(0, Math.min(13.5, (clamped / 100) * 13.5));
  const s = svgEl('svg', { viewBox: '0 0 24 14', 'aria-hidden': 'true', fill: 'none' });
  s.appendChild(svgEl('rect', {
    x: 1.5, y: 2.2, width: 17.5, height: 9.6, rx: 2.4,
    stroke: 'currentColor', 'stroke-width': 1.6,
  }));
  s.appendChild(svgEl('path', {
    d: 'M20.6 5.2v3.6',
    stroke: 'currentColor', 'stroke-width': 1.8, 'stroke-linecap': 'round',
  }));
  if (fillW > 0.4) {
    s.appendChild(svgEl('rect', {
      class: 'fh-bat-fill',
      x: 3.5, y: 4.2, width: fillW.toFixed(1), height: 5.6, rx: 1.1,
      fill: 'currentColor',
    }));
  }
  if (plugged) {
    s.appendChild(svgEl('path', {
      class: 'fh-bat-bolt',
      d: 'M11.6 1.2 8.2 7.2h2.7l-1 5.6 3.7-6.2h-2.7l.7-5.4Z',
      fill: '#FFFFFF',
      stroke: 'currentColor',
      'stroke-width': 0.7,
      'stroke-linejoin': 'round',
    }));
  }
  return s;
}

function agyActSvg(kind) {
  const s = svgEl('svg', { viewBox: '0 0 16 16', 'aria-hidden': 'true', fill: 'none', stroke: 'currentColor', 'stroke-width': 1.6, 'stroke-linecap': 'round', 'stroke-linejoin': 'round' });
  if (kind === 'thought') {
    s.appendChild(svgEl('path', { d: 'M8 2.8c-1.8 0-3.2 1.3-3.2 3 0 .9.4 1.6 1 2.2v1.6h4.4V8c.6-.6 1-1.3 1-2.2 0-1.7-1.4-3-3.2-3Z' }));
    s.appendChild(svgEl('path', { d: 'M6.3 12h3.4M6.8 13.8h2.4' }));
  } else if (kind === 'edit') {
    s.appendChild(svgEl('path', { d: 'M10.8 2.4l2.8 2.8-7.6 7.6-3.4.6.6-3.4 7.6-7.6Z' }));
  } else if (kind === 'read') {
    s.appendChild(svgEl('path', { d: 'M1.8 8s2.4-4 6.2-4 6.2 4 6.2 4-2.4 4-6.2 4-6.2-4-6.2-4Z' }));
    s.appendChild(svgEl('circle', { cx: 8, cy: 8, r: 1.8 }));
  } else if (kind === 'shell') {
    s.appendChild(svgEl('rect', { x: 2, y: 2.8, width: 12, height: 10.4, rx: 2 }));
    s.appendChild(svgEl('path', { d: 'M4.8 6.4 7 8.1 4.8 9.8M8.2 9.8h2.8' }));
  } else if (kind === 'search') {
    s.appendChild(svgEl('circle', { cx: 7, cy: 7, r: 4 }));
    s.appendChild(svgEl('path', { d: 'M10.1 10.1 13.6 13.6' }));
  } else if (kind === 'ask') {
    s.appendChild(svgEl('circle', { cx: 8, cy: 8, r: 5.6 }));
    s.appendChild(svgEl('path', { d: 'M6.4 6.2a1.7 1.7 0 0 1 3.2.7c0 1.1-1.6 1.3-1.6 2.3M8 11.4h.01' }));
  } else {
    s.appendChild(svgEl('path', { d: 'M2.6 5.4h3.2M8.8 5.4h4.6M2.6 10.6h4.8M10.4 10.6h3' }));
    s.appendChild(svgEl('circle', { cx: 7.3, cy: 5.4, r: 1.4 }));
    s.appendChild(svgEl('circle', { cx: 8.9, cy: 10.6, r: 1.4 }));
  }
  return s;
}

function classifyAgentActivity(s) {
  if (!s) return { icon: 'thought', label: tp('Thinking') };
  const tool = String(s.lastTool || '').toLowerCase();
  if (s.status === 'waiting' || s.activity === 'waiting' || tool === 'ask_question') {
    return { icon: 'ask', label: tp('Ask') };
  }
  if (s.activity === 'thinking' || !tool) {
    return { icon: 'thought', label: tp('Thinking') };
  }
  if (/edit|write|replace|patch|create|apply|insert|delete/.test(tool)) {
    return { icon: 'edit', label: tp('Edit') };
  }
  if (/read|view|list|outline|ls|cat|head|tail|inspect|get_/.test(tool)) {
    return { icon: 'read', label: tp('View') };
  }
  if (/grep|find|search|glob|web|browse/.test(tool)) {
    return { icon: 'search', label: tp('Search') };
  }
  if (/run|cmd|bash|shell|exec|command|terminal|powershell/.test(tool)) {
    return { icon: 'shell', label: tp('Run') };
  }
  return { icon: 'tool', label: tp('Tool') };
}

function fmtCompactElapsed(ms) {
  if (!Number.isFinite(ms) || ms < 0) return '0s';
  const s = Math.floor(ms / 1000);
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  const rem = s % 60;
  if (m < 60) return `${m}m${rem < 10 ? '0' : ''}${rem}s`;
  const hrs = Math.floor(m / 60);
  return `${hrs}h${m % 60}m`;
}

// Crisp Fluent colorful SVG weather glyphs matching the daylight pill style
function weatherSvg(code, isDay) {
  const s = svgEl('svg', { viewBox: '0 0 40 40', 'aria-hidden': 'true' });
  const c = Number(code);
  const night = isDay === 0;

  const addSun = (cx, cy, r) => {
    s.appendChild(svgEl('circle', { cx: cx, cy: cy, r: r, fill: '#FBBF24' }));
    s.appendChild(svgEl('circle', { cx: cx - r * 0.22, cy: cy - r * 0.22, r: r * 0.55, fill: '#FDE68A', opacity: '0.7' }));
    for (let i = 0; i < 8; i++) {
      const a = (i * Math.PI) / 4;
      const x1 = cx + Math.cos(a) * (r + 2.3);
      const y1 = cy + Math.sin(a) * (r + 2.3);
      const x2 = cx + Math.cos(a) * (r + 4.4);
      const y2 = cy + Math.sin(a) * (r + 4.4);
      s.appendChild(svgEl('line', { x1: x1.toFixed(1), y1: y1.toFixed(1), x2: x2.toFixed(1), y2: y2.toFixed(1), stroke: '#FBBF24', 'stroke-width': 2, 'stroke-linecap': 'round' }));
    }
  };
  const addMoon = (cx, cy) => {
    s.appendChild(svgEl('path', {
      d: `M${cx + 4} ${cy - 7} A8 8 0 1 0 ${cx + 9} ${cy + 4} A6.4 6.4 0 1 1 ${cx + 4} ${cy - 7} Z`,
      fill: '#FDE68A',
    }));
  };
  const addCloud = (dx, dy, fill, hi) => {
    const g = svgEl('g', { transform: `translate(${dx},${dy})` });
    g.appendChild(svgEl('path', {
      d: 'M10 26h17.5a6.5 6.5 0 0 0 1.2-12.9A8.5 8.5 0 0 0 12.2 11a6 6 0 0 0-2.2 15z',
      fill: fill || '#7DD3FC',
    }));
    g.appendChild(svgEl('path', {
      d: 'M11 24.5h15.5a5 5 0 0 0 1-9.9 7 7 0 0 0-13.2-1.8 4.8 4.8 0 0 0-3.3 11.7z',
      fill: hi || '#BAE6FD',
      opacity: '0.72',
    }));
    s.appendChild(g);
  };

  if (c === 0) {
    if (night) addMoon(18, 20);
    else addSun(20, 20, 8.2);
    return s;
  }
  if (c === 1 || c === 2) {
    if (night) addMoon(24, 15);
    else addSun(25, 14.5, 6.8);
    addCloud(-1, 6, '#60B8F5', '#CFEBFD');
    return s;
  }
  if (c === 3) {
    addCloud(3, 1, '#94A3B8', '#CBD5E1');
    addCloud(-2, 7, '#7DD3FC', '#E0F2FE');
    return s;
  }
  if (c === 45 || c === 48) {
    addCloud(-1, 2, '#94A3B8', '#E2E8F0');
    s.appendChild(svgEl('line', { x1: 8, y1: 31, x2: 31, y2: 31, stroke: '#CBD5E1', 'stroke-width': 2.4, 'stroke-linecap': 'round' }));
    s.appendChild(svgEl('line', { x1: 12, y1: 35, x2: 27, y2: 35, stroke: '#94A3B8', 'stroke-width': 2.2, 'stroke-linecap': 'round' }));
    return s;
  }
  if (c >= 95) {
    addCloud(-1, 1, '#64748B', '#94A3B8');
    s.appendChild(svgEl('path', { d: 'M21 25l-4.5 7h4l-1.5 6 6.5-8h-4.2l2.2-5z', fill: '#FBBF24' }));
    return s;
  }
  if ((c >= 71 && c <= 77) || c === 85 || c === 86) {
    addCloud(-1, 2, '#93C5FD', '#E0F2FE');
    s.appendChild(svgEl('circle', { cx: 14, cy: 32, r: 2, fill: '#E0F2FE' }));
    s.appendChild(svgEl('circle', { cx: 21, cy: 34, r: 2, fill: '#FFFFFF' }));
    s.appendChild(svgEl('circle', { cx: 27, cy: 31.5, r: 2, fill: '#E0F2FE' }));
    return s;
  }
  if ((c >= 51 && c <= 67) || (c >= 80 && c <= 82)) {
    if (!night && c >= 80) addSun(26, 12, 5.5);
    addCloud(-1, 2, '#60B8F5', '#BAE6FD');
    s.appendChild(svgEl('line', { x1: 14, y1: 30, x2: 12.5, y2: 35, stroke: '#38BDF8', 'stroke-width': 2.3, 'stroke-linecap': 'round' }));
    s.appendChild(svgEl('line', { x1: 20.5, y1: 30, x2: 19, y2: 35.5, stroke: '#38BDF8', 'stroke-width': 2.3, 'stroke-linecap': 'round' }));
    s.appendChild(svgEl('line', { x1: 27, y1: 30, x2: 25.5, y2: 35, stroke: '#38BDF8', 'stroke-width': 2.3, 'stroke-linecap': 'round' }));
    return s;
  }
  if (night) addMoon(24, 15);
  else addSun(25, 14.5, 6.8);
  addCloud(-1, 6, '#60B8F5', '#CFEBFD');
  return s;
}

// Clean 270-degree Fluent Radial Gauge SVG with centered metric icon (no ticks, no needle)
const GAUGE_ARC_LEN = (270 / 360) * 2 * Math.PI * 25; // 117.8097
const GAUGE_ARC_D = 'M 14.32 49.68 A 25 25 0 1 1 49.68 49.68';

function gaugeCenterIcon(kind) {
  const g = svgEl('g', { class: 'fh-g-ico' });
  if (kind === 'ram') {
    // Crisp RAM memory stick / DIMM module icon
    g.appendChild(svgEl('rect', { x: 19, y: 24, width: 26, height: 13.5, rx: 2.5, fill: 'none', stroke: 'currentColor', 'stroke-width': 2.3 }));
    g.appendChild(svgEl('rect', { x: 22.8, y: 27.6, width: 4.4, height: 6.3, rx: 0.9, fill: 'currentColor' }));
    g.appendChild(svgEl('rect', { x: 29.8, y: 27.6, width: 4.4, height: 6.3, rx: 0.9, fill: 'currentColor' }));
    g.appendChild(svgEl('rect', { x: 36.8, y: 27.6, width: 4.4, height: 6.3, rx: 0.9, fill: 'currentColor' }));
    const pins = [23, 27.5, 32, 36.5, 41];
    for (let i = 0; i < pins.length; i++) {
      g.appendChild(svgEl('line', { x1: pins[i], y1: 37.8, x2: pins[i], y2: 41.8, stroke: 'currentColor', 'stroke-width': 2.2, 'stroke-linecap': 'round' }));
    }
    return g;
  }
  if (kind === 'cpu') {
    // Crisp CPU processor chip icon with pins
    g.appendChild(svgEl('rect', { x: 23.5, y: 23.5, width: 17, height: 17, rx: 3, fill: 'none', stroke: 'currentColor', 'stroke-width': 2.3 }));
    g.appendChild(svgEl('rect', { x: 28, y: 28, width: 8, height: 8, rx: 1.4, fill: 'currentColor' }));
    const offs = [27, 32, 37];
    for (let i = 0; i < offs.length; i++) {
      const p = offs[i];
      g.appendChild(svgEl('line', { x1: p, y1: 19.2, x2: p, y2: 23, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
      g.appendChild(svgEl('line', { x1: p, y1: 41, x2: p, y2: 44.8, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
      g.appendChild(svgEl('line', { x1: 19.2, y1: p, x2: 23, y2: p, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
      g.appendChild(svgEl('line', { x1: 41, y1: p, x2: 44.8, y2: p, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
    }
    return g;
  }
  if (kind === 'gpu') {
    // Crisp GPU graphics card with fan ring + exhaust vents + PCIe pins
    g.appendChild(svgEl('rect', { x: 18.5, y: 23, width: 27, height: 17.5, rx: 3, fill: 'none', stroke: 'currentColor', 'stroke-width': 2.3 }));
    g.appendChild(svgEl('circle', { cx: 28, cy: 31.8, r: 5.1, fill: 'none', stroke: 'currentColor', 'stroke-width': 2.1 }));
    g.appendChild(svgEl('circle', { cx: 28, cy: 31.8, r: 1.7, fill: 'currentColor' }));
    g.appendChild(svgEl('line', { x1: 37.2, y1: 27.6, x2: 41.6, y2: 27.6, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
    g.appendChild(svgEl('line', { x1: 37.2, y1: 31.8, x2: 41.6, y2: 31.8, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
    g.appendChild(svgEl('line', { x1: 37.2, y1: 36, x2: 41.6, y2: 36, stroke: 'currentColor', 'stroke-width': 2.1, 'stroke-linecap': 'round' }));
    g.appendChild(svgEl('line', { x1: 24, y1: 40.8, x2: 24, y2: 44.2, stroke: 'currentColor', 'stroke-width': 2.2, 'stroke-linecap': 'round' }));
    g.appendChild(svgEl('line', { x1: 30, y1: 40.8, x2: 30, y2: 44.2, stroke: 'currentColor', 'stroke-width': 2.2, 'stroke-linecap': 'round' }));
    g.appendChild(svgEl('line', { x1: 36, y1: 40.8, x2: 36, y2: 44.2, stroke: 'currentColor', 'stroke-width': 2.2, 'stroke-linecap': 'round' }));
    return g;
  }
  // Default 'agy': Antigravity 4-point AI sparkle star
  g.appendChild(svgEl('path', {
    d: 'M32 19.5 C33.5 27.2 36.8 30.5 44.5 32 C36.8 33.5 33.5 36.8 32 44.5 C30.5 36.8 27.2 33.5 19.5 32 C27.2 30.5 30.5 27.2 32 19.5 Z',
    fill: 'currentColor',
  }));
  g.appendChild(svgEl('circle', { cx: 41.5, cy: 22.5, r: 2.1, fill: 'currentColor', opacity: '0.75' }));
  return g;
}

function makeRadialGauge(kind) {
  const wrap = h('div', 'fh-gauge');
  const svg = svgEl('svg', { viewBox: '0 0 64 64', 'aria-hidden': 'true' });

  svg.appendChild(svgEl('path', { class: 'fh-g-track', d: GAUGE_ARC_D }));

  const arc = svgEl('path', {
    class: 'fh-g-arc',
    d: GAUGE_ARC_D,
    'stroke-dasharray': GAUGE_ARC_LEN.toFixed(2),
    'stroke-dashoffset': GAUGE_ARC_LEN.toFixed(2),
  });
  svg.appendChild(arc);
  svg.appendChild(gaugeCenterIcon(kind));
  wrap.appendChild(svg);

  let lastRounded = -1;
  return {
    el: wrap,
    set(pct) {
      const clamped = Math.max(0, Math.min(100, Number.isFinite(pct) ? pct : 0));
      const rounded = Math.round(clamped);
      if (rounded === lastRounded) return;
      lastRounded = rounded;
      const offset = GAUGE_ARC_LEN * (1 - rounded / 100);
      arc.setAttribute('stroke-dashoffset', offset.toFixed(2));
      wrap.setAttribute('data-pct', String(rounded));
    },
  };
}

// Pre-blur album cover ONCE per song onto a tiny 96x96 offscreen canvas (0ms live GPU blur/frame)
function makeBlurredArtUrl(img) {
  try {
    const w = 96, h = 96;
    const c = document.createElement('canvas');
    c.width = w;
    c.height = h;
    const ctx = c.getContext('2d');
    if (!ctx) return img.src;
    ctx.filter = 'blur(9px) saturate(135%) brightness(0.76)';
    ctx.drawImage(img, -10, -10, w + 20, h + 20);
    ctx.filter = 'none';
    const grad = ctx.createLinearGradient(0, 0, 0, h);
    grad.addColorStop(0, 'rgba(16, 20, 26, 0.32)');
    grad.addColorStop(1, 'rgba(14, 18, 24, 0.48)');
    ctx.fillStyle = grad;
    ctx.fillRect(0, 0, w, h);
    return c.toDataURL('image/jpeg', 0.82);
  } catch (_) {
    return img.src;
  }
}

function monogram(name) {
  const clean = String(name || '?').replace(/\.exe$/i, '').trim();
  if (!clean) return '?';
  const parts = clean.split(/[\s\-_]+/).filter(Boolean);
  if (parts.length > 1) return (parts[0][0] + parts[1][0]).toUpperCase();
  return clean.slice(0, 2).toUpperCase();
}

function pickAntigravity(list) {
  if (!Array.isArray(list) || !list.length) return null;
  return list.find((p) => p && String(p.id || '').split('@')[0] === 'antigravity') || null;
}

function fmtShortReset(resetsAt) {
  if (!resetsAt) return '';
  const diff = resetsAt - clockNow();
  if (diff <= 0) return tp('resetting');
  const mins = Math.round(diff / 60000);
  if (mins < 60) return `${Math.max(1, mins)}m`;
  const hrs = Math.floor(mins / 60);
  const remM = mins % 60;
  if (hrs < 24) return remM ? `${hrs}h ${remM}m` : `${hrs}h`;
  const days = Math.floor(hrs / 24);
  const remH = hrs % 24;
  return remH ? `${days}d ${remH}h` : `${days}d`;
}

W['fluent-home'] = {
  bare: true,
  icon: '🪟',
  needs: ['tick', 'state', 'fast', 'media', 'quotas', 'weather', 'work'],
  create(box, { o, page, w }) {
    const showRemaining = o && o.showRemaining !== false;
    const lyricsEnabled = !o || o.lyrics !== false;
    const lyricsWq = page && w ? `widget=${encodeURIComponent(`${page.id}/${w.id}`)}` : '';
    const root = h('div', 'fh-root');
    const main = h('div', 'fh-main');

    // ---------------- Left: 3-Layer Depth-Effect Wallpaper + Clock + Lyrics + Weather Pill ----------------
    const depth = h('div', 'fh-depth');
    const wpBase = h('img', 'fh-wp-base');
    wpBase.alt = '';
    wpBase.decoding = 'async';
    const clockTime = h('div', 'fh-clock-time', '--:--');
    const clockLayer = h('div', 'fh-clock-layer', clockTime);
    const wpFg = h('img', 'fh-wp-fg');
    wpFg.alt = '';
    wpFg.decoding = 'async';

    // Layer 4a: Synced Lyrics Overlay (positioned 8-9px above Weather Pill, full wallpaper width)
    const lyricLineEl = h('div', 'fh-lyric-line');
    const lyricWrap = h('div', 'fh-lyrics', lyricLineEl);
    lyricWrap.setAttribute('aria-live', 'off');
    lyricWrap.setAttribute('aria-hidden', 'true');

    // Layer 4: Floating Dark Glass Weather Pill
    const wxIcoBox = h('span', 'fh-wx-ico', weatherSvg(2, 1));
    const wxTempEl = h('div', 'fh-wx-temp', '--°C');
    const wxSubEl = h('div', 'fh-wx-sub', weatherCity() || t('w.loading'));
    const wxTextBox = h('div', 'fh-wx-text', wxTempEl, wxSubEl);
    const wxPill = h('button', 'fh-weather', wxIcoBox, wxTextBox);
    wxPill.type = 'button';
    wxPill.setAttribute('aria-label', tp('Weather'));
    wxPill.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      loadWeather(true);
    });

    // Layer 5: Live Camera Viewfinder (replaces Clock & Depth Wallpaper whenever PC or Phone camera is active)
    const camImg = h('img', 'fh-cam-img');
    camImg.alt = '';
    camImg.decoding = 'async';
    const camStatusTxt = h('div', 'fh-cam-status-txt', tp('Connecting to camera…'));
    const camUsePhoneBtn = h('button', 'fh-cam-use-phone', tp('Bật Webcam ĐT'));
    camUsePhoneBtn.type = 'button';
    camUsePhoneBtn.hidden = true;
    const camShowVfBtn = h('button', 'fh-cam-use-phone', tp('Hiện xem trước'));
    camShowVfBtn.type = 'button';
    camShowVfBtn.hidden = true;
    const camStatus = h('div', 'fh-cam-status', camStatusTxt, camUsePhoneBtn, camShowVfBtn);
    const camBadgeDot = h('span', 'fh-cam-live-dot');
    const camBadgeTxt = h('span', 'fh-cam-badge-txt', 'LIVE');
    const camBadge = h('div', 'fh-cam-badge', camBadgeDot, camBadgeTxt);
    const camFlipBtn = h('button', 'fh-cam-act fh-cam-flip', flipCamSvg());
    camFlipBtn.type = 'button';
    camFlipBtn.setAttribute('aria-label', tp('Flip camera'));
    camFlipBtn.title = tp('Đổi camera Trước/Sau');
    const camStopBtn = h('button', 'fh-cam-act fh-cam-stop', closeSvg());
    camStopBtn.type = 'button';
    camStopBtn.setAttribute('aria-label', tp('Turn off camera'));
    camStopBtn.title = tp('Tắt webcam điện thoại');
    const camActions = h('div', 'fh-cam-actions', camFlipBtn, camStopBtn);
    const camLayer = h('div', 'fh-cam-layer', camImg, camStatus, camBadge, camActions);
    camLayer.addEventListener('click', (e) => { e.stopPropagation(); });

    depth.append(wpBase, clockLayer, wpFg, lyricWrap, wxPill, camLayer);
    depth.setAttribute('role', 'button');
    depth.setAttribute('aria-label', tp('Hide all windows except Rainmeter (tap again to restore)'));
    depth.title = tp('Ẩn tất cả trừ Rainmeter (ấn lại để hiện lại)');
    depth.addEventListener('click', (e) => {
      if (depth.classList.contains('cam-active')) return;
      if (e.target && e.target.closest && (e.target.closest('.fh-weather') || e.target.closest('.fh-cam-layer'))) return;
      e.stopPropagation();
      haptic();
      depth.classList.add('fh-tap');
      setTimeout(() => depth.classList.remove('fh-tap'), 160);
      api('/controls/running-apps/toggle-desktop', 'POST')
        .then(() => setTimeout(() => loadRunningApps(true), 300))
        .catch(() => {});
    });

    wpBase.addEventListener('load', () => wpBase.classList.add('loaded'));
    wpBase.addEventListener('error', () => wpBase.classList.remove('loaded'));
    wpFg.addEventListener('load', () => wpFg.classList.add('loaded'));
    wpFg.addEventListener('error', () => wpFg.classList.remove('loaded'));

    // Paint bundled local depth wallpaper immediately (zero network wait / offline-ready)
    wpBase.src = BUNDLED_DEPTH.baseUrl;
    wpFg.src = BUNDLED_DEPTH.fgUrl;
    if (wpBase.complete && wpBase.naturalWidth > 0) wpBase.classList.add('loaded');
    if (wpFg.complete && wpFg.naturalWidth > 0) wpFg.classList.add('loaded');

    let alive = true;
    let loadedBaseRev = BUNDLED_DEPTH.baseRev;
    let loadedFgRev = BUNDLED_DEPTH.fgRev;
    const syncDepthWallpaper = () => {
      const dw = cfg.depthWallpaper;
      const baseRev = dw && dw.baseRev ? String(dw.baseRev) : BUNDLED_DEPTH.baseRev;
      const fgRev = dw && dw.fgRev ? String(dw.fgRev) : BUNDLED_DEPTH.fgRev;

      if (baseRev !== loadedBaseRev) {
        loadedBaseRev = baseRev;
        if (baseRev === BUNDLED_DEPTH.baseRev) {
          wpBase.src = BUNDLED_DEPTH.baseUrl;
        } else {
          fetchDepthLayerUrl('base', baseRev).then((blobUrl) => {
            if (!alive || loadedBaseRev !== baseRev) return;
            if (blobUrl) wpBase.src = blobUrl;
            else loadedBaseRev = null;
          });
        }
      }
      if (fgRev !== loadedFgRev) {
        loadedFgRev = fgRev;
        if (fgRev === BUNDLED_DEPTH.fgRev) {
          wpFg.src = BUNDLED_DEPTH.fgUrl;
        } else {
          fetchDepthLayerUrl('fg', fgRev).then((blobUrl) => {
            if (!alive || loadedFgRev !== fgRev) return;
            if (blobUrl) wpFg.src = blobUrl;
            else loadedFgRev = null;
          });
        }
      }
    };

    let wxIconSig = '';
    const renderWeather = () => {
      const unitChar = cfg.weather && cfg.weather.unit === 'fahrenheit' ? '°F' : '°C';
      const w = D.weather;
      const city = weatherCity();
      if (!w || !w.current) {
        setText(wxTempEl, '--' + unitChar);
        const fallback = w === false ? t('w.weatherUnavailable') : t('w.loading');
        setText(wxSubEl, city ? `${city} · ${fallback}` : fallback);
        return;
      }
      const c = w.current;
      const code = c.weather_code;
      const isDay = c.is_day;
      const sig = `${code}:${isDay}`;
      if (sig !== wxIconSig) {
        wxIconSig = sig;
        wxIcoBox.replaceChildren(weatherSvg(code, isDay));
      }
      const deg = wxDeg(c.temperature_2m);
      const desc = wxText(code);
      setText(wxTempEl, `${deg}${unitChar}`);
      setText(wxSubEl, city ? `${city} · ${desc}` : desc);
      syncLyricBottom();
    };

    const syncLyricBottom = () => {
      const hPx = wxPill.offsetHeight;
      if (hPx > 0) {
        const pillBottom = parseFloat(getComputedStyle(wxPill).bottom) || 11;
        depth.style.setProperty('--fh-lyric-bottom', `${Math.round(pillBottom + hPx + 9)}px`);
      }
    };
    const wxRo = typeof ResizeObserver === 'function' ? new ResizeObserver(syncLyricBottom) : null;
    if (wxRo) wxRo.observe(wxPill);

    const renderClock = () => {
      const now = wallNow();
      const rawH = now.getHours();
      const hh = hour12() ? String(rawH % 12 || 12) : pad(rawH);
      const mm = pad(now.getMinutes());
      setText(clockTime, `${hh}:${mm}`);
    };

    // ---------------- Right Column: Blurred-Art Media Player + Frosted 3-Gauge Tray ----------------
    const right = h('div', 'fh-right');

    // Top Right: Full-Bleed Blurred Album-Art Media Player
    const mediaCard = h('div', 'fh-media');
    const mediaGlow = h('div', 'fh-media-glow');
    const artImg = h('img', 'fh-art-img');
    artImg.alt = '';
    artImg.decoding = 'async';
    const artPlaceholder = h('div', 'fh-art-placeholder', svgIcon(NOTE_D));
    const artBox = h('div', 'fh-art-box', artPlaceholder, artImg);

    const titleEl = h('div', 'fh-title', t('w.nothingPlaying'));
    const artistEl = h('div', 'fh-artist', t('w.pressToResume'));

    const seekFill = h('div', 'fh-seek-fill');
    const seekTrack = h('div', 'fh-seek-track', seekFill);
    const seekThumb = h('div', 'fh-seek-thumb');
    const seekThumbRail = h('div', 'fh-seek-thumb-rail', seekThumb);
    const seekBar = h('div', 'fh-seek', seekTrack, seekThumbRail);
    seekBar.setAttribute('role', 'slider');
    seekBar.setAttribute('aria-label', tp('Playback position'));
    const srcTimeEl = h('div', 'fh-src-time', tp('Media'));
    const mediaProg = h('div', 'fh-media-prog', seekBar, srcTimeEl);

    const metaBox = h('div', 'fh-meta', titleEl, artistEl, mediaProg);
    const mediaTop = h('div', 'fh-media-top', artBox, metaBox);

    const sessBtn = h('button', 'fh-side-btn fh-sess-btn', sessionSwitchSvg());
    sessBtn.type = 'button';
    sessBtn.setAttribute('aria-label', tp('Switch media session'));
    sessBtn.title = tp('Switch media session');

    const prevBtn = h('button', 'fh-mbtn fh-pill fh-prev', svgIcon(PREV_D));
    prevBtn.type = 'button';
    prevBtn.setAttribute('aria-label', tp('Previous track'));
    const playIcon = svgIcon(PLAY_D);
    const pauseIcon = svgIcon(PAUSE_D);
    pauseIcon.style.display = 'none';
    const playLbl = h('span', 'fh-play-lbl', tp('Play'));
    const playBtn = h('button', 'fh-mbtn fh-play', playIcon, pauseIcon, playLbl);
    playBtn.type = 'button';
    playBtn.setAttribute('aria-label', tp('Play or pause'));
    const nextBtn = h('button', 'fh-mbtn fh-pill fh-next', svgIcon(NEXT_D));
    nextBtn.type = 'button';
    nextBtn.setAttribute('aria-label', tp('Next track'));

    const transport = h('div', 'fh-transport', prevBtn, playBtn, nextBtn);

    const volBtn = h('button', 'fh-side-btn fh-vol-btn', volumeSvg(60, false));
    volBtn.type = 'button';
    volBtn.setAttribute('aria-label', tp('Volume'));
    volBtn.title = tp('Volume');

    const volMuteBtn = h('button', 'fh-side-btn fh-vol-mute-btn', volumeSvg(60, false));
    volMuteBtn.type = 'button';
    volMuteBtn.setAttribute('aria-label', tp('Mute or unmute'));
    const volFill = h('div', 'fh-vol-fill');
    const volTrack = h('div', 'fh-vol-track', volFill);
    const volThumb = h('div', 'fh-vol-thumb');
    const volThumbRail = h('div', 'fh-vol-thumb-rail', volThumb);
    const volSlider = h('div', 'fh-vol-slider', volTrack, volThumbRail);
    volSlider.setAttribute('role', 'slider');
    volSlider.setAttribute('aria-label', tp('Volume'));
    volSlider.setAttribute('aria-valuemin', '0');
    volSlider.setAttribute('aria-valuemax', '100');
    const volPctEl = h('span', 'fh-vol-pct', '—');
    const volCloseBtn = h('button', 'fh-side-btn fh-vol-close', closeSvg());
    volCloseBtn.type = 'button';
    volCloseBtn.setAttribute('aria-label', tp('Close volume'));
    const volBar = h('div', 'fh-vol-bar', volMuteBtn, volSlider, volPctEl, volCloseBtn);

    const mediaCtrl = h('div', 'fh-media-ctrl', sessBtn, transport, volBtn, volBar);
    mediaCard.append(mediaGlow, mediaTop, mediaCtrl);

    let artKey = '';
    artImg.addEventListener('load', () => {
      if (!artKey) return;
      artImg.classList.add('on');
      const blurred = makeBlurredArtUrl(artImg);
      mediaGlow.style.backgroundImage = `url("${blurred}")`;
      mediaGlow.classList.add('on');
    });
    artImg.addEventListener('error', () => {
      artImg.classList.remove('on');
      mediaGlow.classList.remove('on');
      mediaGlow.style.backgroundImage = '';
    });

    const currentMedia = () => resolveMedia('auto', 'fluent-home').media;

    // --- Synced Lyrics on Wallpaper (LRCLIB via Agent /api/lyrics, with direct lrclib.net fallback) ---
    const directLyricCache = new Map();
    let lrcTrackKey = '';
    let lrcLines = [];
    let lrcGen = 0;
    let lrcShownText = '';
    let lrcSwapTimer = 0;
    let lrcNextTimer = 0;
    let lrcWxShowTimer = 0;

    const showWeatherAfterLyrics = () => {
      clearTimeout(lrcWxShowTimer);
      lrcWxShowTimer = 0;
      const hasVisibleText = !!lrcShownText || lyricLineEl.classList.contains('on') || lyricLineEl.classList.contains('out');
      if (!hasVisibleText) {
        depth.classList.remove('has-lyrics');
        return;
      }
      lrcWxShowTimer = setTimeout(() => {
        lrcWxShowTimer = 0;
        if (!lrcShownText) depth.classList.remove('has-lyrics');
      }, 180);
    };

    const lyricTrackKeyOf = (m) => (m && !m.idle && m.title
      ? [m.phone ? 'p' : 'c', m.app || '', m.title || '', m.artist || '', m.album || '', Math.round((Number(m.durMs) || 0) / 1000)].join('\n')
      : '');

    const cleanLyricTitle = (raw) => String(raw || '')
      .replace(/\s*[\(\[](?:official\s*(?:music\s*)?video|official\s*audio|lyric\s*video|lyrics?|mv|hd|4k|hq|visualizer|audio)[\)\]]/gi, '')
      .replace(/\s+/g, ' ')
      .trim();

    const fetchDirectLrclib = async (m) => {
      const title = cleanLyricTitle(m.title);
      if (!title) return [];
      const artist = String(m.artist || '').trim();
      const cacheKey = `${title}\n${artist}\n${Math.round((Number(m.durMs) || 0) / 1000)}`;
      if (directLyricCache.has(cacheKey)) return directLyricCache.get(cacheKey);
      let parsed = [];
      try {
        const params = new URLSearchParams({ track_name: title });
        if (artist) params.set('artist_name', artist);
        if (m.album) params.set('album_name', String(m.album).trim());
        if (Number(m.durMs) > 0) params.set('duration', String(Math.round(Number(m.durMs) / 1000)));
        const r1 = await fetch(`https://lrclib.net/api/get?${params.toString()}`, { headers: { Accept: 'application/json' } });
        if (r1.ok) {
          const data = await r1.json();
          if (data && data.syncedLyrics) parsed = parseLrc(data.syncedLyrics);
        }
        if (!parsed.length) {
          const sq = new URLSearchParams({ q: artist ? `${title} ${artist}` : title });
          const r2 = await fetch(`https://lrclib.net/api/search?${sq.toString()}`, { headers: { Accept: 'application/json' } });
          if (r2.ok) {
            const list = await r2.json();
            if (Array.isArray(list)) {
              const durSec = Number(m.durMs) > 0 ? Number(m.durMs) / 1000 : 0;
              const best = list.find((it) => it && it.syncedLyrics && (!durSec || !it.duration || Math.abs(it.duration - durSec) <= 8))
                || list.find((it) => it && it.syncedLyrics);
              if (best && best.syncedLyrics) parsed = parseLrc(best.syncedLyrics);
            }
          }
        }
      } catch (_) {}
      if (directLyricCache.size > 40) directLyricCache.delete(directLyricCache.keys().next().value);
      directLyricCache.set(cacheKey, parsed);
      return parsed;
    };

    const setLyricDisplay = (nextText) => {
      const clean = String(nextText || '').trim();
      if (clean === lrcShownText) return;
      clearTimeout(lrcSwapTimer);
      lrcSwapTimer = 0;
      const hadText = !!lrcShownText;
      lrcShownText = clean;
      if (!clean) {
        lyricLineEl.classList.remove('on');
        lyricLineEl.classList.add('out');
        lrcSwapTimer = setTimeout(() => {
          lrcSwapTimer = 0;
          if (!lrcShownText) {
            lyricLineEl.classList.remove('out');
            lyricLineEl.textContent = '';
          }
        }, 145);
        return;
      }
      const showNow = () => {
        lyricLineEl.textContent = clean;
        lyricLineEl.classList.remove('out', 'on');
        void lyricLineEl.offsetWidth;
        lyricLineEl.classList.add('on');
      };
      if (hadText) {
        lyricLineEl.classList.remove('on');
        lyricLineEl.classList.add('out');
        lrcSwapTimer = setTimeout(() => {
          lrcSwapTimer = 0;
          if (lrcShownText === clean) showNow();
        }, 135);
      } else {
        showNow();
      }
    };

    const syncLyricLine = () => {
      clearTimeout(lrcNextTimer);
      lrcNextTimer = 0;
      if (!alive || !lyricsEnabled) {
        setLyricDisplay('');
        showWeatherAfterLyrics();
        return;
      }
      const m = currentMedia();
      if (!m || m.idle || !m.playing || !lrcLines.length || !(Number(m.durMs) > 0 || m.posKnown === true)) {
        setLyricDisplay('');
        showWeatherAfterLyrics();
        return;
      }
      clearTimeout(lrcWxShowTimer);
      lrcWxShowTimer = 0;
      depth.classList.add('has-lyrics');
      const pos = mediaPosMs(m) + 120;
      const idx = lyricAt(lrcLines, pos);
      let text = '';
      let wakeIn = 0;
      if (idx >= 0) {
        const line = lrcLines[idx];
        const next = lrcLines[idx + 1];
        const span = lineSpanMs(lrcLines, idx);
        const endAt = next ? Math.min(next.ms, line.ms + Math.max(span + 900, 2600)) : (line.ms + Math.max(span + 900, 3200));
        if (line.text && pos < endAt) {
          text = line.text;
          wakeIn = Math.max(60, endAt - pos);
        } else if (next) {
          wakeIn = Math.max(60, next.ms - pos);
        }
      } else if (lrcLines[0]) {
        wakeIn = Math.max(60, lrcLines[0].ms - pos);
      }
      setLyricDisplay(text);
      if (wakeIn > 0 && alive && !document.hidden) {
        lrcNextTimer = setTimeout(syncLyricLine, Math.min(wakeIn, 2000));
      }
    };

    const loadLyricsFor = async (m) => {
      if (!lyricsEnabled) return;
      const key = lyricTrackKeyOf(m);
      if (key === lrcTrackKey) return;
      lrcTrackKey = key;
      lrcLines = [];
      const g = ++lrcGen;
      setLyricDisplay('');
      showWeatherAfterLyrics();
      if (!key) return;
      let lines = [];
      try {
        if (!m.phone && lyricsWq) {
          const res = await api(`/lyrics?${lyricsWq}`, 'GET', 15000);
          if (g !== lrcGen || !alive) return;
          if (res && typeof res === 'object') {
            if (res.status === 'ok' && res.synced) {
              lines = parseLrc(res.synced);
            } else if (res.status === 'off' || res.status === 'error') {
              lines = await fetchDirectLrclib(m);
            }
          }
        } else {
          lines = await fetchDirectLrclib(m);
        }
      } catch (_) {
        if (g === lrcGen && alive) lines = await fetchDirectLrclib(m);
      }
      if (g !== lrcGen || !alive) return;
      lrcLines = lines;
      syncLyricLine();
    };

    const setPlayVisual = (playing) => {
      playIcon.style.display = playing ? 'none' : '';
      pauseIcon.style.display = playing ? '' : 'none';
      setText(playLbl, playing ? tp('Pause') : tp('Play'));
    };

    let lastSeekStep = -1;
    const setSeekPct = (pct, force) => {
      const clamped = Math.max(0, Math.min(100, pct));
      const step = force ? Math.round(clamped * 10) / 10 : Math.round(clamped * 2) / 2;
      if (!force && step === lastSeekStep) return;
      lastSeekStep = step;
      seekFill.style.transform = `scaleX(${(step / 100).toFixed(4)})`;
      seekThumbRail.style.transform = `translate3d(${step.toFixed(1)}%, 0, 0)`;
    };

    const sendMedia = async (action) => {
      haptic();
      const sw = resolveMedia('auto', 'fluent-home');
      const m = sw.media;
      let hold = 0;
      if (action === 'playpause' && m && !m.idle) {
        hold = tapPlayPause(m);
        setPlayVisual(m.playing);
      }
      if (m && m.phone) {
        phoneMediaControl(action);
        return;
      }
      try {
        const res = await api('/media/' + action, 'POST');
        if (res && typeof res === 'object' && 'media' in res) setMediaState(res.media);
        invalidateDeckState();
        emit('tick');
      } catch (_) {
        endPlayHold(hold);
      }
    };

    prevBtn.addEventListener('click', (e) => { e.stopPropagation(); sendMedia('prev'); });
    playBtn.addEventListener('click', (e) => { e.stopPropagation(); sendMedia('playpause'); });
    nextBtn.addEventListener('click', (e) => { e.stopPropagation(); sendMedia('next'); });

    let switchingSess = false;
    sessBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      const m = currentMedia();
      if (switchingSess || !m || m.phone || !(Number(m.players) >= 2)) return;
      switchingSess = true;
      haptic();
      try {
        const res = await api('/media/select?step=1', 'POST');
        if (res && typeof res === 'object' && 'media' in res) setMediaState(res.media);
        invalidateDeckState();
        emit('tick');
      } catch (_) {}
      switchingSess = false;
    });

    // Inline volume drawer: tapping the subtle right volume icon hides transport buttons and reveals a full-width slider + %
    let volOpen = false;
    let volDragging = false;
    let volLevel = 50;
    let volMuted = false;
    let volHoldUntil = 0;
    let volSendTimer = 0;
    let volAutoHideTimer = 0;
    let lastVolIconKey = '';

    const currentAudioState = () => {
      const m = currentMedia();
      if (m && m.phone && typeof phoneAudio === 'function') {
        const pa = phoneAudio();
        if (pa) return { volume: Number(pa.volume || 0), muted: !!pa.muted, phone: true, canControl: true };
      }
      const a = D.state && (D.state.mediaAudio || D.state.audio);
      if (a && typeof a.volume === 'number') {
        return { volume: Math.max(0, Math.min(100, Math.round(a.volume))), muted: !!a.muted, phone: false, canControl: a.canControl !== false };
      }
      return { volume: volLevel, muted: volMuted, phone: !!(m && m.phone), canControl: true };
    };

    const paintVolumeUi = (lvl, muted) => {
      const clamped = Math.max(0, Math.min(100, Math.round(lvl)));
      const effective = muted ? 0 : clamped;
      volLevel = clamped;
      volMuted = !!muted;
      volFill.style.transform = `scaleX(${(effective / 100).toFixed(4)})`;
      volThumbRail.style.transform = `translate3d(${effective}%, 0, 0)`;
      volSlider.setAttribute('aria-valuenow', String(effective));
      setText(volPctEl, `${effective}%`);
      const bucket = muted || effective <= 0 ? 'm' : effective < 45 ? 'l' : 'h';
      if (bucket !== lastVolIconKey) {
        lastVolIconKey = bucket;
        volBtn.replaceChildren(volumeSvg(effective, muted));
        volMuteBtn.replaceChildren(volumeSvg(effective, muted));
      }
    };

    const closeVolBar = () => {
      clearTimeout(volAutoHideTimer);
      if (!volOpen) return;
      volOpen = false;
      mediaCtrl.classList.remove('vol-open');
    };
    const scheduleVolAutoHide = () => {
      clearTimeout(volAutoHideTimer);
      volAutoHideTimer = setTimeout(() => {
        if (!volDragging) closeVolBar();
      }, 4200);
    };
    const openVolBar = () => {
      const a = currentAudioState();
      paintVolumeUi(a.volume, a.muted);
      volOpen = true;
      mediaCtrl.classList.add('vol-open');
      scheduleVolAutoHide();
    };

    const sendVolumeLevel = (lvl) => {
      const m = currentMedia();
      if (m && m.phone) {
        if (typeof phoneVolume === 'function') phoneVolume(lvl);
        return;
      }
      api('/media/volume?level=' + lvl, 'POST').then((res) => {
        if (res && typeof res === 'object' && typeof res.volume === 'number' && D.state) {
          if (res.perApp) D.state.mediaAudio = res;
          else D.state.audio = res;
        }
      }).catch(() => {});
    };

    const volFromX = (clientX) => {
      const r = volTrack.getBoundingClientRect();
      if (!r.width) return volLevel;
      return Math.round(Math.max(0, Math.min(1, (clientX - r.left) / r.width)) * 100);
    };

    volBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      openVolBar();
    });
    volCloseBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      haptic();
      closeVolBar();
    });
    volMuteBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      haptic();
      scheduleVolAutoHide();
      const m = currentMedia();
      const nextMuted = !volMuted;
      volHoldUntil = Date.now() + 900;
      paintVolumeUi(volLevel, nextMuted);
      if (m && m.phone) {
        if (typeof phoneMute === 'function') phoneMute();
        return;
      }
      try {
        const res = await api('/media/volume?op=mute', 'POST');
        if (res && typeof res === 'object' && typeof res.volume === 'number') {
          if (D.state) {
            if (res.perApp) D.state.mediaAudio = res;
            else D.state.audio = res;
          }
          paintVolumeUi(res.volume, !!res.muted);
        }
      } catch (_) {}
    });

    volBar.addEventListener('touchstart', (e) => { e.stopPropagation(); }, { passive: true });
    volSlider.addEventListener('pointerdown', (e) => {
      e.stopPropagation();
      clearTimeout(volAutoHideTimer);
      volDragging = true;
      volSlider.classList.add('scrubbing');
      try { volSlider.setPointerCapture(e.pointerId); } catch (_) {}
      const lvl = volFromX(e.clientX);
      paintVolumeUi(lvl, lvl === 0);
      clearTimeout(volSendTimer);
      volSendTimer = setTimeout(() => sendVolumeLevel(lvl), 60);
    });
    volSlider.addEventListener('pointermove', (e) => {
      if (!volDragging) return;
      e.stopPropagation();
      const lvl = volFromX(e.clientX);
      if (lvl === volLevel && !volMuted) return;
      paintVolumeUi(lvl, lvl === 0);
      clearTimeout(volSendTimer);
      volSendTimer = setTimeout(() => sendVolumeLevel(lvl), 75);
    });
    const endVolDrag = (commit) => {
      if (!volDragging) return;
      volDragging = false;
      volSlider.classList.remove('scrubbing');
      if (commit) {
        clearTimeout(volSendTimer);
        volHoldUntil = Date.now() + 900;
        sendVolumeLevel(volLevel);
      }
      scheduleVolAutoHide();
    };
    volSlider.addEventListener('pointerup', () => endVolDrag(true));
    volSlider.addEventListener('pointercancel', () => endVolDrag(false));

    mediaCard.addEventListener('click', (e) => {
      if (volOpen && e.target && e.target.closest && !e.target.closest('.fh-vol-bar') && !e.target.closest('.fh-vol-btn')) {
        closeVolBar();
      }
    });

    const openPlayingApp = (e) => {
      if (volOpen) return;
      e.stopPropagation();
      const m = currentMedia();
      if (!m || m.idle) return;
      haptic();
      artBox.classList.add('fh-tap');
      setTimeout(() => artBox.classList.remove('fh-tap'), 160);
      if (m.phone) {
        if (bridge && typeof bridge.openPhoneMediaPlayer === 'function') {
          try { bridge.openPhoneMediaPlayer(); } catch (_) {}
        }
        return;
      }
      api('/media/focus', 'POST').catch(() => {});
    };
    artBox.classList.add('fh-clickable');
    titleEl.classList.add('fh-clickable');
    artistEl.classList.add('fh-clickable');
    artBox.addEventListener('click', openPlayingApp);
    titleEl.addEventListener('click', openPlayingApp);
    artistEl.addEventListener('click', openPlayingApp);

    const syncVolume = () => {
      if (volDragging || Date.now() < volHoldUntil) return;
      const a = currentAudioState();
      paintVolumeUi(a.volume, a.muted);
    };

    let scrubbing = false;
    let scrubMs = 0;
    const seekMsFromX = (clientX, m) => {
      const r = seekTrack.getBoundingClientRect();
      if (!r.width || !(m && m.durMs > 0)) return 0;
      const ratio = Math.max(0, Math.min(1, (clientX - r.left) / r.width));
      return Math.round(ratio * m.durMs);
    };
    seekBar.addEventListener('pointerdown', (e) => {
      const m = currentMedia();
      if (!m || !(m.durMs > 0) || !m.canSeek) return;
      e.stopPropagation();
      scrubbing = true;
      seekBar.classList.add('scrubbing');
      try { seekBar.setPointerCapture(e.pointerId); } catch (_) {}
      scrubMs = seekMsFromX(e.clientX, m);
      setSeekPct((scrubMs / m.durMs) * 100, true);
      setText(srcTimeEl, `${m.app || tp('Media')} · ${fmtTime(scrubMs)} / ${fmtTime(m.durMs)}`);
    });
    seekBar.addEventListener('pointermove', (e) => {
      if (!scrubbing) return;
      const m = currentMedia();
      if (!m || !(m.durMs > 0)) return;
      scrubMs = seekMsFromX(e.clientX, m);
      setSeekPct((scrubMs / m.durMs) * 100, true);
      setText(srcTimeEl, `${m.app || tp('Media')} · ${fmtTime(scrubMs)} / ${fmtTime(m.durMs)}`);
    });
    const finishSeek = (commit) => {
      if (!scrubbing) return;
      scrubbing = false;
      seekBar.classList.remove('scrubbing');
      const m = currentMedia();
      if (!commit || !m || !(m.durMs > 0) || !m.canSeek) return;
      haptic();
      seekMedia(scrubMs, m);
      if (m.phone) phoneMediaControl('seek', scrubMs);
      else api('/media/seek?ms=' + scrubMs, 'POST').catch(() => {});
    };
    seekBar.addEventListener('pointerup', () => finishSeek(true));
    seekBar.addEventListener('pointercancel', () => finishSeek(false));

    let lastMediaSecKey = '';
    const renderMediaFast = () => {
      if (scrubbing) return;
      const m = currentMedia();
      if (!m || !(m.durMs > 0)) return;
      const pos = mediaPosMs(m);
      const sec = Math.floor(pos / 1000);
      const appName = m.app || tp('Media');
      const secKey = `${appName}|${sec}|${m.durMs}`;
      if (secKey === lastMediaSecKey) return;
      lastMediaSecKey = secKey;
      setSeekPct((pos / m.durMs) * 100, false);
      setText(srcTimeEl, `${appName} · ${fmtTime(pos)} / ${fmtTime(m.durMs)}`);
      syncLyricLine();
    };

    const renderMedia = () => {
      const m = currentMedia();
      const ro = !!(m && m.readOnly === true);
      prevBtn.disabled = ro;
      playBtn.disabled = ro;
      nextBtn.disabled = ro;
      const multiSess = !!(m && !m.phone && Number(m.players) >= 2);
      sessBtn.classList.toggle('visible', multiSess);
      sessBtn.setAttribute('aria-hidden', multiSess ? 'false' : 'true');
      sessBtn.tabIndex = multiSess ? 0 : -1;
      if (multiSess) {
        const idx = (Number(m.playerIndex || 0) + 1) + '/' + m.players;
        sessBtn.title = `${tp('Switch media session')} (${idx})`;
      }
      syncVolume();
      if (!m || m.idle) {
        loadLyricsFor(null);
        lastMediaSecKey = '';
        setPlayVisual(false);
        setText(titleEl, t('w.nothingPlaying'));
        setText(artistEl, t('w.pressToResume'));
        setSeekPct(0, true);
        setText(srcTimeEl, (m && m.app) || tp('Media'));
        if (artKey !== '') {
          artKey = '';
          artImg.classList.remove('on');
          mediaGlow.classList.remove('on');
          mediaGlow.style.backgroundImage = '';
        }
        return;
      }
      setPlayVisual(m.playing);
      setText(titleEl, m.title || tp('Unknown track'));
      setText(artistEl, [m.artist, m.album].filter(Boolean).join(' · ') || '—');
      loadLyricsFor(m);
      syncLyricLine();
      const appName = m.app || tp('Media');
      if (m.durMs > 0) {
        renderMediaFast();
      } else {
        lastMediaSecKey = '';
        setSeekPct(m.playing ? 100 : 0, true);
        setText(srcTimeEl, m.app === 'Internet Radio' ? `${appName} · ${tp('LIVE')}` : `${appName} · ${fmtTime(m.posMs || 0)}`);
      }
      const nextArtKey = m.artId ? `${m.phone ? 'p' : 'c'}:${m.artId}` : '';
      if (nextArtKey !== artKey) {
        artKey = nextArtKey;
        const phoneArt = m.artId && m.phone ? phoneMediaArt(m.artId) : '';
        if (phoneArt || (m.artId && !m.phone)) {
          artImg.src = phoneArt || `${API}/art?id=${encodeURIComponent(m.artId)}`;
        } else {
          artImg.classList.remove('on');
          mediaGlow.classList.remove('on');
          mediaGlow.style.backgroundImage = '';
        }
      }
    };

    // Bottom Right: Light Frosted Outer Tray with 3 Pastel-Tinted Icon Radial Gauge Cards
    // Subtext sits outside .fh-stat-info as a full-width bottom row so it never truncates.
    const makeStatCard = (label, cls, iconKind, defaultColor, onTap) => {
      const btn = h('button', 'fh-stat ' + cls);
      btn.type = 'button';
      let curColor = defaultColor;
      btn.style.setProperty('--stat-c', defaultColor);
      const lbl = h('div', 'fh-stat-lbl', label);
      const val = h('div', 'fh-stat-val', '—');
      const info = h('div', 'fh-stat-info', lbl, val);
      const gauge = makeRadialGauge(iconKind);
      const topRow = h('div', 'fh-stat-top', info, gauge.el);
      const sub = h('div', 'fh-stat-sub', '—');
      btn.append(topRow, sub);
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        haptic();
        if (onTap) onTap();
      });
      return {
        btn, lbl, val, sub, gauge,
        setColor(c) {
          if (c === curColor) return;
          curColor = c;
          btn.style.setProperty('--stat-c', c);
        },
      };
    };

    const makeDualStatCard = (cls, topSpec, botSpec, onTap) => {
      const btn = h('button', 'fh-stat fh-stat-dual ' + cls);
      btn.type = 'button';
      const makeRow = (spec) => {
        const row = h('div', 'fh-dual-row ' + spec.cls);
        let curColor = spec.color;
        row.style.setProperty('--stat-c', spec.color);
        const lbl = h('div', 'fh-dual-lbl', spec.label);
        const val = h('div', 'fh-dual-val', '—');
        const info = h('div', 'fh-dual-info', lbl, val);
        const gauge = makeRadialGauge(spec.icon);
        row.append(info, gauge.el);
        return {
          row, lbl, val, gauge,
          setColor(c) {
            if (c === curColor) return;
            curColor = c;
            row.style.setProperty('--stat-c', c);
          },
        };
      };
      const top = makeRow(topSpec);
      const div = h('div', 'fh-dual-div');
      div.setAttribute('aria-hidden', 'true');
      const bot = makeRow(botSpec);
      btn.append(top.row, div, bot.row);
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        haptic();
        if (onTap) onTap();
      });
      return { btn, cpu: top, gpu: bot };
    };

    const ramCard = makeStatCard('RAM', 'fh-stat-ram', 'ram', '#1F82B8', () => {
      if (hasProcessesPage()) gotoProcesses('mem');
    });
    const cpuCard = makeDualStatCard(
      'fh-stat-cpu',
      { label: 'CPU', cls: 'fh-dual-cpu', icon: 'cpu', color: '#489632' },
      { label: 'GPU', cls: 'fh-dual-gpu', icon: 'gpu', color: '#0F766E' },
      () => {
        if (hasProcessesPage()) gotoProcesses('cpu');
      },
    );
    const agyCard = makeStatCard('AGY', 'fh-stat-agy', 'agy', '#6B58CC', () => {
      if (gotoPageRef('work') < 0) {
        if (typeof refreshQuotas === 'function') refreshQuotas();
        gotoPageRef('ai');
      }
    });
    const agyLiveIco = h('span', 'fh-agy-live-ico');
    const agyLiveVerb = h('span', 'fh-agy-live-verb');
    const agyLiveToolsIco = h('span', 'fh-agy-live-tico', agyActSvg('tool'));
    const agyLiveToolsCnt = h('span', 'fh-agy-live-cnt');
    const agyLiveTools = h('span', 'fh-agy-live-tools', agyLiveToolsIco, agyLiveToolsCnt);
    const agyLiveTime = h('span', 'fh-agy-live-time');
    const agyLiveRow = h('div', 'fh-agy-live', agyLiveIco, agyLiveVerb, agyLiveTools, agyLiveTime);
    agyLiveRow.hidden = true;
    const agyProgBar = h('span', 'fh-agy-prog-bar');
    const agyProg = h('div', 'fh-agy-prog', agyProgBar);
    agyProg.setAttribute('aria-hidden', 'true');
    agyProg.hidden = true;
    agyCard.btn.append(agyLiveRow, agyProg);

    const statsRow = h('div', 'fh-stats', ramCard.btn, cpuCard.btn, agyCard.btn);
    right.append(mediaCard, statsRow);

    let agyLiveIconKey = '';
    let agyHasLive = false;
    const pickActiveSession = () => {
      const list = D.work && Array.isArray(D.work.sessions) ? D.work.sessions : [];
      if (!list.length) return null;
      const active = list.filter((s) => s && (s.status === 'busy' || s.status === 'waiting'));
      if (!active.length) return null;
      const agySess = active.filter((s) => s.tool === 'antigravity');
      const pool = agySess.length ? agySess : active;
      pool.sort((a, b) => Number(b.since || 0) - Number(a.since || 0));
      return pool[0];
    };

    const renderAgyLive = () => {
      const s = pickActiveSession();
      if (!s) {
        if (agyHasLive) {
          agyHasLive = false;
          agyCard.btn.classList.remove('is-live');
          agyLiveRow.hidden = true;
          agyProg.hidden = true;
          agyCard.sub.hidden = false;
        }
        return;
      }
      agyHasLive = true;
      agyCard.btn.classList.add('is-live');
      agyCard.sub.hidden = true;
      agyLiveRow.hidden = false;
      agyProg.hidden = false;

      const act = classifyAgentActivity(s);
      if (act.icon !== agyLiveIconKey) {
        agyLiveIconKey = act.icon;
        agyLiveIco.replaceChildren(agyActSvg(act.icon));
      }
      setText(agyLiveVerb, act.label);
      const tc = Number(s.toolCount);
      if (Number.isFinite(tc) && tc > 0) {
        agyLiveTools.hidden = false;
        setText(agyLiveToolsCnt, String(tc));
      } else {
        agyLiveTools.hidden = true;
      }
      const startMs = Number(s.turnStartedAt || s.startedAt || s.since || 0);
      const elapsed = startMs > 0 ? Math.max(0, clockNow() - startMs) : 0;
      setText(agyLiveTime, fmtCompactElapsed(elapsed));
    };

    const renderStats = () => {
      const pc = D.state && D.state.pc;
      if (pc) {
        // 1) RAM
        const total = Number(pc.ramTotalGb || 0);
        const used = Number(pc.ramUsedGb || 0);
        if (total > 0) {
          const ramPct = Math.max(0, Math.min(100, (used / total) * 100));
          setText(ramCard.val, `${Math.round(ramPct)}%`);
          ramCard.gauge.set(ramPct);
          setText(ramCard.sub, `${r1(used)} / ${Math.round(total)} GB`);
          ramCard.setColor(ramPct >= 90 ? '#DC2626' : ramPct >= 80 ? '#D97706' : '#1F82B8');
        }
        // 2) CPU + GPU dual stacked rows (no bottom subtext)
        const cpuPct = pc.cpu != null ? Math.max(0, Math.min(100, Number(pc.cpu))) : null;
        if (cpuPct != null) {
          setText(cpuCard.cpu.val, `${Math.round(cpuPct)}%`);
          cpuCard.cpu.gauge.set(cpuPct);
          cpuCard.cpu.setColor(cpuPct >= 90 ? '#DC2626' : cpuPct >= 78 ? '#D97706' : '#489632');
        }
        const gpuObj = pc.gpu || (Array.isArray(pc.gpus) && pc.gpus.length ? pc.gpus[0] : null);
        const gpuPct = gpuObj && gpuObj.util != null ? Math.max(0, Math.min(100, Number(gpuObj.util))) : null;
        if (gpuPct != null) {
          setText(cpuCard.gpu.val, `${Math.round(gpuPct)}%`);
          cpuCard.gpu.gauge.set(gpuPct);
          cpuCard.gpu.setColor(gpuPct >= 90 ? '#DC2626' : gpuPct >= 78 ? '#D97706' : '#0F766E');
        } else {
          setText(cpuCard.gpu.val, '—');
          cpuCard.gpu.gauge.set(0);
          cpuCard.gpu.setColor('#0F766E');
        }
        const tipParts = [];
        if (cpuPct != null) tipParts.push(`CPU ${Math.round(cpuPct)}%${pc.cpuTemp != null ? ' · ' + degText(pc.cpuTemp) : ''}`);
        if (gpuObj) {
          const gName = gpuObj.name || 'GPU';
          const gDetail = [gpuPct != null ? `${Math.round(gpuPct)}%` : null, gpuObj.temp != null ? degText(gpuObj.temp) : null].filter(Boolean).join(' · ');
          tipParts.push(gDetail ? `${gName} ${gDetail}` : gName);
        }
        const nextCpuTitle = tipParts.join(' | ');
        if (nextCpuTitle && cpuCard.btn.title !== nextCpuTitle) cpuCard.btn.title = nextCpuTitle;
      }

      // 3) Antigravity Quota
      const agy = pickAntigravity(quotaProviders());
      if (!D.quotas) {
        setText(agyCard.val, '—');
        agyCard.gauge.set(0);
        setText(agyCard.sub, online === false ? tp('Offline') : tp('Loading…'));
        return;
      }
      if (!agy) {
        setText(agyCard.val, '—');
        agyCard.gauge.set(0);
        setText(agyCard.sub, tp('Not active'));
        return;
      }
      if (agy.error) {
        setText(agyCard.val, '!');
        agyCard.gauge.set(0);
        agyCard.setColor('#D97706');
        const shortErr = String(agy.error).replace(/^Antigravity:\s*/i, '').slice(0, 26);
        setText(agyCard.sub, shortErr || tp('Unavailable'));
        return;
      }
      const limits = Array.isArray(agy.limits) ? agy.limits : [];
      let primary = limits[0] || null;
      if (limits.length > 1) {
        const nonZero = limits.filter((l) => l && l.percent != null && l.resetsAt != null);
        if (nonZero.length) {
          primary = nonZero.slice().sort((a, b) => Number(b.percent || 0) - Number(a.percent || 0))[0];
        }
      }
      if (!primary || primary.percent == null) {
        setText(agyCard.val, '100%');
        agyCard.gauge.set(100);
        agyCard.setColor('#6B58CC');
        setText(agyCard.sub, agy.plan || 'Ready');
        return;
      }
      const usedPct = Math.max(0, Math.min(100, Number(primary.percent)));
      const displayPct = showRemaining ? Math.max(0, 100 - usedPct) : usedPct;
      setText(agyCard.val, `${Math.round(displayPct)}%`);
      agyCard.gauge.set(displayPct);
      const tone = usedPct >= 95 ? '#DC2626' : usedPct >= 80 ? '#D97706' : '#6B58CC';
      agyCard.setColor(tone);
      const resetTxt = fmtShortReset(primary.resetsAt) || (primary.resetDescription ? String(primary.resetDescription) : '');
      const subTxt = resetTxt
        ? `${showRemaining ? tp('left') : tp('used')} · ${resetTxt}`
        : (showRemaining ? tp('remaining') : tp('used'));
      setText(agyCard.sub, subTxt);
      const nextTitle = `${agy.name || 'Antigravity'} — ${primary.label || ''}: ${Math.round(displayPct)}% ${showRemaining ? 'left' : 'used'}${primary.resetsAt ? ' (' + fmtReset(primary.resetsAt) + ')' : ''}`;
      if (agyCard.btn.title !== nextTitle) agyCard.btn.title = nextTitle;
    };

    // ---------------- Bottom: Left-Aligned Light Frosted Windows 11 Taskbar ----------------
    const bindUtilTapHold = (btn, onTap, onHold, holdMs = 460) => {
      let holdTimer = 0;
      let armTimer = 0;
      let holdStart = null;
      let suppressClick = false;
      const clearHold = () => {
        clearTimeout(holdTimer);
        clearTimeout(armTimer);
        holdTimer = 0;
        armTimer = 0;
        holdStart = null;
        btn.classList.remove('holding');
      };
      btn.addEventListener('contextmenu', (e) => { e.preventDefault(); });
      btn.addEventListener('pointerdown', (e) => {
        if (e.pointerType === 'mouse' && e.button !== 0) return;
        suppressClick = false;
        clearHold();
        holdStart = { id: e.pointerId, x: e.clientX, y: e.clientY };
        armTimer = setTimeout(() => {
          if (holdStart) btn.classList.add('holding');
        }, 140);
        holdTimer = setTimeout(() => {
          if (!holdStart) return;
          suppressClick = true;
          clearHold();
          haptic();
          onHold();
        }, holdMs);
      });
      btn.addEventListener('pointermove', (e) => {
        if (!holdStart || e.pointerId !== holdStart.id) return;
        if (Math.abs(e.clientX - holdStart.x) > 10 || Math.abs(e.clientY - holdStart.y) > 10) {
          clearHold();
        }
      });
      btn.addEventListener('pointerup', (e) => {
        if (holdStart && e.pointerId === holdStart.id) clearHold();
      });
      btn.addEventListener('pointercancel', clearHold);
      btn.addEventListener('pointerleave', clearHold);
      btn.addEventListener('click', (e) => {
        e.stopPropagation();
        if (suppressClick) {
          suppressClick = false;
          return;
        }
        haptic();
        onTap();
      });
    };

    const startBtn = h('button', 'fh-tb-util fh-tb-start', winStartSvg());
    startBtn.type = 'button';
    startBtn.setAttribute('aria-label', tp('Start (Win) · Giữ để mở Taskbar'));
    startBtn.title = tp('Start (Win) · Giữ để mở Taskbar');
    bindUtilTapHold(
      startBtn,
      () => { api('/controls/running-apps/hotkey?action=start', 'POST').catch(() => {}); },
      () => { api('/controls/running-apps/hotkey?action=taskbar', 'POST').catch(() => {}); },
    );

    const searchBtn = h('button', 'fh-tb-util fh-tb-search', searchSvg());
    searchBtn.type = 'button';
    searchBtn.setAttribute('aria-label', tp('Search (Alt+Space) · Giữ để PrintScreen'));
    searchBtn.title = tp('Search (Alt+Space) · Giữ để PrintScreen');
    bindUtilTapHold(
      searchBtn,
      () => { api('/controls/running-apps/hotkey?action=search', 'POST').catch(() => {}); },
      () => { api('/controls/running-apps/hotkey?action=printscreen', 'POST').catch(() => {}); },
    );

    // ---------------- Right Tray on Bottom Taskbar: Mic + Always-on Level Meter & Camera ----------------
    const micIcoBox = h('span', 'fh-tray-ico', micSvg(false));
    const micDot = h('span', 'fh-tray-dot');
    const micCell = h('span', 'fh-tray-cell', micIcoBox, micDot);
    const micBars = [0, 1, 2, 3].map(() => h('i', 'fh-mic-bar'));
    const micMeter = h('span', 'fh-mic-meter', ...micBars);
    micMeter.setAttribute('aria-hidden', 'true');
    const micBtn = h('button', 'fh-tray-btn fh-mic-btn', micCell, micMeter);
    micBtn.type = 'button';
    micBtn.setAttribute('aria-label', tp('Microphone'));
    micBtn.title = tp('Microphone');

    // Compact 1-tap RNNoise AI noise suppression toggle (visible while phone mic is enabled)
    const micAiIcoBox = h('span', 'fh-tray-ico', micAiSvg());
    const micAiDot = h('span', 'fh-tray-dot');
    const micAiCell = h('span', 'fh-tray-cell', micAiIcoBox, micAiDot);
    const micAiBtn = h('button', 'fh-tray-btn fh-mic-ai-btn', micAiCell);
    micAiBtn.type = 'button';
    micAiBtn.hidden = true;
    micAiBtn.setAttribute('aria-label', tp('Lọc ồn AI (RNNoise)'));
    micAiBtn.title = tp('Lọc ồn AI (RNNoise)');

    const camIcoBox = h('span', 'fh-tray-ico', camSvg(false));
    const camDot = h('span', 'fh-tray-dot');
    const camCell = h('span', 'fh-tray-cell', camIcoBox, camDot);
    const camBtn = h('button', 'fh-tray-btn fh-cam-btn', camCell);
    camBtn.type = 'button';
    camBtn.setAttribute('aria-label', tp('Camera / Phone Webcam'));
    camBtn.title = tp('Camera / Webcam điện thoại');

    const castIcoBox = h('span', 'fh-tray-ico', castSvg(false));
    const castDot = h('span', 'fh-tray-dot');
    const castCell = h('span', 'fh-tray-cell', castIcoBox, castDot);
    const castBtn = h('button', 'fh-tray-btn fh-cast-btn', castCell);
    castBtn.type = 'button';
    castBtn.setAttribute('aria-label', tp('Truyền màn hình (Sunshine / Moonlight)'));
    castBtn.title = tp('Truyền màn hình PC (Sunshine + Moonlight)');

    const padIcoBox = h('span', 'fh-tray-ico', touchpadSvg(false));
    const padDot = h('span', 'fh-tray-dot');
    const padCell = h('span', 'fh-tray-cell', padIcoBox, padDot);
    const padBtn = h('button', 'fh-tray-btn fh-pad-btn', padCell);
    padBtn.type = 'button';
    padBtn.setAttribute('aria-label', tp('Chế độ Touchpad tốc độ cao'));
    padBtn.title = tp('Touchpad toàn màn hình (5 ngón để thoát)');

    const batIcoBox = h('span', 'fh-bat-ico', batterySvg(100, false));
    const batPctEl = h('span', 'fh-bat-pct', '—');
    const batPill = h('div', 'fh-bat-pill', batIcoBox, batPctEl);
    batPill.hidden = true;
    batPill.setAttribute('aria-label', tp('Pin điện thoại'));

    const tbTray = h('div', 'fh-tb-tray', micBtn, micAiBtn, camBtn, castBtn, padBtn, batPill);

    let lastBatSig = '';
    let lastBatReadAt = 0;
    const renderPhoneBattery = (force) => {
      const now = Date.now();
      if (!force && now - lastBatReadAt < 10000) return;
      lastBatReadAt = now;
      let level = -1;
      let plugged = false;
      if (bridge && typeof bridge.battery === 'function') {
        try {
          const b = JSON.parse(bridge.battery());
          if (b && typeof b.level === 'number' && b.level >= 0) {
            level = Math.max(0, Math.min(100, Math.round(b.level)));
            plugged = !!b.plugged;
          }
        } catch (_) {}
      }
      if (level < 0) {
        batPill.hidden = true;
        return;
      }
      batPill.hidden = false;
      const sig = `${level}:${plugged ? 1 : 0}`;
      if (sig === lastBatSig) return;
      lastBatSig = sig;
      batIcoBox.replaceChildren(batterySvg(level, plugged));
      setText(batPctEl, `${level}%`);
      batPill.classList.toggle('charging', plugged);
      batPill.classList.toggle('low', !plugged && level <= 20);
      batPill.classList.toggle('warn', !plugged && level > 20 && level <= 35);
      batPill.title = plugged ? `${tp('Pin điện thoại')}: ${level}% (${tp('Đang sạc')})` : `${tp('Pin điện thoại')}: ${level}%`;
    };

    const tbPinned = h('div', 'fh-tb-pinned', startBtn, searchBtn);
    const tbList = h('div', 'fh-tb-list', h('span', 'fh-tb-empty', tp('No running apps')));
    const taskbar = h('div', 'fh-taskbar', tbPinned, tbList, tbTray);
    taskbar.setAttribute('role', 'toolbar');
    taskbar.setAttribute('aria-label', tp('Running apps'));

    // --- Live Phone Microphone (with fallback to PC mic if PhoneMic is disabled) ---
    // Mic icon & 4-bar wave meter stay idle until the PC signals that the microphone is actively in use (privacy.mic === true).
    let micDeviceId = null;
    let micDeviceName = '';
    let micMuted = false;
    let micSignaledInUse = false;
    let micMuteBusy = false;
    let micMuteHoldUntil = 0;
    let lastMicStateFetch = 0;
    let micIcoMutedState = null;
    let micSmoothedLevel = 0;
    let micLevelTimer = 0;
    let micLevelBusy = false;
    const BAR_WEIGHTS = [0.68, 1.0, 0.84, 0.56];

    const phoneMicState = () => (D.state && D.state.phoneMic) || null;
    const usingPhoneMic = () => !!phoneMicState();

    const paintMicBars = (lvl) => {
      const active = micSignaledInUse && !micMuted;
      const clamped = active ? Math.max(0, Math.min(1, lvl)) : 0;
      micMeter.classList.toggle('muted', micMuted);
      micMeter.classList.toggle('idle', !micMuted && !micSignaledInUse);
      micMeter.classList.toggle('warn', active && clamped >= 0.68 && clamped < 0.88);
      micMeter.classList.toggle('hot', active && clamped >= 0.88);
      for (let i = 0; i < micBars.length; i++) {
        const v = !active ? 0.14 : Math.max(0.16, Math.min(1, clamped * BAR_WEIGHTS[i]));
        micBars[i].style.transform = `scaleY(${v.toFixed(3)})`;
      }
    };

    const renderMicTray = () => {
      const pm = phoneMicState();
      if (pm && Date.now() >= micMuteHoldUntil && typeof pm.muted === 'boolean') {
        micMuted = pm.muted;
      }
      const priv = D.state && D.state.privacy;
      const wasSignaled = micSignaledInUse;
      micSignaledInUse = pm
        ? (typeof pm.inUse === 'boolean' ? pm.inUse : !!(priv && priv.mic === true))
        : !!(priv && priv.mic === true);
      const inUse = !micMuted && micSignaledInUse;
      const apps = priv && Array.isArray(priv.micApps) ? priv.micApps : [];
      if (micIcoMutedState !== micMuted) {
        micIcoMutedState = micMuted;
        micIcoBox.replaceChildren(micSvg(micMuted));
      }
      micBtn.classList.toggle('muted', micMuted);
      micBtn.classList.toggle('in-use', inUse);
      micBtn.classList.toggle('idle', !micMuted && !inUse);
      micBtn.setAttribute('aria-pressed', String(micMuted));
      if (!inUse) {
        micSmoothedLevel = 0;
        paintMicBars(0);
      } else if (!wasSignaled && alive) {
        // PC just signaled mic is in use: kick off level meter polling right away.
        clearTimeout(micLevelTimer);
        pollMicLevels();
      }
      if (pm) {
        const outLabel = pm.output ? ` → ${pm.output}` : '';
        const codecTag = pm.codec ? ` · ${String(pm.codec).toUpperCase()}` : '';
        const routeTag = pm.route && pm.route !== 'none' ? ` (${String(pm.route).toUpperCase()})` : '';
        const aiOn = pm.noiseSuppression !== false;
        micAiBtn.hidden = false;
        micAiBtn.classList.toggle('in-use', aiOn);
        micAiBtn.classList.toggle('idle', !aiOn);
        micAiBtn.setAttribute('aria-pressed', String(aiOn));
        micAiBtn.title = aiOn ? tp('Lọc ồn AI (RNNoise): Đang bật — ấn để tắt') : tp('Lọc ồn AI (RNNoise): Đang tắt — ấn để bật');
        if (micMuted) {
          micBtn.title = `${tp('Mic điện thoại')}${outLabel}${codecTag}${routeTag} · ${tp('Đã tắt tiếng (ấn để bật)')}`;
        } else if (inUse) {
          micBtn.title = apps.length
            ? `${tp('Mic điện thoại')}${outLabel}${codecTag}${routeTag} · ${tp('Đang dùng')}: ${apps.join(', ')}`
            : `${tp('Mic điện thoại')}${outLabel}${codecTag}${routeTag} · ${tp('Đang được sử dụng')}`;
        } else if (pm.live || pm.state === 'standby') {
          micBtn.title = `${tp('Mic điện thoại')}${outLabel}${codecTag} · ${tp('Đang nghỉ — tự bật khi PC dùng mic')}`;
        } else {
          micBtn.title = `${tp('Mic điện thoại')} · ${pm.problem || pm.text || pm.state || tp('Đang kết nối…')}`;
        }
      } else {
        micAiBtn.hidden = true;
        const baseName = micDeviceName || tp('Microphone');
        if (micMuted) {
          micBtn.title = `${baseName} · ${tp('Đã tắt tiếng (ấn để bật)')}`;
        } else if (inUse) {
          micBtn.title = apps.length ? `${baseName} · ${tp('Đang dùng')}: ${apps.join(', ')}` : `${baseName} · ${tp('Đang được sử dụng')}`;
        } else {
          micBtn.title = `${baseName} · ${tp('Chờ ứng dụng sử dụng (ấn để tắt mic)')}`;
        }
      }
    };

    const loadMicDevice = async (force) => {
      if (!alive || usingPhoneMic()) return;
      const now = Date.now();
      if (!force && now - lastMicStateFetch < 5000) return;
      lastMicStateFetch = now;
      try {
        const deck = await deckState(!!force, true);
        if (!alive || usingPhoneMic() || !deck || !deck.audio || !Array.isArray(deck.audio.devices)) return;
        const inputs = deck.audio.devices.filter((d) => d && d.direction === 'input');
        const chosen = inputs.find((d) => d.default) || inputs[0];
        if (!chosen) return;
        micDeviceId = chosen.id;
        micDeviceName = chosen.name || '';
        if (Date.now() >= micMuteHoldUntil && typeof chosen.muted === 'boolean') {
          micMuted = chosen.muted;
        }
        renderMicTray();
        if (micSignaledInUse && !micMuted && typeof chosen.peak === 'number') {
          const lv = meterLevel(chosen.peak);
          micSmoothedLevel = Math.max(lv, micSmoothedLevel * 0.72);
          paintMicBars(micSmoothedLevel);
        }
      } catch (_) {}
    };

    const pollMicLevels = async () => {
      micLevelTimer = 0;
      if (!alive) return;
      if (document.hidden || !box.isConnected) {
        micLevelTimer = setTimeout(pollMicLevels, 700);
        return;
      }
      if (!micSignaledInUse || micMuted) {
        micSmoothedLevel = 0;
        paintMicBars(0);
        micLevelTimer = setTimeout(pollMicLevels, 600);
        return;
      }
      const pmMode = usingPhoneMic();
      if (!pmMode && !micDeviceId) {
        await loadMicDevice(false);
      }
      if (micSignaledInUse && !micMuted && (pmMode || micDeviceId) && !micLevelBusy) {
        micLevelBusy = true;
        try {
          const data = await api('/controls/levels', 'GET', 1800);
          if (alive && data && micSignaledInUse && !micMuted) {
            let rawLv = 0;
            if (data.phoneMic && typeof data.phoneMic.peak === 'number') {
              rawLv = meterLevel(data.phoneMic.peak);
              if (Date.now() >= micMuteHoldUntil && typeof data.phoneMic.muted === 'boolean' && data.phoneMic.muted !== micMuted) {
                micMuted = data.phoneMic.muted;
                renderMicTray();
              }
            } else if (!pmMode && Array.isArray(data.devices)) {
              const dev = data.devices.find((d) => d && d.id === micDeviceId);
              rawLv = dev ? meterLevel(dev.peak) : 0;
            }
            micSmoothedLevel = rawLv >= micSmoothedLevel ? rawLv : micSmoothedLevel * 0.62 + rawLv * 0.38;
            if (micSmoothedLevel < 0.02) micSmoothedLevel = 0;
            paintMicBars(micSmoothedLevel);
          }
        } catch (_) {
          micSmoothedLevel *= 0.5;
          paintMicBars(micSmoothedLevel);
        } finally {
          micLevelBusy = false;
        }
      } else {
        micSmoothedLevel = 0;
        paintMicBars(0);
      }
      if (alive) micLevelTimer = setTimeout(pollMicLevels, micSignaledInUse && !micMuted ? 140 : 600);
    };

    micBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      if (micMuteBusy) return;
      haptic();
      const pmMode = usingPhoneMic();
      if (!pmMode && !micDeviceId) await loadMicDevice(true);
      if (!pmMode && !micDeviceId) return;
      const nextMuted = !micMuted;
      micMuted = nextMuted;
      micMuteHoldUntil = Date.now() + 1400;
      micSmoothedLevel = 0;
      renderMicTray();
      paintMicBars(0);
      micMuteBusy = true;
      try {
        if (pmMode) {
          const res = await api(`/phone-mic/mute?muted=${nextMuted}`, 'POST');
          if (res && typeof res.muted === 'boolean') {
            micMuted = res.muted;
            if (D.state && D.state.phoneMic) D.state.phoneMic.muted = res.muted;
            renderMicTray();
          }
        } else {
          await deckCommand('device', { id: micDeviceId, muted: nextMuted });
          invalidateDeckState();
          setTimeout(() => loadMicDevice(true), 250);
        }
      } catch (_) {
        micMuteHoldUntil = 0;
        if (!pmMode) loadMicDevice(true);
      } finally {
        micMuteBusy = false;
      }
    });

    let micAiBusy = false;
    micAiBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      if (micAiBusy) return;
      micAiBusy = true;
      haptic();
      try {
        const res = await api('/phone-mic/noise-suppression', 'POST');
        if (res && typeof res.noiseSuppression === 'boolean' && D.state && D.state.phoneMic) {
          D.state.phoneMic.noiseSuppression = res.noiseSuppression;
          renderMicTray();
        }
      } catch (_) {}
      micAiBusy = false;
    });

    // --- Live Camera status, Phone Webcam (Native Win11 Virtual Camera / OBS fallback) & Zero-BW Native Viewfinder ---
    const hasNativePhoneCam = !!(bridge && typeof bridge.hasNativePhoneMedia === 'function' && bridge.hasNativePhoneMedia());
    let nativeVfShown = false;
    const syncNativeViewfinder = (show) => {
      if (!hasNativePhoneCam || !bridge || typeof bridge.phoneCamViewfinder !== 'function') return;
      if (!show || document.hidden || !box.isConnected) {
        if (nativeVfShown) {
          nativeVfShown = false;
          try { bridge.phoneCamViewfinder(0, 0, 0, 0, 0, false); } catch (_) {}
        }
        return;
      }
      const r = camLayer.getBoundingClientRect();
      if (r.width < 40 || r.height < 40) return;
      const rad = parseFloat(getComputedStyle(depth).borderRadius) || 18;
      nativeVfShown = true;
      try { bridge.phoneCamViewfinder(r.left, r.top, r.width, r.height, rad, true); } catch (_) {}
    };
    let camActive = false;
    let camIcoActiveState = null;
    let camFrameTimer = 0;
    let camFrameBusy = false;
    let camLastSeq = 0;
    let camBlobUrl = null;
    let camToggling = false;
    let camHoldUntil = 0;
    let camHoldState = null;

    const clearCamBlob = () => {
      if (camBlobUrl) {
        URL.revokeObjectURL(camBlobUrl);
        camBlobUrl = null;
      }
      camImg.classList.remove('loaded');
      camImg.removeAttribute('src');
      camLastSeq = 0;
    };

    const pollCamFrame = async () => {
      camFrameTimer = 0;
      if (!alive || !camActive) return;
      if (document.hidden || !box.isConnected) {
        camFrameTimer = setTimeout(pollCamFrame, 500);
        return;
      }
      if (camFrameBusy) {
        camFrameTimer = setTimeout(pollCamFrame, 120);
        return;
      }
      camFrameBusy = true;
      let nextDelay = 100;
      try {
        const res = await fetch(`${API}/phone-webcam/frame?seq=${camLastSeq}`, { headers: PANEL_HEADERS });
        if (!alive || !camActive) return;
        if (res.status === 200) {
          const seqHdr = Number(res.headers.get('X-PhoneBox-Cam-Seq') || 0);
          const blob = await res.blob();
          if (alive && camActive && blob && blob.size > 0) {
            const nextUrl = URL.createObjectURL(blob);
            const oldUrl = camBlobUrl;
            camBlobUrl = nextUrl;
            camLastSeq = seqHdr || (camLastSeq + 1);
            camImg.onload = () => {
              camImg.classList.add('loaded');
              if (oldUrl && oldUrl !== nextUrl) URL.revokeObjectURL(oldUrl);
            };
            camImg.src = nextUrl;
          }
          nextDelay = 95;
        } else if (res.status === 204) {
          nextDelay = 120;
        } else {
          nextDelay = 450;
        }
      } catch (_) {
        nextDelay = 550;
      } finally {
        camFrameBusy = false;
      }
      if (alive && camActive) camFrameTimer = setTimeout(pollCamFrame, nextDelay);
    };

    const renderCameraState = () => {
      const livePw = D.state && D.state.phoneWebcam;
      if (camHoldState && livePw && livePw.enabled === camHoldState.enabled && livePw.facing === camHoldState.facing) {
        camHoldState = null;
        camHoldUntil = 0;
      }
      const pw = (camHoldState && Date.now() < camHoldUntil) ? camHoldState : (livePw || {});
      const priv = D.state && D.state.privacy;
      const phoneOn = pw.enabled === true;
      // Do not hijack the clock wallpaper with a PC-cam overlay when the user explicitly turned off PhoneBox Camera
      // while a Windows app (OBS/Camera/Teams) is still holding the virtual camera.
      const pcCamOn = !!(priv && priv.camera === true) && !pw.suppressed && !pw.consumerActive;
      const camApps = priv && Array.isArray(priv.cameraApps) ? priv.cameraApps : [];
      const active = phoneOn || pcCamOn;

      if (camIcoActiveState !== active) {
        camIcoActiveState = active;
        camIcoBox.replaceChildren(camSvg(active));
      }
      camBtn.classList.toggle('in-use', active);
      camBtn.classList.toggle('phone-cam', phoneOn);
      camBtn.setAttribute('aria-pressed', String(phoneOn));
      if (phoneOn) {
        const faceLbl = pw.facing === 'back' ? tp('Sau') : tp('Trước');
        camBtn.title = `${tp('Webcam điện thoại')} (${faceLbl})${pw.virtualCam ? ' · OBS Virtual Camera' : ''} — ${tp('ấn để tắt')}`;
      } else if (pcCamOn) {
        camBtn.title = camApps.length ? `${tp('Camera PC đang dùng')}: ${camApps.join(', ')}` : tp('Camera PC đang hoạt động');
      } else {
        camBtn.title = tp('Bật Webcam điện thoại (OBS Virtual Camera)');
      }

      const wasActive = camActive;
      camActive = active;
      depth.classList.toggle('cam-active', active);
      camActions.hidden = !phoneOn;
      camUsePhoneBtn.hidden = phoneOn || !pcCamOn;
      const wantNativeVf = phoneOn && hasNativePhoneCam && pw.viewfinder !== false;
      camShowVfBtn.hidden = !(phoneOn && hasNativePhoneCam && pw.viewfinder === false);

      if (phoneOn) {
        const faceLbl = pw.facing === 'back' ? tp('Sau') : tp('Trước');
        const vcamTag = pw.virtualCamKind === 'win11' ? ' · PhoneBox Cam' : (pw.virtualCam ? ' · OBS Cam' : '');
        const routeTag = pw.route && pw.route !== 'none' ? ` · ${String(pw.route).toUpperCase()}` : '';
        const resTag = pw.width && pw.height ? ` ${pw.height}p` : '';
        if (pw.state === 'live') {
          setText(camBadgeTxt, `LIVE · ${tp('Webcam ĐT')} (${faceLbl})${vcamTag}`);
          setText(camStatusTxt, wantNativeVf
            ? tp('Đang truyền trực tiếp…')
            : `${tp('Đang phát nền (đã ẩn xem trước)')}${resTag}${routeTag}`);
        } else if (pw.state === 'error') {
          setText(camBadgeTxt, tp('Webcam ĐT · Lỗi'));
          setText(camStatusTxt, pw.error || tp('Không mở được camera điện thoại'));
        } else {
          setText(camBadgeTxt, `${tp('Đang bật')} · ${tp('Webcam ĐT')} (${faceLbl})`);
          setText(camStatusTxt, tp('Đang khởi động camera điện thoại…'));
        }
      } else if (pcCamOn) {
        const appStr = camApps.length ? camApps.join(', ') : 'PC';
        setText(camBadgeTxt, `LIVE · ${appStr}`);
        setText(camStatusTxt, pw.pcCamState === 'busy'
          ? `${tp('Camera PC đang dùng bởi')} ${appStr}`
          : `${tp('Đang kết nối camera')} (${appStr})…`);
      }

      if (wantNativeVf) {
        // Zero-bandwidth native Camera2 TextureView handles preview directly on phone: stop HTTP JPEG polling!
        clearTimeout(camFrameTimer);
        clearCamBlob();
        requestAnimationFrame(() => syncNativeViewfinder(true));
      } else {
        syncNativeViewfinder(false);
        const needHttpPoll = (pcCamOn && !phoneOn) || (phoneOn && !hasNativePhoneCam);
        if (needHttpPoll && (!wasActive || !camFrameTimer)) {
          camLastSeq = 0;
          clearTimeout(camFrameTimer);
          pollCamFrame();
        } else if (!needHttpPoll) {
          clearTimeout(camFrameTimer);
          clearCamBlob();
        }
      }
    };

    const applyPhoneWebcamSnapshot = (res) => {
      if (!res || typeof res !== 'object') return;
      if (!D.state) D.state = {};
      D.state.phoneWebcam = res;
      camHoldState = res;
      camHoldUntil = Date.now() + 2000;
      if (!res.enabled) clearCamBlob();
      renderCameraState();
    };

    const nativeCamSnapshotHandler = (jsonText) => {
      try {
        const res = typeof jsonText === 'string' ? JSON.parse(jsonText) : jsonText;
        applyPhoneWebcamSnapshot(res);
      } catch (_) {}
    };
    window.onNativeCamSnapshot = nativeCamSnapshotHandler;

    const togglePhoneWebcam = async (forceOn) => {
      if (camToggling) return;
      camToggling = true;
      haptic();
      try {
        const q = typeof forceOn === 'boolean' ? `?on=${forceOn}` : '';
        const res = await api('/phone-webcam/toggle' + q, 'POST');
        applyPhoneWebcamSnapshot(res);
      } catch (_) {}
      camToggling = false;
    };

    camBtn.addEventListener('click', (e) => { e.stopPropagation(); togglePhoneWebcam(); });
    camStopBtn.addEventListener('click', (e) => { e.stopPropagation(); togglePhoneWebcam(false); });
    camUsePhoneBtn.addEventListener('click', (e) => { e.stopPropagation(); togglePhoneWebcam(true); });
    camShowVfBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      haptic();
      try {
        const res = await api('/phone-webcam/viewfinder?on=true', 'POST');
        if (res && typeof res === 'object') {
          if (!D.state) D.state = {};
          D.state.phoneWebcam = res;
          renderCameraState();
        }
      } catch (_) {}
    });
    camFlipBtn.addEventListener('click', async (e) => {
      e.stopPropagation();
      haptic();
      try {
        const res = await api('/phone-webcam/facing', 'POST');
        if (res && typeof res === 'object') {
          if (!D.state) D.state = {};
          D.state.phoneWebcam = res;
          camHoldState = res;
          camHoldUntil = Date.now() + 1800;
          clearCamBlob();
          renderCameraState();
          if (camActive) { clearTimeout(camFrameTimer); pollCamFrame(); }
        }
      } catch (_) {}
    });

    // --- Screen Cast (Sunshine on PC <-> Moonlight/Artemis on Android) ---
    let castToggling = false;
    let castHoldState = null;
    let castHoldUntil = 0;
    let castIcoActiveState = null;

    const currentCastState = () => {
      if (Date.now() < castHoldUntil && castHoldState) return castHoldState;
      return (D.state && D.state.screenCast) || null;
    };

    const renderScreenCastState = () => {
      const sc = currentCastState();
      const active = !!(sc && (sc.active === true || sc.sunshineRunning === true));
      const busy = !!(sc && (sc.state === 'starting' || sc.state === 'stopping')) || castToggling;
      if (castIcoActiveState !== active) {
        castIcoActiveState = active;
        castIcoBox.replaceChildren(castSvg(active));
      }
      castBtn.classList.toggle('in-use', active);
      castBtn.classList.toggle('busy', busy);
      castBtn.setAttribute('aria-pressed', String(active));
      if (busy) {
        castBtn.title = sc && sc.state === 'stopping'
          ? tp('Đang tắt Sunshine & Moonlight…')
          : tp('Đang bật Sunshine & mở Moonlight…');
      } else if (active) {
        castBtn.title = sc && sc.problem
          ? `${tp('Truyền màn hình')} · ${sc.problem}`
          : tp('Sunshine đang chạy · Ấn để tắt truyền màn hình');
      } else {
        castBtn.title = tp('Truyền màn hình PC (bật Sunshine + mở Moonlight)');
      }
    };

    const toggleScreenCast = async () => {
      if (castToggling) return;
      castToggling = true;
      haptic();
      const sc = currentCastState();
      const wantOn = !(sc && (sc.active === true || sc.sunshineRunning === true));
      castHoldState = { ...(sc || {}), state: wantOn ? 'starting' : 'stopping', active: wantOn };
      castHoldUntil = Date.now() + 5000;
      renderScreenCastState();
      try {
        const res = await api(`/screen-cast/toggle?on=${wantOn}`, 'POST', 15000);
        if (res && typeof res === 'object') {
          if (!D.state) D.state = {};
          D.state.screenCast = res;
          castHoldState = res;
          castHoldUntil = Date.now() + 2000;
          if (res.problem) {
            toast(res.problem, 'warn', tp('Truyền màn hình'), 4.5);
          } else if (res.active) {
            toast(tp('Đã bật Sunshine & mở Moonlight'), 'ok', tp('Truyền màn hình'), 2.5);
          } else {
            toast(tp('Đã tắt Sunshine & Moonlight'), 'ok', tp('Truyền màn hình'), 2.2);
          }
        }
      } catch (_) {
        castHoldState = null;
        castHoldUntil = 0;
        toast(tp('Không kết nối được Agent để bật/tắt Sunshine'), 'err', tp('Truyền màn hình'), 3);
      }
      castToggling = false;
      renderScreenCastState();
    };

    castBtn.addEventListener('click', (e) => { e.stopPropagation(); toggleScreenCast(); });

    const renderTouchpadBtn = (on) => {
      padIcoBox.replaceChildren(touchpadSvg(on));
      padBtn.classList.toggle('in-use', on);
      padBtn.setAttribute('aria-pressed', String(on));
    };
    initTouchpadMode(renderTouchpadBtn);
    renderTouchpadBtn(isTouchpadModeActive());
    padBtn.addEventListener('click', (e) => {
      e.stopPropagation();
      openTouchpadMode();
    });

    let appsSig = '';
    let appsPending = false;
    let lastAppsFetch = 0;

    const renderRunningApps = (apps, fallbackDeck) => {
      const list = Array.isArray(apps) ? apps : [];
      const sig = JSON.stringify(list.map((a) => [a.id, a.name, !!a.active, !!a.hasIcon, !!fallbackDeck]));
      if (sig === appsSig) return;
      appsSig = sig;
      if (!list.length) {
        tbList.replaceChildren(h('span', 'fh-tb-empty', online === false ? tp('PC not connected') : tp('No running apps')));
        return;
      }
      tbList.replaceChildren(...list.map((app) => {
        const btn = h('button', 'fh-app-btn' + (app.active ? ' active' : ''));
        btn.type = 'button';
        btn.title = app.title && app.title !== app.name ? `${app.name} — ${app.title}` : (app.name || app.process || '');
        btn.setAttribute('aria-label', app.name || app.process || 'App');
        btn.setAttribute('aria-pressed', String(!!app.active));
        const mono = h('span', 'fh-app-mono', monogram(app.name || app.process));
        if (!fallbackDeck && app.hasIcon !== false) {
          const cachedUrl = RUNNING_ICON_CACHE.get(app.id);
          if (typeof cachedUrl === 'string') {
            const ico = h('img', 'fh-app-ico');
            ico.alt = '';
            ico.decoding = 'async';
            ico.src = cachedUrl;
            ico.addEventListener('error', () => { if (ico.isConnected) ico.replaceWith(mono); });
            btn.append(ico);
          } else {
            btn.append(mono);
            if (cachedUrl !== false) {
              loadRunningAppIcon(app.id).then((blobUrl) => {
                if (!alive || !blobUrl || !btn.isConnected) return;
                const ico = h('img', 'fh-app-ico');
                ico.alt = '';
                ico.decoding = 'async';
                ico.addEventListener('load', () => {
                  if (mono.isConnected) mono.replaceWith(ico);
                });
                ico.src = blobUrl;
              });
            }
          }
        } else {
          btn.append(mono);
        }
        let holdTimer = 0;
        let armTimer = 0;
        let holdStart = null;
        let suppressClick = false;
        const clearHold = () => {
          clearTimeout(holdTimer);
          clearTimeout(armTimer);
          holdTimer = 0;
          armTimer = 0;
          holdStart = null;
          btn.classList.remove('holding');
        };
        const killAppProcess = async () => {
          const procName = String(app.process || app.name || '').replace(/\.exe$/i, '').trim();
          if (!procName) return;
          haptic();
          try {
            const res = await fetch(`${API}/procs/kill?name=${encodeURIComponent(procName)}`, {
              method: 'POST',
              headers: PANEL_HEADERS,
            });
            const data = await res.json().catch(() => null);
            if (res.ok && data && data.killed > 0) {
              toast(`${tp('Đã kết thúc')} ${app.name || procName}`, 'ok', tp('Taskbar'), 2.2);
              setTimeout(() => loadRunningApps(true), 300);
            } else {
              const reason = (data && data.error) || tp('Không thể kết thúc tiến trình này');
              toast(reason, 'warn', app.name || procName, 3);
            }
          } catch (_) {
            toast(tp('Không kết nối được Agent'), 'err', app.name || procName, 2.6);
          }
        };
        btn.addEventListener('contextmenu', (e) => { e.preventDefault(); });
        btn.addEventListener('pointerdown', (e) => {
          if (e.pointerType === 'mouse' && e.button !== 0) return;
          suppressClick = false;
          clearHold();
          holdStart = { id: e.pointerId, x: e.clientX, y: e.clientY };
          armTimer = setTimeout(() => {
            if (holdStart) btn.classList.add('holding');
          }, 160);
          holdTimer = setTimeout(() => {
            if (!holdStart) return;
            suppressClick = true;
            clearHold();
            killAppProcess();
          }, 550);
        });
        btn.addEventListener('pointermove', (e) => {
          if (!holdStart || e.pointerId !== holdStart.id) return;
          if (Math.abs(e.clientX - holdStart.x) > 10 || Math.abs(e.clientY - holdStart.y) > 10) {
            clearHold();
          }
        });
        btn.addEventListener('pointerup', (e) => {
          if (holdStart && e.pointerId === holdStart.id) clearHold();
        });
        btn.addEventListener('pointercancel', clearHold);
        btn.addEventListener('pointerleave', clearHold);
        btn.addEventListener('click', async (e) => {
          e.stopPropagation();
          if (suppressClick) {
            suppressClick = false;
            return;
          }
          haptic();
          const wasActive = btn.classList.contains('active');
          tbList.querySelectorAll('.fh-app-btn.active').forEach((el) => {
            el.classList.remove('active');
            el.setAttribute('aria-pressed', 'false');
          });
          if (!wasActive) {
            btn.classList.add('active');
            btn.setAttribute('aria-pressed', 'true');
          }
          try {
            if (fallbackDeck) {
              await api(`/controls/command/action?id=${encodeURIComponent(app.id)}&op=focus`, 'POST');
            } else {
              const res = await api(`/controls/running-apps/focus?id=${encodeURIComponent(app.id)}`, 'POST');
              if (res && typeof res.minimized === 'boolean') {
                btn.classList.toggle('active', !res.minimized);
                btn.setAttribute('aria-pressed', String(!res.minimized));
              }
            }
          } catch (_) {}
          setTimeout(() => loadRunningApps(true), 250);
        });
        return btn;
      }));
    };

    const loadRunningApps = async (force) => {
      if (!alive || appsPending) return;
      const now = Date.now();
      if (!force && now - lastAppsFetch < 3500) return;
      appsPending = true;
      lastAppsFetch = now;
      try {
        const res = await fetch(`${API}/controls/running-apps`, { headers: PANEL_HEADERS });
        if (!alive) return;
        if (res.ok) {
          const data = await res.json();
          if (data && data.supported !== false) {
            renderRunningApps(data.apps || [], false);
            return;
          }
        }
        // Fallback for non-Windows hosts: reuse Control Deck app-dock items.
        const deck = await deckState();
        if (!alive) return;
        const deckApps = [...(deck.actions || []), ...(deck.shortcuts || []).map((s) => ({ ...s, id: 'shortcut:' + s.id }))]
          .filter((item) => item.kind === 'app' || item.kind === 'shortcut')
          .map((item) => ({ id: item.id, name: item.name, process: item.name, title: item.state || '', active: item.state === 'Running', hasIcon: false }));
        renderRunningApps(deckApps, true);
      } catch (_) {
        // Keep last good taskbar icons on transient network drop.
      } finally {
        appsPending = false;
      }
    };

    main.append(depth, right);
    root.append(main, taskbar);
    box.append(root);

    syncDepthWallpaper();
    renderClock();
    renderWeather();
    requestAnimationFrame(syncLyricBottom);
    renderMedia();
    renderStats();
    renderAgyLive();
    renderPhoneBattery(true);
    renderMicTray();
    renderCameraState();
    renderScreenCastState();
    paintMicBars(0);
    loadRunningApps(true);
    loadMicDevice(true);
    pollMicLevels();

    let lastAgyTickAt = 0;
    return {
      update(kind) {
        if (kind === 'fast') {
          renderMediaFast();
          return;
        }
        if (kind === 'weather') {
          renderWeather();
          return;
        }
        if (kind === 'work') {
          renderAgyLive();
          return;
        }
        if (kind === 'tick') {
          renderClock();
          syncDepthWallpaper();
          loadRunningApps(false);
          loadMicDevice(false);
          renderMicTray();
          renderCameraState();
          renderScreenCastState();
          renderPhoneBattery(false);
          if (agyHasLive) renderAgyLive();
          const now = Date.now();
          if (now - lastAgyTickAt >= 15000) {
            lastAgyTickAt = now;
            renderStats();
          }
          return;
        }
        if (kind === 'media') {
          renderMedia();
          return;
        }
        if (kind === 'state') {
          syncDepthWallpaper();
          renderMedia();
          renderStats();
          renderAgyLive();
          renderMicTray();
          renderCameraState();
          renderScreenCastState();
          return;
        }
        if (kind === 'quotas') {
          renderStats();
        }
      },
      destroy() {
        alive = false;
        clearTimeout(volSendTimer);
        clearTimeout(volAutoHideTimer);
        clearTimeout(micLevelTimer);
        clearTimeout(camFrameTimer);
        clearTimeout(lrcSwapTimer);
        clearTimeout(lrcNextTimer);
        clearTimeout(lrcWxShowTimer);
        if (wxRo) wxRo.disconnect();
        if (window.onNativeCamSnapshot === nativeCamSnapshotHandler) delete window.onNativeCamSnapshot;
        syncNativeViewfinder(false);
        clearCamBlob();
      },
    };
  },
};
