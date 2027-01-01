// Active AI Session live panel: chronological IDE-style execution timeline (Thought / Ran / Read / Edited / Done)
// interleaved with clean Markdown assistant prose, plus restrained inline permission approvals and selectable AI questions.
import {
  D, S_ORDER, api, approvalNow, approvals, cfg, clockNow, decideApproval, h, haptic,
  isApprovalSubmitting, onApprovalsTick, selectedAiSessionId, t, toolTitle, tp
} from '../main.js';
import { W } from '../registry.js';

const CONVERSATION_TOOLS = new Set(['antigravity', 'claude', 'codex', 'kiro', 'opencode', 'dsh']);
const SVG_NS = 'http://www.w3.org/2000/svg';

// Crisp monochrome line-art icons (16x16 viewBox, stroke-only, zero emojis).
const ICON_SPEC = {
  thought: [
    ['path', { d: 'M8 3.2c-1.1 0-2 .7-2.2 1.7-.9.2-1.6 1-1.6 2 0 .6.2 1.1.6 1.5-.3.4-.5 1-.5 1.6 0 1.2.9 2.2 2.1 2.3.4.5 1 .8 1.6.8' }],
    ['path', { d: 'M8 3.2c1.1 0 2 .7 2.2 1.7.9.2 1.6 1 1.6 2 0 .6-.2 1.1-.6 1.5.3.4.5 1 .5 1.6 0 1.2-.9 2.2-2.1 2.3-.4.5-1 .8-1.6.8' }],
    ['path', { d: 'M8 3.3v9.8M6 6.8c.6.2 1 .6 1 1.2M10 6.8c-.6.2-1 .6-1 1.2M6.2 10.1c.5-.1.9-.4 1.1-.8M9.8 10.1c-.5-.1-.9-.4-1.1-.8' }],
  ],
  shell: [
    ['rect', { x: '2.2', y: '2.8', width: '11.6', height: '10.4', rx: '2' }],
    ['path', { d: 'M5 6.4l2.3 1.9L5 10.2M8.4 10.2h2.7' }],
  ],
  step: [
    ['path', { d: 'M2.6 5.4h3.2M8.8 5.4h4.6M2.6 10.6h4.8M10.4 10.6h3' }],
    ['circle', { cx: '7.3', cy: '5.4', r: '1.4' }],
    ['circle', { cx: '8.9', cy: '10.6', r: '1.4' }],
  ],
  read: [
    ['path', { d: 'M4.2 2.4h5.1L12.4 5.5v7.9a.9.9 0 0 1-.9.9H4.2a.9.9 0 0 1-.9-.9V3.3a.9.9 0 0 1 .9-.9Z' }],
    ['path', { d: 'M9.2 2.4v3.2h3.2M5.6 8.6h4.8M5.6 11h3.2' }],
  ],
  edit: [
    ['path', { d: 'M10.7 2.6l2.7 2.7-7.4 7.4-3.2.6.6-3.2 7.3-7.5Z' }],
    ['path', { d: 'M9.3 4l2.7 2.7' }],
  ],
  write: [
    ['path', { d: 'M4.2 2.4h5.1L12.4 5.5v7.9a.9.9 0 0 1-.9.9H4.2a.9.9 0 0 1-.9-.9V3.3a.9.9 0 0 1 .9-.9Z' }],
    ['path', { d: 'M8 7.2v4M6 9.2h4' }],
  ],
  search: [
    ['circle', { cx: '7.1', cy: '7.1', r: '3.9' }],
    ['path', { d: 'M10.1 10.1l3.3 3.3' }],
  ],
  web: [
    ['circle', { cx: '8', cy: '8', r: '5.4' }],
    ['path', { d: 'M2.7 8h10.6M8 2.6c1.5 1.5 2.2 3.4 2.2 5.4S9.5 11.9 8 13.4C6.5 11.9 5.8 10 5.8 8S6.5 4.1 8 2.6Z' }],
  ],
  ask: [
    ['circle', { cx: '8', cy: '8', r: '5.4' }],
    ['path', { d: 'M6.4 6.3a1.7 1.7 0 0 1 3.2.7c0 1.1-1.6 1.3-1.6 2.3M8 11.4h.01' }],
  ],
  agent: [
    ['circle', { cx: '4.8', cy: '4.4', r: '1.6' }],
    ['circle', { cx: '11.2', cy: '11.6', r: '1.6' }],
    ['path', { d: 'M4.8 6v3.6c0 1.1.9 2 2 2h2.8' }],
  ],
  tool: [
    ['path', { d: 'M2.6 5.4h3.2M8.8 5.4h4.6M2.6 10.6h4.8M10.4 10.6h3' }],
    ['circle', { cx: '7.3', cy: '5.4', r: '1.4' }],
    ['circle', { cx: '8.9', cy: '10.6', r: '1.4' }],
  ],
  chevron: [
    ['path', { d: 'M6 4l4 4-4 4' }],
  ],
  shield: [
    ['path', { d: 'M8 2.2l4.8 1.8v3.7c0 2.9-2 5-4.8 6.1-2.8-1.1-4.8-3.2-4.8-6.1V4L8 2.2Z' }],
  ],
  alert: [
    ['path', { d: 'M8 2.6l5.7 10.2H2.3L8 2.6Z' }],
    ['path', { d: 'M8 6.4v3M8 11.1h.01' }],
  ],
  terminal: [
    ['path', { d: 'M3.5 5l3.2 3-3.2 3M8 11h4.5' }],
  ],
  check: [
    ['path', { d: 'M3.4 8.3l3.1 3.1 6.1-6.6' }],
  ],
  back: [
    ['path', { d: 'M9.6 3.8L5.4 8l4.2 4.2M6 8h6.6' }],
  ],
  collapse: [
    ['path', { d: 'M4.2 6.2L8 10l3.8-3.8' }],
  ],
  expand: [
    ['path', { d: 'M4.2 9.8L8 6l3.8 3.8' }],
  ],
};

function svgIcon(name, cls = 'ail-svg') {
  const svg = document.createElementNS(SVG_NS, 'svg');
  svg.setAttribute('viewBox', '0 0 16 16');
  svg.setAttribute('fill', 'none');
  svg.setAttribute('stroke', 'currentColor');
  svg.setAttribute('stroke-width', '1.45');
  svg.setAttribute('stroke-linecap', 'round');
  svg.setAttribute('stroke-linejoin', 'round');
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('class', cls);
  const shapes = ICON_SPEC[name] || ICON_SPEC.tool;
  for (const [tag, attrs] of shapes) {
    const el = document.createElementNS(SVG_NS, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v);
    svg.appendChild(el);
  }
  return svg;
}

const fmtDuration = (ms) => {
  if (typeof ms !== 'number' || !Number.isFinite(ms) || ms < 0) return '';
  const sec = ms / 1000;
  if (sec < 10) return sec.toFixed(1) + ' s';
  if (sec < 60) return Math.round(sec) + ' s';
  const m = Math.floor(sec / 60);
  const s = Math.round(sec % 60);
  return `${m}m ${s}s`;
};

const mmss = (ms) => {
  const s = Math.max(0, Math.ceil(ms / 1000));
  return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0');
};

const fmtTokens = (n) => {
  if (!n || n <= 0) return '';
  if (n >= 1_000_000) return (n / 1_000_000).toFixed(1) + 'M';
  if (n >= 1_000) return Math.round(n / 1_000) + 'k';
  return String(n);
};

const titleOf = (s) => s.title || s.project || toolTitle(s.tool);

const approvalSourceTool = (src) => {
  const s = (src || '').toLowerCase();
  if (s.includes('antigravity')) return 'antigravity';
  if (s.includes('claude')) return 'claude';
  if (s.includes('codex')) return 'codex';
  if (s.includes('opencode')) return 'opencode';
  if (s.includes('vibe')) return 'vibe';
  if (s.includes('workbuddy')) return 'workbuddy';
  if (s.includes('cursor')) return 'cursor';
  if (s.includes('kiro')) return 'kiro';
  if (s.includes('dsh')) return 'dsh';
  return '';
};

const approvalMatchesSession = (s, a) => {
  if (!s || !a) return false;
  if (a.session && s.id && (s.id === a.session || s.id.endsWith(':' + a.session))) return true;
  const srcTool = approvalSourceTool(a.source);
  if (srcTool && srcTool === s.tool) {
    if (a.project && s.project && a.project.toLowerCase() === s.project.toLowerCase()) return true;
    if (!a.project) return true;
  }
  return false;
};

// Safe DOM-only inline Markdown formatter: inline `code`, [label](url), **bold**, *italic*.
function appendInlineMd(parent, text) {
  const re = /`([^`\n]+)`|\[([^\]]+)\]\(([^)\s]+)\)|\*\*([^*\n]+)\*\*|\*([^*\n]+)\*/g;
  let last = 0;
  let m;
  while ((m = re.exec(text)) !== null) {
    if (m.index > last) parent.appendChild(document.createTextNode(text.slice(last, m.index)));
    if (m[1] !== undefined) {
      parent.appendChild(h('code', 'ail-md-code', m[1]));
    } else if (m[2] !== undefined) {
      parent.appendChild(h('span', 'ail-md-link', m[2]));
    } else if (m[4] !== undefined) {
      const b = document.createElement('strong');
      appendInlineMd(b, m[4]);
      parent.appendChild(b);
    } else if (m[5] !== undefined) {
      const em = document.createElement('em');
      appendInlineMd(em, m[5]);
      parent.appendChild(em);
    }
    last = re.lastIndex;
  }
  if (last < text.length) parent.appendChild(document.createTextNode(text.slice(last)));
}

// Safe DOM-only Markdown block renderer (headings, bullet/numbered lists, quotes, rules, fenced code, paragraphs).
function renderMarkdown(text) {
  const root = h('div', 'ail-md');
  const raw = String(text || '').replace(/\r\n/g, '\n');
  const segments = raw.split(/```/);

  for (let s = 0; s < segments.length; s++) {
    const seg = segments[s];
    if (s % 2 === 1) {
      const nl = seg.indexOf('\n');
      const code = nl >= 0 ? seg.slice(nl + 1) : seg;
      root.appendChild(h('pre', 'ail-md-pre', h('code', null, code.replace(/\n$/, ''))));
      continue;
    }

    const lines = seg.split('\n');
    let i = 0;
    while (i < lines.length) {
      const line = lines[i];
      const trimmed = line.trim();
      if (!trimmed) { i++; continue; }

      // Horizontal rule
      if (/^([-*_]){3,}$/.test(trimmed)) {
        root.appendChild(h('hr', 'ail-md-hr'));
        i++;
        continue;
      }

      // Heading (# / ## / ### / ####)
      const hm = /^(#{1,4})\s+(.+)$/.exec(trimmed);
      if (hm) {
        const el = h('div', 'ail-md-h h' + hm[1].length);
        appendInlineMd(el, hm[2]);
        root.appendChild(el);
        i++;
        continue;
      }

      // Blockquote
      if (/^>\s?/.test(trimmed)) {
        const qLines = [];
        while (i < lines.length && /^>\s?/.test(lines[i].trim())) {
          qLines.push(lines[i].trim().replace(/^>\s?/, ''));
          i++;
        }
        const bq = h('blockquote', 'ail-md-quote');
        appendInlineMd(bq, qLines.join('\n'));
        root.appendChild(bq);
        continue;
      }

      // Unordered list (- / * / •)
      if (/^[-*•]\s+/.test(trimmed)) {
        const ul = h('ul', 'ail-md-list');
        while (i < lines.length && /^[-*•]\s+/.test(lines[i].trim())) {
          const li = document.createElement('li');
          appendInlineMd(li, lines[i].trim().replace(/^[-*•]\s+/, ''));
          ul.appendChild(li);
          i++;
        }
        root.appendChild(ul);
        continue;
      }

      // Ordered list (1. 2. ...)
      if (/^\d+\.\s+/.test(trimmed)) {
        const ol = h('ol', 'ail-md-list num');
        while (i < lines.length && /^\d+\.\s+/.test(lines[i].trim())) {
          const li = document.createElement('li');
          appendInlineMd(li, lines[i].trim().replace(/^\d+\.\s+/, ''));
          ol.appendChild(li);
          i++;
        }
        root.appendChild(ol);
        continue;
      }

      // Paragraph (join contiguous plain lines)
      const pLines = [];
      while (i < lines.length) {
        const t2 = lines[i].trim();
        if (!t2 || /^(#{1,4})\s+/.test(t2) || /^[-*•]\s+/.test(t2) || /^\d+\.\s+/.test(t2) || /^>\s?/.test(t2) || /^([-*_]){3,}$/.test(t2)) break;
        pLines.push(lines[i]);
        i++;
      }
      const p = h('p', 'ail-md-p');
      pLines.forEach((pl, idx) => {
        if (idx > 0) p.appendChild(document.createElement('br'));
        appendInlineMd(p, pl);
      });
      root.appendChild(p);
    }
  }
  return root;
}

// Build a unified timeline array from either native Antigravity timeline or fallback messages/steps (Claude, OpenCode, etc.).
function buildTimelineItems(convData) {
  if (Array.isArray(convData?.timeline) && convData.timeline.length > 0) {
    return convData.timeline;
  }
  const out = [];
  const msgs = Array.isArray(convData?.messages) ? convData.messages : [];
  msgs.forEach((m, idx) => {
    out.push({
      id: `m-${idx}-${m.at || 0}`,
      kind: m.role === 'user' ? 'user' : 'assistant',
      text: m.text || '',
      at: m.at || 0,
    });
  });
  const steps = Array.isArray(convData?.steps) ? convData.steps : [];
  steps.forEach((st, idx) => {
    out.push({
      id: `s-${idx}-${st.at || 0}`,
      kind: 'tool',
      icon: st.tool === 'run_command' ? 'shell' : 'tool',
      verb: st.running ? 'Running' : st.failed ? 'Failed' : 'Done',
      preview: st.detail || st.tool || 'tool',
      mono: true,
      at: st.at || 0,
      durationMs: null,
      running: !!st.running,
      failed: !!st.failed,
    });
  });
  if (convData?.thinking) {
    out.push({
      id: 'th-live',
      kind: 'thought',
      icon: 'thought',
      verb: 'Thinking',
      preview: String(convData.thinking).replace(/\s+/g, ' ').trim().slice(0, 120),
      mono: false,
      text: convData.thinking,
      at: 0,
      durationMs: null,
      running: true,
    });
  }
  return out;
}

W['ai-live'] = {
  needs: ['work', 'tick', 'approvals', 'ai-select'],
  create(box, ctx) {
    const o = ctx.o || {};
    box.classList.add('w-ai-live');

    let filter = o.view === 'tools' ? 'tools' : 'all'; // 'all' | 'tools'
    let currentSessionId = null;
    let currentSession = null;
    let convData = null;
    let convSessionId = null;
    let convError = false;
    let fetchSeq = 0;
    let appliedSeq = 0;
    let lastFetchAt = 0;
    let fetchInFlight = false;
    let destroyed = false;

    const expandedIds = new Set();

    // Inline approval / question state
    let approvalIdx = 0;
    let promptCardId = null;
    let promptExpanded = false;
    let promptMaximized = true;
    let promptEmptySince = 0;
    let customPrefillText = '';
    const multiPicked = new Set();
    let confirmArmed = null; // { btn, restore, timer, at }
    let alwaysTimer = null;
    let alwaysLeft = 0;
    let lastPromptSig = '';
    let lastConvSig = '';

    // ---- Quiet, minimal IDE header
    const statusDot = h('span', 'ail-dot');
    const titleEl = h('span', 'ail-title', tp('Active AI'));
    const metaEl = h('span', 'ail-meta');
    const headLeft = h('div', 'ail-head-left', statusDot, titleEl, metaEl);

    const filterBtns = [
      ['all', 'Stream'],
      ['tools', 'Steps'],
    ].map(([id, label]) => {
      const b = h('button', 'ail-seg' + (filter === id ? ' on' : ''), label);
      b.type = 'button';
      b.dataset.f = id;
      b.addEventListener('click', () => {
        if (filter === id) return;
        haptic();
        filter = id;
        for (const x of filterBtns) x.classList.toggle('on', x.dataset.f === filter);
        renderBody(true);
      });
      return b;
    });
    const headRight = h('div', 'ail-segs', filterBtns);
    const head = h('div', 'ail-head', headLeft, headRight);

    // ---- Scrollable chronological stream
    const body = h('div', 'ail-body');

    // ---- Restrained inline prompt docked cleanly at the bottom (thumb-reachable, under the active step)
    const promptHost = h('div', 'ail-prompt-host');
    promptHost.hidden = true;

    box.append(head, body, promptHost);

    const clearConfirm = () => {
      if (confirmArmed) {
        clearInterval(confirmArmed.timer);
        confirmArmed.restore();
        confirmArmed = null;
      }
    };

    const clearAlwaysTimer = () => {
      if (alwaysTimer !== null) {
        clearInterval(alwaysTimer);
        alwaysTimer = null;
      }
      alwaysLeft = 0;
    };

    const armConfirmBtn = (btn, restore, onConfirm) => {
      if (confirmArmed && confirmArmed.btn === btn) {
        if (Date.now() - confirmArmed.at < 400) return;
        clearConfirm();
        onConfirm();
        return;
      }
      clearConfirm();
      let left = 5;
      const paint = () => { btn.textContent = `${t('panel.confirmAllow')} · ${left}`; };
      paint();
      const timer = setInterval(() => {
        left -= 1;
        if (left > 0) paint();
        else clearConfirm();
      }, 1000);
      confirmArmed = { btn, restore, timer, at: Date.now() };
    };

    const pickSession = (sessions) => {
      if (!Array.isArray(sessions) || sessions.length === 0) return null;
      if (selectedAiSessionId) {
        const chosen = sessions.find((s) => s.id === selectedAiSessionId);
        if (chosen) return chosen;
      }
      if (approvals.length > 0) {
        const asking = sessions.find((s) => approvals.some((a) => approvalMatchesSession(s, a)));
        if (asking) return asking;
      }
      const sorted = [...sessions].sort((a, b) => (S_ORDER[a.status] ?? 9) - (S_ORDER[b.status] ?? 9) || (b.since || 0) - (a.since || 0));
      return sorted[0];
    };

    const renderPrompt = (force = false) => {
      const list = Array.isArray(approvals) ? approvals : [];
      const ordered = currentSession
        ? [...list.filter((a) => approvalMatchesSession(currentSession, a)), ...list.filter((a) => !approvalMatchesSession(currentSession, a))]
        : list;

      if (ordered.length > 0) {
        if (approvalIdx >= ordered.length) approvalIdx = 0;
        const a = ordered[approvalIdx];
        const asking = a.kind === 'question';
        const busy = isApprovalSubmitting(a.id);
        const leftMs = typeof a.expiresAt === 'number' ? a.expiresAt - approvalNow() : 60_000;
        const expired = typeof a.expiresAt === 'number' && leftMs <= 0;

        if (promptCardId !== a.id) {
          const freshBatch = promptCardId === null && (promptEmptySince === 0 || Date.now() - promptEmptySince > 800);
          if (asking && freshBatch) promptMaximized = true;
          promptCardId = a.id;
          promptEmptySince = 0;
          promptExpanded = !!a.highRisk || asking;
          multiPicked.clear();
          customPrefillText = '';

          // Restore previous selection/text when revisiting an earlier question via Back.
          if (asking && a.previousAnswer) {
            const prev = String(a.previousAnswer).trim();
            const opts = Array.isArray(a.options) ? a.options : [];
            if (a.multiSelect) {
              const extras = [];
              for (const part of prev.split(',').map((s) => s.trim()).filter(Boolean)) {
                const hit = opts.find((o) => (o.value || '').toLowerCase() === part.toLowerCase() || (o.label || '').toLowerCase() === part.toLowerCase());
                if (hit) multiPicked.add(hit.value || hit.label || '');
                else extras.push(part);
              }
              customPrefillText = extras.join(', ');
            } else {
              const hit = opts.find((o) => (o.value || '').toLowerCase() === prev.toLowerCase() || (o.label || '').toLowerCase() === prev.toLowerCase());
              if (!hit) customPrefillText = prev;
            }
          }

          clearConfirm();
          clearAlwaysTimer();
          const wbSource = /workbuddy/i.test(a.source || '');
          const cd = Math.max(0, Math.min(60, wbSource ? cfg.workBuddy?.alwaysCountdownSec ?? 10 : cfg.opencode?.alwaysCountdownSec ?? 10));
          if (cd > 0 && a.kind !== 'question' && a.always) {
            alwaysLeft = cd;
            alwaysTimer = setInterval(() => {
              alwaysLeft = Math.max(0, alwaysLeft - 1);
              const ab = promptHost.querySelector('.ail-btn-always');
              if (ab) {
                if (alwaysLeft > 0) { ab.disabled = true; ab.textContent = `${t('panel.allowAlways')} · ${alwaysLeft}`; }
                else {
                  clearAlwaysTimer();
                  if (approvalNow() < a.expiresAt && !isApprovalSubmitting(a.id)) {
                    ab.disabled = false;
                    ab.textContent = t('panel.allowAlways');
                  }
                }
              } else {
                clearAlwaysTimer();
              }
            }, 1000);
          }
          force = true;
        }

        const sig = `${a.id}|${ordered.length}|${busy}|${expired}|${promptExpanded}|${promptMaximized}|${a.canGoBack ? 1 : 0}|${a.previousAnswer || ''}`;
        box.classList.toggle('is-prompt-full', asking && promptMaximized);
        box.classList.toggle('is-prompt-collapsed', asking && !promptMaximized);

        if (!force && sig === lastPromptSig && !promptHost.hidden) {
          const timeEl = promptHost.querySelector('.ail-p-time');
          if (timeEl && typeof a.expiresAt === 'number') {
            const hasOpts = asking && Array.isArray(a.options) && a.options.length > 0;
            timeEl.textContent = asking
              ? (a.reply || hasOpts ? (leftMs > 0 ? mmss(leftMs) : '') : t('panel.answerInTerminal'))
              : leftMs > 0 ? mmss(leftMs) : t('panel.askingInTerminal');
          }
          return;
        }
        lastPromptSig = sig;

        const options = asking && Array.isArray(a.options) ? a.options : [];
        const reply = asking && !!a.reply;
        const multi = asking && !!a.multiSelect;
        const canBack = asking && !!a.canGoBack;
        const risk = !!a.highRisk;

        const qLabel = asking
          ? (a.questionTotal > 1 ? `Câu ${a.questionIndex}/${a.questionTotal}`
            : (a.tool && /^Question\b/i.test(a.tool) ? a.tool.replace(/^Question\b/i, 'Câu hỏi') : 'Câu hỏi'))
          : tp('Permission');
        const timeText = typeof a.expiresAt === 'number'
          ? (asking ? (reply || options.length > 0 ? (leftMs > 0 ? mmss(leftMs) : '') : t('panel.answerInTerminal'))
            : leftMs > 0 ? mmss(leftMs) : t('panel.askingInTerminal'))
          : '';

        // Collapsed slim bottom bar for questions: restores full chat scroll while keeping 1-tap expand ready.
        if (asking && !promptMaximized) {
          const mini = h('div', 'ail-p-mini');
          const expandBtn = h('button', 'ail-p-toggle is-expand',
            svgIcon('expand', 'ail-toggle-svg'),
            h('span', null, 'Mở rộng'));
          expandBtn.type = 'button';
          const openFull = (ev) => {
            if (ev) ev.stopPropagation();
            haptic();
            promptMaximized = true;
            renderPrompt(true);
          };
          expandBtn.addEventListener('click', openFull);
          mini.addEventListener('click', openFull);
          mini.append(
            h('span', 'ail-p-ico is-q', svgIcon('ask')),
            h('span', 'ail-p-label', qLabel),
            h('span', 'ail-p-mini-txt', String(a.detail || '').replace(/\s+/g, ' ').trim()),
            h('span', 'ail-p-time', timeText),
            expandBtn,
          );
          promptHost.replaceChildren(mini);
          promptHost.hidden = false;
          return;
        }

        const card = h('div', 'ail-prompt' + (asking ? ' is-question' : ' is-perm') + (risk ? ' is-risk' : ''));

        // Compact monochrome header with Collapse button for questions
        const showToolChip = a.tool && !(asking && /^Question\b/i.test(a.tool));
        const pHead = h('div', 'ail-p-head',
          h('span', 'ail-p-ico' + (asking ? ' is-q' : ''), svgIcon(risk ? 'alert' : asking ? 'ask' : 'shield')),
          h('span', 'ail-p-label', qLabel),
          showToolChip ? h('code', 'ail-p-tool', a.tool) : null,
          risk ? h('span', 'ail-p-risk', t('panel.highRisk')) : null);

        pHead.append(h('span', 'ail-p-time', timeText));

        if (ordered.length > 1) {
          const cycle = h('button', 'ail-p-cycle', `${approvalIdx + 1}/${ordered.length}`);
          cycle.type = 'button';
          cycle.addEventListener('click', () => {
            haptic();
            approvalIdx = (approvalIdx + 1) % ordered.length;
            renderPrompt(true);
          });
          pHead.append(cycle);
        }

        if (asking) {
          const collapseBtn = h('button', 'ail-p-toggle',
            svgIcon('collapse', 'ail-toggle-svg'),
            h('span', null, 'Thu gọn'));
          collapseBtn.type = 'button';
          collapseBtn.addEventListener('click', () => {
            haptic();
            promptMaximized = false;
            renderPrompt(true);
          });
          pHead.append(collapseBtn);
        }
        card.append(pHead);

        // Scrollable middle container (expands to fill full chat panel height when asking)
        const scrollBody = asking ? h('div', 'ail-p-scroll') : card;

        if (a.detail) {
          const raw = String(a.detail);
          const long = !asking && (raw.length > 260 || raw.split('\n').length > 4);
          const shown = promptExpanded || !long ? raw : raw.split('\n').slice(0, 4).join('\n').slice(0, 260) + '…';
          scrollBody.append(h(asking ? 'div' : 'pre', asking ? 'ail-p-question' : 'ail-p-detail', shown));
          if (long) {
            const more = h('button', 'ail-p-more', promptExpanded ? t('panel.showLess') : t('panel.showMore'));
            more.type = 'button';
            more.addEventListener('click', () => {
              haptic();
              promptExpanded = !promptExpanded;
              renderPrompt(true);
            });
            scrollBody.append(more);
          }
        }

        if (a.description) scrollBody.append(h('div', 'ail-p-desc', a.description));

        if (!asking && a.always && a.alwaysPattern) {
          scrollBody.append(h('div', 'ail-p-pattern', t('panel.alwaysSaves', { pattern: a.alwaysPattern })));
        }

        let customInp = null;
        let multiSendBtn = null;
        const syncMultiSend = () => {
          if (!multiSendBtn) return;
          const n = multiPicked.size;
          const hasText = !!(customInp && customInp.value.trim().length > 0);
          multiSendBtn.disabled = busy || expired || (n === 0 && !hasText);
          multiSendBtn.textContent = n > 0 ? `Gửi (${n})` : 'Gửi';
        };

        const prevSingle = asking && !multi && a.previousAnswer ? String(a.previousAnswer).trim().toLowerCase() : '';

        if (options.length > 0) {
          const optsWrap = h('div', 'ail-p-opts');
          options.forEach((opt, idx) => {
            const optVal = opt.value || opt.label || '';
            const wasPrev = !multi && prevSingle.length > 0 &&
              (optVal.toLowerCase() === prevSingle || (opt.label || '').toLowerCase() === prevSingle);
            const b = h('button', 'ail-opt'
              + (multi ? ' is-multi' : '')
              + (multi && multiPicked.has(optVal) ? ' picked' : '')
              + (wasPrev ? ' was-picked' : ''));
            b.type = 'button';
            b.disabled = busy || expired;
            const fill = () => {
              const marker = multi
                ? h('span', 'ail-chk', svgIcon('check', 'ail-chk-svg'))
                : h('span', 'ail-opt-idx', String(idx + 1));
              b.replaceChildren(
                marker,
                h('span', 'ail-opt-txt',
                  h('b', null, opt.label || opt.value || ''),
                  opt.description ? h('small', null, opt.description) : null),
                wasPrev ? h('span', 'ail-opt-tag', 'Đã chọn') : null);
            };
            fill();
            b.addEventListener('click', () => {
              if (multi) {
                haptic();
                if (multiPicked.has(optVal)) multiPicked.delete(optVal);
                else multiPicked.add(optVal);
                b.classList.toggle('picked', multiPicked.has(optVal));
                syncMultiSend();
                return;
              }
              const gated = !!a.highRisk && /^approve/.test(opt.value || '') && cfg.display?.confirmHighRiskSecondTap !== false;
              if (gated) armConfirmBtn(b, fill, () => decideApproval(a.id, 'answer', opt.value, opt.label || opt.value));
              else decideApproval(a.id, 'answer', opt.value, opt.label || opt.value);
            });
            optsWrap.append(b);
          });
          scrollBody.append(optsWrap);
        }

        if (asking) card.append(scrollBody);

        const bottomHost = asking ? h('div', 'ail-p-bottom') : card;

        const submitMultiOrCustom = () => {
          const chosen = multi
            ? options.map((o) => o.value || o.label || '').filter((v) => multiPicked.has(v))
            : [];
          const extra = customInp ? customInp.value.trim() : '';
          if (extra) chosen.push(extra);
          const combined = chosen.join(', ');
          if (combined) decideApproval(a.id, 'answer', combined, combined);
        };

        if (asking && a.custom) {
          const inp = h('input', 'ail-p-input');
          inp.type = 'text';
          inp.autocomplete = 'off';
          inp.spellcheck = false;
          inp.placeholder = t('panel.answerCustom');
          inp.value = customPrefillText;
          inp.disabled = busy || expired;
          customInp = inp;
          const send = h('button', 'ail-btn primary ail-btn-send', 'Gửi');
          send.type = 'button';
          send.disabled = busy || expired || (!multi && inp.value.trim().length === 0);
          if (multi) {
            multiSendBtn = send;
            inp.addEventListener('input', syncMultiSend);
            syncMultiSend();
          } else {
            inp.addEventListener('input', () => {
              send.disabled = busy || expired || inp.value.trim().length === 0;
            });
          }
          send.addEventListener('click', submitMultiOrCustom);
          inp.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); submitMultiOrCustom(); } });
          bottomHost.append(h('div', 'ail-p-custom', inp, send));
        }

        const foot = h('div', 'ail-p-actions');
        if (!asking) {
          const denyBtn = h('button', 'ail-btn ghost danger', t('panel.deny'));
          denyBtn.type = 'button';
          denyBtn.disabled = busy || expired;
          denyBtn.addEventListener('click', () => decideApproval(a.id, 'deny'));
          foot.append(denyBtn);

          if (a.always) {
            const alwBtn = h('button', 'ail-btn ghost ail-btn-always', alwaysLeft > 0 ? `${t('panel.allowAlways')} · ${alwaysLeft}` : t('panel.allowAlways'));
            alwBtn.type = 'button';
            alwBtn.disabled = busy || expired || alwaysLeft > 0;
            const restore = () => { alwBtn.textContent = t('panel.allowAlways'); };
            alwBtn.addEventListener('click', () => {
              const gated = risk && cfg.display?.confirmHighRiskSecondTap !== false;
              if (gated) armConfirmBtn(alwBtn, restore, () => decideApproval(a.id, 'always'));
              else decideApproval(a.id, 'always');
            });
            foot.append(alwBtn);
          }

          const allowBtn = h('button', 'ail-btn primary', t('panel.allow'));
          allowBtn.type = 'button';
          allowBtn.disabled = busy || expired;
          const restore = () => { allowBtn.textContent = t('panel.allow'); };
          allowBtn.addEventListener('click', () => {
            const gated = risk && cfg.display?.confirmHighRiskSecondTap !== false;
            if (gated) armConfirmBtn(allowBtn, restore, () => decideApproval(a.id, 'allow'));
            else decideApproval(a.id, 'allow');
          });
          foot.append(allowBtn);
        } else {
          if (canBack) {
            const backBtn = h('button', 'ail-btn ghost ail-btn-back',
              svgIcon('back', 'ail-back-svg'),
              h('span', null, 'Quay lại'));
            backBtn.type = 'button';
            backBtn.disabled = busy || expired;
            backBtn.addEventListener('click', () => decideApproval(a.id, 'back'));
            foot.append(backBtn);
          }
          if (multi && !a.custom) {
            const sendOnly = h('button', 'ail-btn primary', 'Gửi');
            sendOnly.type = 'button';
            multiSendBtn = sendOnly;
            syncMultiSend();
            sendOnly.addEventListener('click', submitMultiOrCustom);
            foot.append(sendOnly);
          }
          const showSkip = reply || (options.length === 0 && !a.custom);
          if (showSkip) {
            const isPcHandoff = reply && options.length > 0;
            const label = isPcHandoff ? 'Mở trên IDE' : t(!reply ? 'panel.gotIt' : 'panel.done');
            const skipBtn = h('button', 'ail-btn ghost', label);
            skipBtn.type = 'button';
            skipBtn.disabled = busy || expired;
            skipBtn.addEventListener('click', () => decideApproval(a.id, 'skip'));
            foot.append(skipBtn);
          }
        }
        if (foot.childElementCount > 0) bottomHost.append(foot);
        if (asking && bottomHost.childElementCount > 0) card.append(bottomHost);

        promptHost.replaceChildren(card);
        promptHost.hidden = false;
        return;
      }

      if (promptCardId !== null) {
        promptCardId = null;
        promptEmptySince = Date.now();
        customPrefillText = '';
        multiPicked.clear();
        clearConfirm();
        clearAlwaysTimer();
      }
      box.classList.remove('is-prompt-full', 'is-prompt-collapsed');

      // Transcript-only fallback when ask_question is open on desktop without an active hook card
      const pq = convData?.enabled && convData.pendingQuestion ? convData.pendingQuestion : null;
      if (pq) {
        const sig = 'pq|' + pq.question + '|' + (pq.options || []).join(',');
        if (!force && sig === lastPromptSig && !promptHost.hidden) return;
        lastPromptSig = sig;
        const card = h('div', 'ail-prompt is-question is-readonly',
          h('div', 'ail-p-head',
            h('span', 'ail-p-ico', svgIcon('ask')),
            h('span', 'ail-p-label', tp('Question')),
            h('span', 'ail-p-time', tp('Waiting on PC'))),
          h('div', 'ail-p-question', pq.question));
        if (Array.isArray(pq.options) && pq.options.length > 0) {
          const listEl = h('div', 'ail-p-opts');
          pq.options.forEach((opt, idx) => {
            listEl.append(h('div', 'ail-opt readonly',
              h('span', 'ail-opt-idx', String(idx + 1)),
              h('span', 'ail-opt-txt', h('b', null, opt))));
          });
          card.append(listEl);
        }
        promptHost.replaceChildren(card);
        promptHost.hidden = false;
        return;
      }

      lastPromptSig = '';
      if (!promptHost.hidden) {
        promptHost.hidden = true;
        promptHost.replaceChildren();
      }
    };

    const buildTimelineRow = (item) => {
      const expandable = !!(item.text && String(item.text).trim().length > 0);
      const isOpen = expandable && expandedIds.has(item.id);
      const row = h('div', 'ail-row' + (item.running ? ' is-running' : '') + (item.failed ? ' is-failed' : '') + (isOpen ? ' is-open' : '') + (expandable ? ' is-exp' : ''));

      const durMs = item.running && item.at > 0 ? Math.max(0, clockNow() - item.at) : item.durationMs;
      const durText = fmtDuration(durMs);

      const node = h('span', 'ail-node', svgIcon(item.icon || (item.kind === 'thought' ? 'thought' : 'tool'), 'ail-node-svg'));
      const rail = h('div', 'ail-rail', h('span', 'ail-stem top'), node, h('span', 'ail-stem bot'));

      const durEl = h('span', 'ail-dur', durText);
      if (item.running && item.at > 0) durEl.dataset.runAt = String(item.at);

      const chevEl = h('span', 'ail-chev' + (expandable ? '' : ' empty'), expandable ? svgIcon('chevron', 'ail-chev-svg') : null);

      const line = h('div', 'ail-line',
        h('span', 'ail-verb', item.verb || (item.kind === 'thought' ? 'Thought' : 'Done')),
        item.preview ? h('span', 'ail-prev' + (item.mono ? ' mono' : ''), item.preview) : null,
        h('span', 'ail-end', durEl, chevEl));

      const mainCol = h('div', 'ail-row-main', line);

      if (expandable) {
        const drawer = h('div', 'ail-drawer');
        drawer.hidden = !isOpen;
        if (isOpen) {
          drawer.appendChild(h(item.mono ? 'pre' : 'div', item.mono ? 'ail-drawer-pre' : 'ail-drawer-txt', item.text));
        }
        mainCol.appendChild(drawer);

        line.addEventListener('click', () => {
          haptic();
          const nowOpen = !expandedIds.has(item.id);
          if (nowOpen) {
            expandedIds.add(item.id);
            if (!drawer.firstChild) {
              drawer.appendChild(h(item.mono ? 'pre' : 'div', item.mono ? 'ail-drawer-pre' : 'ail-drawer-txt', item.text));
            }
          } else {
            expandedIds.delete(item.id);
          }
          row.classList.toggle('is-open', nowOpen);
          drawer.hidden = !nowOpen;
        });
      }

      row.append(rail, mainCol);
      return row;
    };

    const renderBody = (forceScroll = false) => {
      const s = currentSession;
      if (!s) {
        body.replaceChildren(h('div', 'ail-empty',
          h('div', 'ail-empty-ico', svgIcon('terminal', 'ail-empty-svg')),
          h('b', null, t('w.noOpenSessions')),
          h('small', null, t('w.noAiSessions'))));
        return;
      }

      if (!CONVERSATION_TOOLS.has(s.tool)) {
        const cells = [
          ['Status', s.status || 'idle'],
          ['Model', s.model],
          ['Last tool', s.lastTool],
          ['Tokens', fmtTokens(s.totalTokens)],
        ].filter(([, v]) => v);
        body.replaceChildren(
          h('div', 'ail-kv-list', cells.map(([k, v]) => h('div', 'ail-kv', h('span', null, tp(k)), h('code', null, v)))),
          h('div', 'ail-empty compact', h('small', null, tp('Live timeline is available for Antigravity, Claude Code, Codex, OpenCode, Kiro, and DSH sessions.'))));
        return;
      }

      if (convError && !convData) {
        body.replaceChildren(h('div', 'ail-empty', h('small', null, tp('Could not read the conversation.'))));
        return;
      }

      if (!convData) {
        body.replaceChildren(h('div', 'ail-empty', h('small', null, t('w.loading'))));
        return;
      }

      if (!convData.enabled) {
        const hint = s.tool === 'antigravity'
          ? 'Bật "Show Antigravity chat, tool steps, and questions on the phone" trong Settings › Antigravity sessions.'
          : s.tool === 'codex'
            ? tp('The conversation is off. Turn it on in Settings › Show the Codex conversation on the phone.')
            : tp('The conversation is off. Turn it on in Settings › Claude Code › Show the conversation on the phone.');
        body.replaceChildren(h('div', 'ail-empty', h('b', null, tp('Conversation sharing is off')), h('small', null, hint)));
        return;
      }

      const rawItems = buildTimelineItems(convData);
      if (s.tool === 'codex') rawItems.sort((a, b) => a.at - b.at);
      const items = filter === 'tools'
        ? rawItems.filter((it) => it.kind === 'thought' || it.kind === 'tool')
        : rawItems;

      if (items.length === 0) {
        const note = s.status === 'busy' ? tp('AI is working…') : tp('No activity yet.');
        body.replaceChildren(h('div', 'ail-empty', h('small', null, note)));
        return;
      }

      const wasAtEnd = forceScroll || (body.scrollHeight - body.scrollTop - body.clientHeight < 48);
      const prevScrollTop = body.scrollTop;

      const stream = h('div', 'ail-stream');
      let railGroup = null;

      const flushRail = () => {
        if (railGroup && railGroup.childElementCount > 0) stream.appendChild(railGroup);
        railGroup = null;
      };

      for (const item of items) {
        if (item.kind === 'thought' || item.kind === 'tool') {
          if (!railGroup) railGroup = h('div', 'ail-rail-group');
          railGroup.appendChild(buildTimelineRow(item));
        } else if (item.kind === 'user') {
          flushRail();
          stream.appendChild(h('div', 'ail-user', h('div', 'ail-user-txt', item.text)));
        } else if (item.kind === 'assistant') {
          flushRail();
          stream.appendChild(renderMarkdown(item.text));
        }
      }
      flushRail();

      body.replaceChildren(stream);
      if (wasAtEnd) body.scrollTop = body.scrollHeight;
      else body.scrollTop = prevScrollTop;
    };

    const tickRunningDurations = () => {
      const nodes = body.querySelectorAll('.ail-dur[data-run-at]');
      if (!nodes.length) return;
      const now = clockNow();
      for (const el of nodes) {
        const start = Number(el.dataset.runAt);
        if (start > 0) el.textContent = fmtDuration(Math.max(0, now - start));
      }
    };

    const loadConversation = async (force = false) => {
      if (destroyed || !currentSession || !CONVERSATION_TOOLS.has(currentSession.tool)) return;
      if (fetchInFlight && !force) return;
      const targetId = currentSession.id;
      const minInterval = currentSession.status === 'busy' || currentSession.status === 'waiting' ? 1500 : 4000;
      if (!force && convSessionId === targetId && Date.now() - lastFetchAt < minInterval) return;

      const seq = ++fetchSeq;
      fetchInFlight = true;
      lastFetchAt = Date.now();
      try {
        const d = await api('/work/conversation?id=' + encodeURIComponent(targetId), 'GET', 5000);
        if (destroyed || seq < appliedSeq || currentSessionId !== targetId) return;
        appliedSeq = seq;
        convSessionId = targetId;
        convError = false;
        const sig = JSON.stringify(d);
        if (sig !== lastConvSig) {
          lastConvSig = sig;
          convData = d;
          renderPrompt(false);
          renderBody(false);
        }
      } catch (_) {
        if (!destroyed && currentSessionId === targetId && !convData) {
          convError = true;
          renderBody(false);
        }
      } finally {
        if (seq === fetchSeq) fetchInFlight = false;
      }
    };

    const paintHeader = (s) => {
      if (!s) {
        statusDot.className = 'ail-dot idle';
        titleEl.textContent = tp('Active AI');
        metaEl.textContent = '';
        return;
      }
      const hasPrompt = approvals.some((a) => approvalMatchesSession(s, a));
      const st = hasPrompt ? 'waiting' : (s.status || 'idle');
      statusDot.className = 'ail-dot ' + st;
      titleEl.textContent = titleOf(s);
      const parts = [s.model || toolTitle(s.tool), fmtTokens(s.totalTokens)].filter(Boolean);
      metaEl.textContent = parts.length ? '· ' + parts.join(' · ') : '';
    };

    const update = (kind) => {
      const sessions = D.work?.sessions || [];
      const next = pickSession(sessions);
      const changed = (next?.id || null) !== currentSessionId;
      currentSession = next;
      currentSessionId = next?.id || null;

      paintHeader(next);

      if (changed) {
        convData = null;
        convSessionId = null;
        convError = false;
        lastConvSig = '';
        expandedIds.clear();
        renderPrompt(true);
        renderBody(true);
        if (next && CONVERSATION_TOOLS.has(next.tool)) loadConversation(true);
        return;
      }

      if (kind === 'tick') tickRunningDurations();
      renderPrompt(kind === 'approvals');
      if (next && CONVERSATION_TOOLS.has(next.tool)) {
        if (kind === 'work' || kind === 'approvals' || kind === 'ai-select') loadConversation(true);
        else loadConversation(false);
      }
    };

    const unsubTick = onApprovalsTick(() => {
      if (!destroyed && !promptHost.hidden) renderPrompt(false);
    });

    const destroy = () => {
      destroyed = true;
      clearConfirm();
      clearAlwaysTimer();
      if (typeof unsubTick === 'function') unsubTick();
    };

    return { update, destroy };
  },
};
