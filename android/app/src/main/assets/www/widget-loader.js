
// Lazy widget module loader: maps each widget type to its ES module so the phone
// only downloads, parses, and compiles widgets actually used on opened pages.
import { W, isPluginType } from './registry.js';

const TYPE_MODULE = {
  // basic.js
  clock: './widgets/basic.js',
  weather: './widgets/basic.js',
  forecast: './widgets/basic.js',
  media: './widgets/basic.js',
  stat: './widgets/basic.js',
  gauge: './widgets/basic.js',
  chart: './widgets/basic.js',
  meters: './widgets/basic.js',
  quotas: './widgets/basic.js',
  codexbar: './widgets/basic.js',
  sessions: './widgets/basic.js',
  'llama-swap': './widgets/basic.js',
  github: './widgets/basic.js',
  processes: './widgets/basic.js',
  shortcuts: './widgets/basic.js',
  button: './widgets/basic.js',
  worldclock: './widgets/basic.js',
  calendar: './widgets/basic.js',
  pomodoro: './widgets/basic.js',
  focushistory: './widgets/basic.js',
  countdown: './widgets/basic.js',
  note: './widgets/basic.js',
  pagebuttons: './widgets/basic.js',
  label: './widgets/basic.js',
  command: './widgets/basic.js',
  push: './widgets/basic.js',
  mqtt: './widgets/basic.js',
  inbox: './widgets/basic.js',

  // pc.js
  html: './widgets/pc.js',
  hadash: './widgets/pc.js',
  batteries: './widgets/pc.js',
  obs: './widgets/pc.js',
  'discord-bar': './widgets/pc.js',
  'discord-chat': './widgets/pc.js',
  'discord-pings': './widgets/pc.js',
  discord: './widgets/pc.js',
  steam: './widgets/pc.js',
  'steam-activity': './widgets/pc.js',
  ha: './widgets/pc.js',
  docker: './widgets/pc.js',
  apps: './widgets/pc.js',
  agenda: './widgets/pc.js',
  onair: './widgets/pc.js',
  'meeting-status': './widgets/pc.js',
  battery: './widgets/pc.js',
  pcswitch: './widgets/pc.js',
  topprocs: './widgets/pc.js',
  quotaring: './widgets/pc.js',
  volume: './widgets/pc.js',
  rules: './widgets/pc.js',
  chargecare: './widgets/pc.js',
  nextup: './widgets/pc.js',
  cpu: './widgets/pc.js',
  gpu: './widgets/pc.js',

  // time.js
  analog: './widgets/time.js',
  progress: './widgets/time.js',
  stopwatch: './widgets/time.js',
  timer: './widgets/time.js',
  alarm: './widgets/time.js',
  counter: './widgets/time.js',
  'water-intake': './widgets/time.js',
  breathe: './widgets/time.js',
  quote: './widgets/time.js',
  checklist: './widgets/time.js',
  wordclock: './widgets/time.js',

  // sky.js
  sun: './widgets/sky.js',
  air: './widgets/sky.js',
  moon: './widgets/sky.js',

  // web.js
  hackernews: './widgets/web.js',
  feeds: './widgets/web.js',
  exchange: './widgets/web.js',
  crypto: './widgets/web.js',
  stocks: './widgets/web.js',
  guba: './widgets/web.js',
  image: './widgets/web.js',

  // controls.js
  'audio-mixer': './widgets/controls.js',
  'app-volume': './widgets/controls.js',
  'device-volume': './widgets/controls.js',
  'audio-balance': './widgets/controls.js',
  'audio-meter': './widgets/controls.js',
  equalizer: './widgets/controls.js',
  'panic-mute': './widgets/controls.js',
  'mics-camera-off': './widgets/controls.js',
  microphone: './widgets/controls.js',
  'audio-inputs': './widgets/controls.js',
  'audio-outputs': './widgets/controls.js',
  'audio-devices': './widgets/controls.js',
  'push-to-talk': './widgets/controls.js',
  'audio-profiles': './widgets/controls.js',
  'audio-ducking': './widgets/controls.js',
  'media-sources': './widgets/controls.js',
  'media-remote': './widgets/controls.js',
  'media-seek': './widgets/controls.js',
  'media-modes': './widgets/controls.js',
  'media-sleep': './widgets/controls.js',
  brightness: './widgets/controls.js',
  'power-plans': './widgets/controls.js',
  desktops: './widgets/controls.js',
  'system-keys': './widgets/controls.js',
  'power-controls': './widgets/controls.js',
  'pc-listen': './widgets/controls.js',
  'spotify-library': './widgets/controls.js',
  'meeting-timer': './widgets/controls.js',
  trackpad: './widgets/controls.js',

  // individual widget modules
  'fluent-home': './widgets/fluent-home.js',
  'ai-live': './widgets/ai-live.js',
  stack: './widgets/stack.js',
  photos: './widgets/photos.js',
  'app-console': './widgets/console.js',
  numpad: './widgets/numpad/widget.js',
  dictate: './widgets/dictate.js',
  camera: './widgets/camera.js',
  spectrum: './widgets/spectrum.js',
  games: './widgets/games.js',
  'steam-library': './widgets/steam-library.js',
  lyrics: './widgets/lyrics.js',
  clipboard: './widgets/clipboard.js',
  'prayer-times': './widgets/prayer-times.js',
  slack: './widgets/slack.js',
  trello: './widgets/trello.js',
  gitea: './widgets/gitea.js',
  mail: './widgets/mail.js',
  klipper: './widgets/klipper.js',
  'github-stars': './widgets/github-stars.js',
  'hermes-office': './widgets/hermes.js',
  bambu: './widgets/bambu.js',
  octoprint: './widgets/octoprint.js',
  truenas: './widgets/truenas.js',
  websites: './widgets/websites.js',
  jellyfin: './widgets/jellyfin.js',
  isp: './widgets/isp.js',
  lights: './widgets/lights.js',
  'computer-time': './widgets/computer-time.js',
  pet: './widgets/pet.js',
  phoneapps: './widgets/phoneapps.js',
  'phone-queue': './widgets/phone-queue.js',
  'ha-voice': './widgets/ha-voice.js',
  basalt: './widgets/basalt.js',
};

const inflight = new Map();

function importMod(path) {
  let p = inflight.get(path);
  if (!p) {
    p = import(path).catch((err) => {
      inflight.delete(path);
      console.warn('widget-loader:', path, err);
    });
    inflight.set(path, p);
  }
  return p;
}

function collectTypes(widgets, out) {
  if (!Array.isArray(widgets)) return;
  for (const w of widgets) {
    if (!w || typeof w.type !== 'string') continue;
    const type = w.type.trim();
    if (!type) continue;
    out.add(type);
    if (type === 'stack' && w.options && w.options.widgets) {
      const raw = w.options.widgets;
      let list = [];
      if (Array.isArray(raw)) list = raw;
      else if (typeof raw === 'string') {
        const s = raw.trim();
        if (s.startsWith('[') && s.endsWith(']')) {
          try { list = JSON.parse(s); } catch (_) { list = s.split('\n'); }
        } else {
          list = s.split(/[\n,]+/).map((x) => x.trim()).filter(Boolean);
        }
      }
      for (const item of list) {
        if (typeof item === 'string' && item.trim()) out.add(item.trim());
        else if (item && typeof item === 'object' && item.type) out.add(String(item.type).trim());
      }
    }
  }
}

export function modulesNeeded(widgets) {
  const types = new Set();
  collectTypes(widgets, types);
  const paths = new Set();
  for (const type of types) {
    if (W[type]) continue;
    if (isPluginType(type)) {
      if (!W['plugin:*']) paths.add('./widgets/plugin.js');
      continue;
    }
    const mod = TYPE_MODULE[type];
    if (mod) {
      paths.add(mod);
    } else {
      // Unmapped types (e.g. dynamic Control Deck action groups) live in controls.js
      paths.add('./widgets/controls.js');
    }
  }
  return [...paths];
}

export function ensureWidgetModules(widgets) {
  const paths = modulesNeeded(widgets);
  if (paths.length === 0) return null;
  return Promise.all(paths.map(importMod));
}
