// High-speed full-screen button-free Touchpad mode for PhoneBox.
// Implements a strict Gesture Finite State Machine (IDLE, PENDING_1F, MOVE_1F, DRAG_1F,
// PENDING_2F, SCROLL_2F, PINCH_2F, MULTI_3F_PLUS, DRAINING) with:
// - 4-layer accidental 1-finger tap rejection (Landing Grace, Touch Slop, DRAINING + Cooldown, Edge Curtain)
// - Pinch-averse 2-finger Scroll vs. Pinch disambiguation via per-finger vector cosine similarity
// - Strict ±30° single-axis 2-finger scroll rail lock + exponential kinetic inertia with hold-to-stop
// - Speed-adaptive One Euro (1€) pointer filter + velocity acceleration + sub-pixel remainder accumulation
// - Zero-backlog native WebSocket dispatch (bridge.trackpad / trackpadLink) and 5-finger instant exit.

import { buzz, haptic, tp } from './main.js';
import { trackpadLink } from './widgets/trackpad-link.js';

// Core FSM & anti-misclick parameters (tuned per virtual_touchpad_feel_optimization_spec.md)
const LANDING_GRACE_MS = 40;
const TOUCH_SLOP_PX = 10;
const FAST_MOVE_SLOP_PX = 16;
const TAP_MAX_MS = 200;
const TAP_2F_MAX_MS = 185;
const TOUCH_SLOP_2F_PX = 8;
const TOUCH_SLOP_2F_FINGER_PX = 10;
const DOUBLE_TAP_WINDOW_MS = 350;
const POST_GESTURE_COOLDOWN_MS = 100;
const EDGE_CURTAIN_PX = 14;

// 2-finger Scroll vs. Pinch disambiguation & single-axis rail lock
const SCROLL_START_PX = 8;
const PINCH_START_PX = 44;
const PINCH_MIN_FINGER_MOVE_PX = 12;
const PINCH_DOMINANCE_RATIO = 2.0;
const PINCH_STEP_PX = 44;
export const SCROLL_HORIZ_LOCK_DEG = 30;
const SCROLL_HORIZ_TAN = Math.tan((SCROLL_HORIZ_LOCK_DEG * Math.PI) / 180);

// Kinetic scroll inertia & multi-finger swipe thresholds
const SCROLL_VEL_WINDOW_MS = 85;
const SCROLL_PAUSE_CUTOFF_MS = 75;
const SCROLL_INERTIA_TAU_MS = 210;
const SCROLL_INERTIA_MIN_START = 0.14; // px/ms
const SCROLL_INERTIA_MIN_STOP = 0.025; // px/ms
const SCROLL_INERTIA_MAX_V = 4.2; // px/ms
const SWIPE_MULTI_PX = 44;

// 1€ Filter & pointer velocity estimation
const ONE_EURO_MIN_CUTOFF = 1.2;
const ONE_EURO_BETA = 0.04;
const ONE_EURO_D_CUTOFF = 1.0;
const POINTER_VEL_WINDOW_MS = 42;
const POINTER_SPEED = 1.1; // +10% global pointer speed multiplier

// Resolve 2-finger scroll rail: within ±30° of horizontal locks strictly to X; otherwise locks strictly to Y.
export function resolveScrollAxis(dx, dy) {
  return Math.abs(dy) <= Math.abs(dx) * SCROLL_HORIZ_TAN ? 'x' : 'y';
}

// Smooth Precision-Touchpad-style velocity-adaptive acceleration curve (px/ms -> multiplier)
export function accelMultiplier(velocityPxPerMs) {
  const v = Math.max(0, Number(velocityPxPerMs) || 0);
  const base = v < 0.22
    // Sub-pixel precision zone for accurate targeting of small UI elements
    ? (1.05 + v * 1.45)
    // Smooth ballistic ramp for crossing large monitors in one quick flick
    : Math.min(4.8, 1.37 + Math.pow(v - 0.22, 1.34) * 1.88);
  return base * POINTER_SPEED;
}

// One Euro (1€) speed-adaptive low-pass filter for noisy touch input (Casiez, Roussel & Vogel)
export class OneEuroFilter {
  constructor(minCutoff = ONE_EURO_MIN_CUTOFF, beta = ONE_EURO_BETA, dCutoff = ONE_EURO_D_CUTOFF) {
    this.minCutoff = minCutoff;
    this.beta = beta;
    this.dCutoff = dCutoff;
    this.prevX = null;
    this.prevDx = 0;
    this.prevTime = null;
  }

  reset() {
    this.prevX = null;
    this.prevDx = 0;
    this.prevTime = null;
  }

  _alpha(cutoff, dtSec) {
    const tau = 1.0 / (2 * Math.PI * cutoff);
    return 1.0 / (1.0 + tau / dtSec);
  }

  filter(x, timestampMs) {
    if (this.prevX === null || this.prevTime === null) {
      this.prevX = x;
      this.prevTime = timestampMs;
      return x;
    }
    const dtSec = Math.max((timestampMs - this.prevTime) / 1000, 1e-4);
    const rawDx = (x - this.prevX) / dtSec;
    const aD = this._alpha(this.dCutoff, dtSec);
    const smoothedDx = aD * rawDx + (1 - aD) * this.prevDx;
    const cutoff = this.minCutoff + this.beta * Math.abs(smoothedDx);
    const a = this._alpha(cutoff, dtSec);
    const filteredX = a * x + (1 - a) * this.prevX;
    this.prevX = filteredX;
    this.prevDx = smoothedDx;
    this.prevTime = timestampMs;
    return filteredX;
  }
}

let overlay = null;
let statusPill = null;
let hintEl = null;
let ringPool = [];
let active = false;
let link = null;
let onChangeCb = null;

// Gesture FSM state:
// idle | pending-1f | move | drag | two-pending | scroll | pinch | multi | draining | exiting
let mode = 'idle';
let peakFingers = 0;
let gestureStartAt = 0;
let twoFingerStartAt = 0;
let lastMoveAt = 0;
let cooldownUntil = 0;
let startedInEdgeCurtain = false;

let startPos = null;       // { x, y } initial point / centroid
let lastFilteredPos = null; // { x, y } 1€ filtered 1-finger pos
let maxDist1f = 0;
let maxTravel2f = 0;
let maxFingerMove2f = 0;
let maxSpanDelta2f = 0;
let totalTravel = 0;

// 2-finger origin anchors (keyed by touch.identifier) for vector cosine disambiguation
let origin2f = null;       // { id1, x1, y1, id2, x2, y2, cx, cy, span }
let lastCentroid = null;
let lastPinchDist = 0;
let pinchAccum = 0;
let multiFired = false;
let dragHeld = false;
let lastSingleTapAt = 0;
let lastSingleTapPos = null;
let pendingClickTimer = 0;

// 1€ filters & sliding-window velocity history
const filterX = new OneEuroFilter();
const filterY = new OneEuroFilter();
let pointerHistory = [];

// 2-finger single-axis rail lock (never scrolls X and Y simultaneously once locked)
let scrollAxis = null; // null | 'x' | 'y'
let scrollSamples = []; // { t, dx, dy } for clean windowed momentum

// Sub-pixel remainders so slow micro-movements never drop fractional pixels
let remX = 0;
let remY = 0;
let scrollRemX = 0;
let scrollRemY = 0;

// Inertial 2-finger scroll momentum (px/ms along the locked axis)
let inertiaVx = 0;
let inertiaVy = 0;
let inertiaAxis = null;
let inertiaRaf = 0;
let hintTimer = 0;
let statusTimer = 0;

function stopInertia() {
  if (inertiaRaf) {
    cancelAnimationFrame(inertiaRaf);
    inertiaRaf = 0;
  }
  inertiaVx = 0;
  inertiaVy = 0;
  inertiaAxis = null;
  scrollSamples.length = 0;
}

function flashStatus(label) {
  if (!statusPill) return;
  statusPill.textContent = label;
  statusPill.classList.add('on');
  clearTimeout(statusTimer);
  statusTimer = setTimeout(() => statusPill?.classList.remove('on'), 950);
}

function sendMsg(msg) {
  if (!link) return;
  link.send(msg);
}

function isInEdgeCurtain(x, y) {
  const rect = overlay ? overlay.getBoundingClientRect() : null;
  const w = (rect && rect.width > 0) ? rect.width : window.innerWidth;
  const h = (rect && rect.height > 0) ? rect.height : window.innerHeight;
  return x < EDGE_CURTAIN_PX || x > w - EDGE_CURTAIN_PX || y > h - EDGE_CURTAIN_PX;
}

function pointerVelocity(x, y, now, fallbackDist, fallbackDt) {
  pointerHistory.push({ t: now, x, y });
  while (pointerHistory.length > 2 && now - pointerHistory[0].t > POINTER_VEL_WINDOW_MS) {
    pointerHistory.shift();
  }
  const oldest = pointerHistory[0];
  const span = now - oldest.t;
  if (span >= 4) {
    return Math.hypot(x - oldest.x, y - oldest.y) / span;
  }
  const dt = Math.max(4, Math.min(48, fallbackDt || 16));
  return fallbackDist / dt;
}

function flushMove(dx, dy, velocity) {
  const dist = Math.hypot(dx, dy);
  if (dist < 0.01) return;
  const mult = accelMultiplier(velocity);
  remX += dx * mult;
  remY += dy * mult;
  const ix = Math.trunc(remX);
  const iy = Math.trunc(remY);
  if (ix !== 0 || iy !== 0) {
    remX -= ix;
    remY -= iy;
    sendMsg({ type: 'move', dx: ix, dy: iy });
  }
}

function flushScroll(dx, dy, axis) {
  // Enforce strict single-axis output when locked so X and Y never fire together
  if (axis === 'y') {
    dx = 0;
    scrollRemX = 0;
  } else if (axis === 'x') {
    dy = 0;
    scrollRemY = 0;
  }
  // High-resolution fractional Windows wheel deltas (positive wheel delta = scroll up)
  if (dy !== 0) {
    scrollRemY += dy * 6.8;
    const iy = Math.trunc(scrollRemY);
    if (iy !== 0) {
      scrollRemY -= iy;
      sendMsg({ type: 'scroll', dx: 0, dy: iy, delta: iy });
    }
  }
  if (dx !== 0) {
    scrollRemX += -dx * 5.2;
    const ix = Math.trunc(scrollRemX);
    if (ix !== 0) {
      scrollRemX -= ix;
      sendMsg({ type: 'hscroll', dx: ix, dy: 0, delta: ix });
    }
  }
}

function recordScrollSample(dx, dy, now) {
  if (dx === 0 && dy === 0) return;
  scrollSamples.push({ t: now, dx, dy });
  while (scrollSamples.length > 0 && now - scrollSamples[0].t > SCROLL_VEL_WINDOW_MS) {
    scrollSamples.shift();
  }
}

function startInertia(axis) {
  if (!axis || scrollSamples.length === 0) {
    scrollSamples.length = 0;
    return;
  }
  const now = performance.now();
  const newestT = scrollSamples[scrollSamples.length - 1].t;
  // User paused fingers before lifting -> stop cleanly with zero overshoot
  if (now - newestT > SCROLL_PAUSE_CUTOFF_MS) {
    scrollSamples.length = 0;
    return;
  }
  const cutoff = newestT - SCROLL_VEL_WINDOW_MS;
  let sumDx = 0;
  let sumDy = 0;
  let oldestT = newestT;
  for (let i = 0; i < scrollSamples.length; i++) {
    const s = scrollSamples[i];
    if (s.t >= cutoff) {
      sumDx += s.dx;
      sumDy += s.dy;
      if (s.t < oldestT) oldestT = s.t;
    }
  }
  scrollSamples.length = 0;
  const span = Math.max(18, newestT - oldestT);
  let vx = axis === 'x' ? sumDx / span : 0;
  let vy = axis === 'y' ? sumDy / span : 0;
  const speed = Math.hypot(vx, vy);
  if (speed < SCROLL_INERTIA_MIN_START) return;
  if (speed > SCROLL_INERTIA_MAX_V) {
    const k = SCROLL_INERTIA_MAX_V / speed;
    vx *= k;
    vy *= k;
  }

  inertiaVx = vx;
  inertiaVy = vy;
  inertiaAxis = axis;
  let lastTs = now;
  const step = (ts) => {
    if (!active || !inertiaAxis) { inertiaRaf = 0; return; }
    const dt = Math.max(4, Math.min(32, ts - lastTs));
    lastTs = ts;
    const decay = Math.exp(-dt / SCROLL_INERTIA_TAU_MS);
    // Exact integral of v(t) = v0 * exp(-t / tau) over [0, dt]
    const stepDx = inertiaVx * SCROLL_INERTIA_TAU_MS * (1 - decay);
    const stepDy = inertiaVy * SCROLL_INERTIA_TAU_MS * (1 - decay);
    inertiaVx *= decay;
    inertiaVy *= decay;
    flushScroll(stepDx, stepDy, inertiaAxis);
    if (Math.hypot(inertiaVx, inertiaVy) < SCROLL_INERTIA_MIN_STOP) {
      inertiaRaf = 0;
      inertiaVx = 0;
      inertiaVy = 0;
      inertiaAxis = null;
      return;
    }
    inertiaRaf = requestAnimationFrame(step);
  };
  inertiaRaf = requestAnimationFrame(step);
}

function centroidOf(touches) {
  let sx = 0, sy = 0;
  const n = touches.length;
  for (let i = 0; i < n; i++) {
    sx += touches[i].clientX;
    sy += touches[i].clientY;
  }
  return { x: sx / n, y: sy / n };
}

function distOf2(touches) {
  return Math.hypot(
    touches[1].clientX - touches[0].clientX,
    touches[1].clientY - touches[0].clientY
  );
}

function pairByOrigin(touches) {
  if (!origin2f) return [touches[0], touches[1]];
  let t1 = null;
  let t2 = null;
  for (let i = 0; i < touches.length; i++) {
    const t = touches[i];
    if (t.identifier === origin2f.id1) t1 = t;
    else if (t.identifier === origin2f.id2) t2 = t;
  }
  if (t1 && t2) return [t1, t2];
  return [touches[0], touches[1]];
}

function enterPending2f(touches, now) {
  const t1 = touches[0];
  const t2 = touches[1];
  const cx = (t1.clientX + t2.clientX) / 2;
  const cy = (t1.clientY + t2.clientY) / 2;
  const span = Math.hypot(t2.clientX - t1.clientX, t2.clientY - t1.clientY);
  origin2f = {
    id1: t1.identifier, x1: t1.clientX, y1: t1.clientY,
    id2: t2.identifier, x2: t2.clientX, y2: t2.clientY,
    cx, cy, span,
  };
  twoFingerStartAt = now;
  startPos = { x: cx, y: cy };
  lastCentroid = { x: cx, y: cy };
  lastPinchDist = span;
  lastMoveAt = now;
  totalTravel = 0;
  maxTravel2f = 0;
  maxFingerMove2f = 0;
  maxSpanDelta2f = 0;
  pinchAccum = 0;
  scrollAxis = null;
  scrollRemX = 0;
  scrollRemY = 0;
  scrollSamples.length = 0;
  mode = 'two-pending';
}

function paintFingerRings(touches) {
  for (let i = 0; i < ringPool.length; i++) {
    const r = ringPool[i];
    if (i < touches.length) {
      const t = touches[i];
      r.style.transform = `translate3d(${Math.round(t.clientX)}px, ${Math.round(t.clientY)}px, 0)`;
      r.classList.add('on');
    } else {
      r.classList.remove('on');
    }
  }
}

function releaseDragIfHeld() {
  if (!dragHeld) return;
  dragHeld = false;
  sendMsg({ type: 'mouseup' });
}

// A single tap waits out the double-tap window before clicking, so a second tap can start a drag
// with mousedown alone (no click in front of it, which the computer would take for a double-click).
function flushPendingClick() {
  if (!pendingClickTimer) return;
  clearTimeout(pendingClickTimer);
  pendingClickTimer = 0;
  lastSingleTapAt = 0;
  sendMsg({ type: 'click' });
}

function cancelPendingClick() {
  if (pendingClickTimer) {
    clearTimeout(pendingClickTimer);
    pendingClickTimer = 0;
  }
  lastSingleTapAt = 0;
}

function resetGestureState() {
  mode = 'idle';
  peakFingers = 0;
  maxDist1f = 0;
  maxTravel2f = 0;
  maxFingerMove2f = 0;
  maxSpanDelta2f = 0;
  totalTravel = 0;
  startedInEdgeCurtain = false;
  startPos = null;
  lastFilteredPos = null;
  origin2f = null;
  lastCentroid = null;
  lastPinchDist = 0;
  pinchAccum = 0;
  multiFired = false;
  pointerHistory = [];
  filterX.reset();
  filterY.reset();
  scrollAxis = null;
  remX = 0;
  remY = 0;
  scrollRemX = 0;
  scrollRemY = 0;
}

function handleTouchStart(e) {
  if (!active) return;
  e.preventDefault();
  e.stopPropagation();
  // Hold-to-Stop: any finger landing immediately halts kinetic scroll
  stopInertia();

  const touches = e.touches;
  const n = touches.length;
  paintFingerRings(touches);

  // 5 fingers -> immediate exit from full-screen Touchpad mode
  if (n >= 5) {
    mode = 'exiting';
    cancelPendingClick();
    releaseDragIfHeld();
    buzz('0,22,40,22');
    closeTouchpadMode();
    return;
  }

  const now = performance.now();
  if (n > peakFingers) peakFingers = n;

  // If we were draining a completed multi-finger gesture and another finger lands, stay drained
  // unless escalating to 3+ fingers
  if (mode === 'draining') {
    if (n >= 3) {
      const c = centroidOf(touches);
      startPos = c;
      lastCentroid = c;
      totalTravel = 0;
      multiFired = false;
      mode = 'multi';
    }
    return;
  }

  if (n === 1) {
    const pt = { x: touches[0].clientX, y: touches[0].clientY };
    gestureStartAt = now;
    lastMoveAt = now;
    startPos = pt;
    maxDist1f = 0;
    totalTravel = 0;
    startedInEdgeCurtain = isInEdgeCurtain(pt.x, pt.y);
    filterX.reset();
    filterY.reset();
    lastFilteredPos = { x: filterX.filter(pt.x, now), y: filterY.filter(pt.y, now) };
    pointerHistory = [{ t: now, x: pt.x, y: pt.y }];
    remX = 0;
    remY = 0;

    // Second tap within the double-tap window and near the first one starts a 1-finger drag;
    // the first tap's click is still pending and is dropped so the drag is not a double-click.
    if (
      pendingClickTimer &&
      lastSingleTapPos &&
      now - lastSingleTapAt <= DOUBLE_TAP_WINDOW_MS &&
      Math.hypot(pt.x - lastSingleTapPos.x, pt.y - lastSingleTapPos.y) <= 28
    ) {
      clearTimeout(pendingClickTimer);
      pendingClickTimer = 0;
      mode = 'drag';
      dragHeld = true;
      sendMsg({ type: 'mousedown' });
      haptic();
      flashStatus(tp('Kéo thả'));
    } else {
      // Flush any earlier completed tap before this new gesture starts
      flushPendingClick();
      mode = 'pending-1f';
    }
  } else if (n === 2) {
    // Escalating to 2 fingers cancels any pending 1-finger intent or accidental drag
    flushPendingClick();
    releaseDragIfHeld();
    enterPending2f(touches, now);
  } else if (n === 3 || n === 4) {
    flushPendingClick();
    releaseDragIfHeld();
    const c = centroidOf(touches);
    startPos = c;
    lastCentroid = c;
    totalTravel = 0;
    multiFired = false;
    mode = 'multi';
  }
}

function handleTouchMove(e) {
  if (!active || mode === 'exiting' || mode === 'draining') return;
  e.preventDefault();
  e.stopPropagation();

  const touches = e.touches;
  const n = touches.length;
  paintFingerRings(touches);

  if (n >= 5) {
    mode = 'exiting';
    cancelPendingClick();
    releaseDragIfHeld();
    buzz('0,22,40,22');
    closeTouchpadMode();
    return;
  }

  const now = performance.now();
  const dt = now - lastMoveAt;
  lastMoveAt = now;

  // 1-finger resolution: PENDING_1F -> MOVE_1F (with landing grace + fast-move exit)
  if (n === 1 && mode === 'pending-1f' && peakFingers === 1 && startPos) {
    const x = touches[0].clientX;
    const y = touches[0].clientY;
    const distFromStart = Math.hypot(x - startPos.x, y - startPos.y);
    if (distFromStart > maxDist1f) maxDist1f = distFromStart;
    const elapsed = now - gestureStartAt;

    if (
      distFromStart >= FAST_MOVE_SLOP_PX ||
      (elapsed >= LANDING_GRACE_MS && distFromStart >= TOUCH_SLOP_PX)
    ) {
      mode = 'move';
      const dx = x - startPos.x;
      const dy = y - startPos.y;
      const vel = pointerVelocity(x, y, now, distFromStart, Math.max(dt, elapsed));
      totalTravel += distFromStart;
      // Seed 1€ filter at the breakout point so initial flick has zero lag while subsequent motion is smoothed
      filterX.reset();
      filterY.reset();
      lastFilteredPos = { x: filterX.filter(x, now), y: filterY.filter(y, now) };
      flushMove(dx, dy, vel);
    }
    return;
  }

  // 1-finger active movement or drag with 1€ Filter + velocity acceleration + sub-pixel remainder
  if (n === 1 && (mode === 'move' || mode === 'drag')) {
    const x = touches[0].clientX;
    const y = touches[0].clientY;
    const fx = filterX.filter(x, now);
    const fy = filterY.filter(y, now);
    if (!lastFilteredPos) {
      lastFilteredPos = { x: fx, y: fy };
      pointerHistory = [{ t: now, x, y }];
      return;
    }
    const dx = fx - lastFilteredPos.x;
    const dy = fy - lastFilteredPos.y;
    lastFilteredPos = { x: fx, y: fy };
    const stepDist = Math.hypot(dx, dy);
    totalTravel += stepDist;
    const vel = pointerVelocity(x, y, now, stepDist, dt);
    flushMove(dx, dy, vel);
    return;
  }

  // If 1 finger remains during two-pending (staggered lift) and drags beyond slop, cancel right-click -> draining
  if (n === 1 && mode === 'two-pending' && origin2f) {
    const t = touches[0];
    const ox = t.identifier === origin2f.id1 ? origin2f.x1 : origin2f.x2;
    const oy = t.identifier === origin2f.id1 ? origin2f.y1 : origin2f.y2;
    const moved = Math.hypot(t.clientX - ox, t.clientY - oy);
    if (moved > maxFingerMove2f) maxFingerMove2f = moved;
    if (moved > TOUCH_SLOP_2F_FINGER_PX) {
      mode = 'draining';
    }
    return;
  }

  // 2-finger gesture resolution & locked execution (never switches between scroll and pinch)
  if (n === 2 && (mode === 'two-pending' || mode === 'scroll' || mode === 'pinch')) {
    if (!origin2f) enterPending2f(touches, now);
    const [t1, t2] = pairByOrigin(touches);
    const c = { x: (t1.clientX + t2.clientX) / 2, y: (t1.clientY + t2.clientY) / 2 };
    const dist = Math.hypot(t2.clientX - t1.clientX, t2.clientY - t1.clientY);
    if (!lastCentroid) { lastCentroid = c; lastPinchDist = dist; return; }

    const dx = c.x - lastCentroid.x;
    const dy = c.y - lastCentroid.y;
    const dDist = dist - lastPinchDist;
    lastCentroid = c;
    lastPinchDist = dist;

    const cStep = Math.hypot(dx, dy);
    totalTravel += cStep;
    const dCenter = Math.hypot(c.x - origin2f.cx, c.y - origin2f.cy);
    if (dCenter > maxTravel2f) maxTravel2f = dCenter;

    let initialFlushX = 0;
    let initialFlushY = 0;
    let justEnteredPinch = false;

    if (mode === 'two-pending') {
      const dSpan = Math.abs(dist - origin2f.span);
      if (dSpan > maxSpanDelta2f) maxSpanDelta2f = dSpan;
      const v1x = t1.clientX - origin2f.x1;
      const v1y = t1.clientY - origin2f.y1;
      const v2x = t2.clientX - origin2f.x2;
      const v2y = t2.clientY - origin2f.y2;
      const m1 = Math.hypot(v1x, v1y);
      const m2 = Math.hypot(v2x, v2y);
      const maxFinger = Math.max(m1, m2);
      if (maxFinger > maxFingerMove2f) maxFingerMove2f = maxFinger;
      const cosTheta = (v1x * v2x + v1y * v2y) / Math.max(m1 * m2, 1e-4);

      // Strongly pinch-averse disambiguation:
      // 1) Prefer SCROLL_2F as soon as centroid moves >= 8px in parallel or dominant translation.
      // 2) Lock PINCH_2F ONLY when BOTH fingers actively move >= 12px in clearly opposite directions
      //    (cosTheta < -0.45, > ~117° apart), span changes >= 44px, and span delta > 2x centroid travel.
      const isDeliberatePinch =
        dSpan >= PINCH_START_PX &&
        dSpan > PINCH_DOMINANCE_RATIO * dCenter &&
        m1 >= PINCH_MIN_FINGER_MOVE_PX &&
        m2 >= PINCH_MIN_FINGER_MOVE_PX &&
        cosTheta < -0.45;

      if (isDeliberatePinch) {
        mode = 'pinch';
        pinchAccum = dist - origin2f.span;
        justEnteredPinch = true;
        haptic();
      } else if (
        dCenter >= SCROLL_START_PX &&
        (cosTheta > 0.15 || dCenter >= 0.85 * dSpan)
      ) {
        mode = 'scroll';
        const netDx = c.x - origin2f.cx;
        const netDy = c.y - origin2f.cy;
        // Lock strictly to X (within ±30° of horizontal) or Y (otherwise) — never both axes at once
        scrollAxis = resolveScrollAxis(netDx, netDy);
        initialFlushX = netDx;
        initialFlushY = netDy;
      }
    }

    if (mode === 'scroll') {
      const moveX = (initialFlushX !== 0 || initialFlushY !== 0) ? initialFlushX : dx;
      const moveY = (initialFlushX !== 0 || initialFlushY !== 0) ? initialFlushY : dy;
      const lockedDx = scrollAxis === 'x' ? moveX : 0;
      const lockedDy = scrollAxis === 'y' ? moveY : 0;
      recordScrollSample(lockedDx, lockedDy, now);
      flushScroll(lockedDx, lockedDy, scrollAxis);
    } else if (mode === 'pinch') {
      if (!justEnteredPinch) {
        pinchAccum += dDist;
      }
      while (pinchAccum >= PINCH_STEP_PX) {
        pinchAccum -= PINCH_STEP_PX;
        sendMsg({ type: 'spread' });
        flashStatus(tp('Phóng to'));
      }
      while (pinchAccum <= -PINCH_STEP_PX) {
        pinchAccum += PINCH_STEP_PX;
        sendMsg({ type: 'pinch' });
        flashStatus(tp('Thu nhỏ'));
      }
    }
    return;
  }

  if ((n === 3 || n === 4) && mode === 'multi' && !multiFired && startPos) {
    const c = centroidOf(touches);
    const dx = c.x - startPos.x;
    const dy = c.y - startPos.y;
    if (Math.hypot(dx, dy) >= SWIPE_MULTI_PX) {
      multiFired = true;
      const horiz = Math.abs(dx) >= Math.abs(dy);
      const dir = horiz ? (dx > 0 ? 'right' : 'left') : (dy > 0 ? 'down' : 'up');
      const g = `swipe${n}${dir}`;
      sendMsg({ type: g });
      haptic();
      const labels = {
        swipe3up: 'Task View',
        swipe3down: 'Desktop',
        swipe3left: 'Tiếp tới',
        swipe3right: 'Quay lại',
        swipe4left: 'Desktop sau',
        swipe4right: 'Desktop trước',
        swipe4up: 'Task View',
        swipe4down: 'Desktop',
      };
      flashStatus(tp(labels[g] || g));
    }
  }
}

function handleTouchEnd(e) {
  if (!active) return;
  e.preventDefault();
  e.stopPropagation();

  const touches = e.touches;
  paintFingerRings(touches);

  const now = performance.now();

  if (touches.length > 0) {
    // Multi-finger gesture had a finger lift while others remain:
    // - If scroll/pinch/multi: start scroll inertia immediately (for scroll) and lock into DRAINING
    //   so the remaining finger can NEVER move the pointer or trigger a 1-finger tap.
    // - If two-pending: keep waiting in two-pending so staggered 2-finger release still produces right-click.
    if (peakFingers >= 2 && mode !== 'two-pending') {
      if (mode === 'scroll') {
        startInertia(scrollAxis);
        scrollAxis = null;
      }
      mode = 'draining';
    }
    return;
  }

  // All fingers lifted (activePointers === 0)
  const dur1f = now - gestureStartAt;
  const dur2f = now - twoFingerStartAt;
  const endedScrollAxis = scrollAxis;

  if (mode === 'drag') {
    releaseDragIfHeld();
    // Quick second tap without moving -> completes a native double-click
    if (dur1f <= TAP_MAX_MS && totalTravel <= TOUCH_SLOP_PX) {
      sendMsg({ type: 'click' });
    }
    lastSingleTapAt = 0;
  } else if (mode === 'pending-1f') {
    const isValidTap =
      peakFingers === 1 &&
      dur1f <= TAP_MAX_MS &&
      maxDist1f <= TOUCH_SLOP_PX &&
      !startedInEdgeCurtain &&
      now >= cooldownUntil;
    if (isValidTap) {
      // Wait out the double-tap window before clicking: a quick second tap becomes a drag instead
      lastSingleTapAt = now;
      lastSingleTapPos = startPos;
      clearTimeout(pendingClickTimer);
      pendingClickTimer = setTimeout(() => {
        pendingClickTimer = 0;
        lastSingleTapAt = 0;
        if (active) sendMsg({ type: 'click' });
      }, DOUBLE_TAP_WINDOW_MS);
    }
  } else if (mode === 'two-pending') {
    if (
      peakFingers === 2 &&
      dur2f <= TAP_2F_MAX_MS &&
      maxTravel2f <= TOUCH_SLOP_2F_PX &&
      maxFingerMove2f <= TOUCH_SLOP_2F_FINGER_PX &&
      maxSpanDelta2f <= TOUCH_SLOP_2F_FINGER_PX
    ) {
      sendMsg({ type: 'rightClick' });
      haptic();
      flashStatus(tp('Chuột phải'));
    }
    cooldownUntil = now + POST_GESTURE_COOLDOWN_MS;
    lastSingleTapAt = 0;
  } else if (mode === 'scroll') {
    startInertia(endedScrollAxis);
    cooldownUntil = now + POST_GESTURE_COOLDOWN_MS;
    lastSingleTapAt = 0;
  } else if (peakFingers >= 2) {
    cooldownUntil = now + POST_GESTURE_COOLDOWN_MS;
    lastSingleTapAt = 0;
  } else {
    lastSingleTapAt = 0;
  }

  resetGestureState();
}

function handleTouchCancel(e) {
  if (!active) return;
  e.preventDefault();
  e.stopPropagation();
  paintFingerRings([]);
  stopInertia();
  cancelPendingClick();
  releaseDragIfHeld();
  resetGestureState();
}

function ensureOverlay() {
  if (overlay) return;
  overlay = document.createElement('div');
  overlay.id = 'pbTouchpadOverlay';
  overlay.setAttribute('role', 'application');
  overlay.setAttribute('aria-label', tp('Chế độ Touchpad toàn màn hình'));

  statusPill = document.createElement('div');
  statusPill.className = 'pb-tp-status';
  statusPill.setAttribute('aria-hidden', 'true');

  hintEl = document.createElement('div');
  hintEl.className = 'pb-tp-hint';
  hintEl.setAttribute('aria-hidden', 'true');
  hintEl.innerHTML =
    '<div class="pb-tp-title">TOUCHPAD</div>' +
    '<div class="pb-tp-sub">' +
      '<span>1 ngón: Di chuyển / Chạm trái · Chạm đúp giữ: Kéo thả</span>' +
      '<span>2 ngón: Chạm chuột phải · Giữ &amp; vuốt để cuộn · Chụm để thu phóng</span>' +
      '<span>3–4 ngón: Vuốt cửa sổ / Desktop · <strong>Chạm 5 ngón để thoát</strong></span>' +
    '</div>';

  ringPool = [0, 1, 2, 3, 4].map(() => {
    const r = document.createElement('div');
    r.className = 'pb-tp-ring';
    r.setAttribute('aria-hidden', 'true');
    return r;
  });

  overlay.append(statusPill, hintEl, ...ringPool);

  overlay.addEventListener('touchstart', handleTouchStart, { passive: false });
  overlay.addEventListener('touchmove', handleTouchMove, { passive: false });
  overlay.addEventListener('touchend', handleTouchEnd, { passive: false });
  overlay.addEventListener('touchcancel', handleTouchCancel, { passive: false });
  // Swallow stray clicks/contextmenu/wheel so nothing underneath ever triggers
  for (const ev of ['click', 'mousedown', 'mouseup', 'contextmenu', 'wheel']) {
    overlay.addEventListener(ev, (e) => { e.preventDefault(); e.stopPropagation(); }, { passive: false });
  }

  document.body.appendChild(overlay);
}

export function isTouchpadModeActive() {
  return active;
}

export function openTouchpadMode() {
  if (active) return;
  ensureOverlay();
  active = true;
  cooldownUntil = 0;
  resetGestureState();
  stopInertia();
  link = trackpadLink();
  document.body.classList.add('touchpad-active');
  overlay.classList.add('on');
  hintEl.classList.remove('dim');
  clearTimeout(hintTimer);
  hintTimer = setTimeout(() => hintEl?.classList.add('dim'), 2400);
  haptic();
  onChangeCb?.(true);
}

export function closeTouchpadMode() {
  if (!active) return;
  active = false;
  clearTimeout(hintTimer);
  clearTimeout(statusTimer);
  stopInertia();
  cancelPendingClick();
  releaseDragIfHeld();
  resetGestureState();
  paintFingerRings([]);
  if (link) {
    try { link.close(); } catch (_) {}
    link = null;
  }
  document.body.classList.remove('touchpad-active');
  overlay?.classList.remove('on');
  statusPill?.classList.remove('on');
  onChangeCb?.(false);
}

export function initTouchpadMode(onChange) {
  onChangeCb = onChange || null;
  document.addEventListener('visibilitychange', () => {
    if (document.hidden && active) closeTouchpadMode();
  });
}
