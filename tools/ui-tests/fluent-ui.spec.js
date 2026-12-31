const { test, expect } = require('@playwright/test');

const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');

const WEATHER_MOCK = {
  current: {
    temperature_2m: 25.2,
    apparent_temperature: 26.0,
    relative_humidity_2m: 74,
    weather_code: 2,
    is_day: 1,
  },
  hourly: { time: [], temperature_2m: [], weather_code: [], precipitation_probability: [], is_day: [] },
  daily: {
    time: ['2026-12-29'],
    weather_code: [2],
    temperature_2m_max: [27],
    temperature_2m_min: [20],
    precipitation_probability_max: [40],
  },
};

async function openFluent(page, extraConfig = {}) {
  await page.route('https://api.open-meteo.com/**', (route) => route.fulfill({ json: WEATHER_MOCK }));
  await page.goto('/panel/style.css');
  await page.evaluate((extra) => {
    localStorage.clear();
    const cfg = {
      night: { enabled: false },
      rules: [],
      shortcuts: [],
      weather: { city: 'Hà Đông', lat: 20.9719, lon: 105.7788, unit: 'celsius', model: '' },
      depthWallpaper: { baseRev: 'testbase1', fgRev: 'testfg2' },
      systemAccent: { base: '#567c73', light: '#9abeb8' },
      display: {
        theme: 'fluent',
        pageBar: 'rail',
        pageBarSide: 'right',
        pageSwipeDirection: 'vertical',
        idleReturnSec: 0,
        ...(extra.display || {}),
      },
      pages: extra.pages || [
        {
          id: 'home',
          title: 'Home',
          icon: '🏠',
          enabled: true,
          widgets: [{ id: 'fh', type: 'fluent-home', x: 0, y: 0, w: 12, h: 6, options: { showRemaining: true } }],
        },
        {
          id: 'ai',
          title: 'AI quotas',
          icon: '✳️',
          enabled: true,
          widgets: [{ id: 'q', type: 'quotas', x: 0, y: 0, w: 12, h: 6, options: {} }],
        },
        {
          id: 'procs',
          title: 'Processes',
          icon: '⚙️',
          enabled: true,
          widgets: [{ id: 'p', type: 'processes', x: 0, y: 0, w: 12, h: 6, options: {} }],
        },
      ],
    };
    localStorage.setItem('pb-demo-config', JSON.stringify(cfg));
  }, extraConfig);
  await page.goto('/panel/');
  await expect(page.locator('.fh-root')).toBeVisible();
}

test('Fluent Daylight Mica renders Montserrat, 3-layer depth clock + weather pill, blurred media, 3 live radial gauges, light taskbar, and right rail', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await openFluent(page);
  await expect(page.locator('.fh-wp-base')).toHaveClass(/\bloaded\b/);
  await expect(page.locator('.fh-wp-fg')).toHaveClass(/\bloaded\b/);
  const loadedSrcs = await page.evaluate(() => [
    document.querySelector('.fh-wp-base').src,
    document.querySelector('.fh-wp-fg').src,
  ]);
  expect(loadedSrcs.every((s) => s.startsWith('blob:') || s.includes('wallpapers/depth-'))).toBe(true);

  await expect(page.locator('body')).toHaveAttribute('data-theme', 'fluent');
  await expect(page.locator('body')).toHaveClass(/\bpagebar-rail\b/);
  await expect(page.locator('body')).toHaveClass(/\bpager-vertical\b/);

  // Font family includes Montserrat and Fluent Daylight uses light color-scheme
  const themeMeta = await page.evaluate(() => {
    const cs = getComputedStyle(document.body);
    return { font: cs.fontFamily.toLowerCase(), scheme: cs.colorScheme };
  });
  expect(themeMeta.font).toContain('montserrat');
  expect(themeMeta.scheme).toContain('light');

  // Right icon rail is wide (>= 72px, <= 86px), icon-only, seamlessly merged into the outer taskbar-colored bezel
  const railBox = await page.locator('#dots').boundingBox();
  expect(railBox.width).toBeGreaterThanOrEqual(72);
  expect(railBox.width).toBeLessThanOrEqual(86);
  expect(railBox.x + railBox.width).toBeGreaterThanOrEqual(958);
  await expect(page.locator('#dots .dot-nm').first()).toBeHidden();
  await expect(page.locator('#dots .page-all')).toBeHidden();
  await expect(page.locator('#dots .page-pause')).toBeHidden();

  // Outer wrap-around Dark Mica bezel frames #pager on top/left/bottom, merges with right rail,
  // renders inactive rail icons in white, and tints active indicators with the PC Windows theme accent
  const pagerBox = await page.locator('#pager').boundingBox();
  expect(pagerBox.x).toBeGreaterThanOrEqual(8);
  expect(pagerBox.y).toBeGreaterThanOrEqual(8);
  expect(pagerBox.y + pagerBox.height).toBeLessThanOrEqual(492);
  expect(pagerBox.x + pagerBox.width).toBeLessThanOrEqual(railBox.x + 1);
  await expect(page.locator('#fluentShellMica')).toHaveClass(/\bon\b/);
  const frameStyle = await page.evaluate(() => {
    const ps = getComputedStyle(document.getElementById('pager'));
    const ds = getComputedStyle(document.getElementById('dots'));
    const bs = getComputedStyle(document.body);
    const inactiveDot = getComputedStyle(document.querySelectorAll('#dots .dot')[1]);
    const activeRailBar = getComputedStyle(document.querySelector('#dots .dot.on'), '::before');
    const activeAppBar = getComputedStyle(document.querySelector('.fh-app-btn.active'), '::after');
    return {
      pagerRadius: parseFloat(ps.borderTopLeftRadius) || 0,
      railBg: ds.backgroundColor,
      railBorderL: ds.borderLeftWidth,
      bodyBgImg: bs.backgroundImage,
      inactiveDotColor: inactiveDot.color,
      activeRailBarBg: activeRailBar.backgroundColor,
      activeAppBarBg: activeAppBar.backgroundColor,
    };
  });
  expect(frameStyle.pagerRadius).toBeGreaterThanOrEqual(20);
  expect(frameStyle.railBg).toBe('rgba(0, 0, 0, 0)');
  expect(frameStyle.railBorderL).toBe('0px');
  expect(frameStyle.bodyBgImg).toContain('linear-gradient');
  expect(frameStyle.inactiveDotColor).toBe('rgb(255, 255, 255)');
  expect(frameStyle.activeRailBarBg).toBe('rgb(154, 190, 184)');
  expect(frameStyle.activeAppBarBg).toBe('rgb(86, 124, 115)');

  // Outer Dark Mica bezel expands automatically to push #pager and #dots clear of display camera cutouts (left or right)
  const cutoutCheck = await page.evaluate(() => {
    const body = document.body;
    body.style.setProperty('--fluent-safe-l', '24px');
    body.style.setProperty('--fluent-safe-r', '0px');
    const leftPager = document.getElementById('pager').getBoundingClientRect();
    body.style.setProperty('--fluent-safe-l', '0px');
    body.style.setProperty('--fluent-safe-r', '24px');
    const rightRail = document.getElementById('dots').getBoundingClientRect();
    const rightPager = document.getElementById('pager').getBoundingClientRect();
    body.style.removeProperty('--fluent-safe-l');
    body.style.removeProperty('--fluent-safe-r');
    return { leftPagerX: leftPager.left, rightRailRight: 960 - rightRail.right, rightPagerRight: 960 - rightPager.right };
  });
  expect(cutoutCheck.leftPagerX).toBeGreaterThanOrEqual(30);
  expect(cutoutCheck.rightRailRight).toBeGreaterThanOrEqual(24);
  expect(cutoutCheck.rightPagerRight).toBeGreaterThanOrEqual(100);

  // 3-layer depth clock z-index & matching object-fit/object-position + Layer 4 weather pill
  const depthInfo = await page.evaluate(() => {
    const base = document.querySelector('.fh-wp-base');
    const clock = document.querySelector('.fh-clock-layer');
    const fg = document.querySelector('.fh-wp-fg');
    const wx = document.querySelector('.fh-weather');
    const bs = getComputedStyle(base);
    const cs = getComputedStyle(clock);
    const fs = getComputedStyle(fg);
    const ws = getComputedStyle(wx);
    return {
      baseZ: bs.zIndex, clockZ: cs.zIndex, fgZ: fs.zIndex, wxZ: ws.zIndex,
      baseFit: bs.objectFit, fgFit: fs.objectFit,
      basePos: bs.objectPosition, fgPos: fs.objectPosition,
      fgPointer: fs.pointerEvents,
      timeText: document.querySelector('.fh-clock-time').textContent,
    };
  });
  expect(depthInfo.baseZ).toBe('1');
  expect(depthInfo.clockZ).toBe('2');
  expect(depthInfo.fgZ).toBe('3');
  expect(depthInfo.wxZ).toBe('4');
  expect(depthInfo.baseFit).toBe('cover');
  expect(depthInfo.fgFit).toBe('cover');
  expect(depthInfo.basePos).toBe(depthInfo.fgPos);
  expect(depthInfo.fgPointer).toBe('none');
  expect(depthInfo.timeText).toMatch(/^\d{1,2}:\d{2}$/);

  // Weather pill shows live fetched temperature, city and SVG glyph
  await expect(page.locator('.fh-wx-temp')).toHaveText('25°C');
  await expect(page.locator('.fh-wx-sub')).toContainText('Hà Đông');
  await expect(page.locator('.fh-wx-ico svg')).toBeVisible();

  // Right column ~59/41 split + white hero play button + vertical seek thumb + 3 large live radial gauges
  const mediaBox = await page.locator('.fh-media').boundingBox();
  const statsBox = await page.locator('.fh-stats').boundingBox();
  const ratio = mediaBox.height / (mediaBox.height + statsBox.height);
  expect(ratio).toBeGreaterThan(0.52);
  expect(ratio).toBeLessThan(0.72);

  await expect(page.locator('.fh-seek-thumb')).toBeVisible();
  await expect(page.locator('.fh-mbtn.fh-play .fh-play-lbl')).toBeVisible();
  const visiblePlayIcons = await page.evaluate(() => [...document.querySelectorAll('.fh-mbtn.fh-play svg')].filter((el) => getComputedStyle(el).display !== 'none').length);
  expect(visiblePlayIcons).toBe(1);
  await expect(page.locator('.fh-src-time')).toBeVisible();

  // Prev/Next are narrower pill-shaped buttons, Play/Pause keeps fixed width, subtle Volume button opens inline slider + %
  const prevBox = await page.locator('.fh-prev').boundingBox();
  const nextBox = await page.locator('.fh-next').boundingBox();
  const playBoxBefore = await page.locator('.fh-mbtn.fh-play').boundingBox();
  expect(prevBox.width).toBeLessThan(prevBox.height);
  expect(nextBox.width).toBeLessThan(nextBox.height);
  expect(prevBox.width).toBeGreaterThanOrEqual(34);
  await page.locator('.fh-mbtn.fh-play').click();
  const playBoxAfter = await page.locator('.fh-mbtn.fh-play').boundingBox();
  expect(Math.abs(playBoxAfter.width - playBoxBefore.width)).toBeLessThanOrEqual(1);

  // Ghost volume button on right opens inline slider + percentage and hides transport buttons
  await expect(page.locator('.fh-vol-btn')).toBeVisible();
  await expect(page.locator('.fh-vol-bar')).toBeHidden();
  await page.locator('.fh-vol-btn').click();
  await expect(page.locator('.fh-vol-bar')).toBeVisible();
  await expect(page.locator('.fh-vol-pct')).toHaveText(/^\d+%$/);
  await expect(page.locator('.fh-transport')).toBeHidden();
  await page.locator('.fh-vol-close').click();
  await expect(page.locator('.fh-vol-bar')).toBeHidden();
  await expect(page.locator('.fh-transport')).toBeVisible();

  // Session switcher icon on left is hidden with <2 sessions
  const sessVis = await page.evaluate(() => getComputedStyle(document.querySelector('.fh-sess-btn')).visibility);
  expect(sessVis).toBe('hidden');

  await expect(page.locator('.fh-stat')).toHaveCount(3);
  await expect(page.locator('.fh-stat').nth(0)).toContainText('RAM');
  await expect(page.locator('.fh-stat').nth(1)).toContainText('CPU');
  await expect(page.locator('.fh-stat').nth(1)).toContainText('GPU');
  await expect(page.locator('.fh-stat').nth(1).locator('.fh-stat-sub')).toHaveCount(0);
  await expect(page.locator('.fh-stat').nth(2)).toContainText('AGY');
  await expect(page.locator('.fh-gauge svg .fh-g-arc')).toHaveCount(4);
  await expect(page.locator('.fh-gauge svg .fh-g-ico')).toHaveCount(4);
  await expect(page.locator('.fh-gauge svg .fh-g-needle')).toHaveCount(0);
  await expect(page.locator('.fh-stat > .fh-stat-sub')).toHaveCount(2);
  const gaugeBox = await page.locator('.fh-gauge').first().boundingBox();
  expect(gaugeBox.width).toBeGreaterThanOrEqual(54);
  const dualBounds = await page.evaluate(() => {
    const card = document.querySelector('.fh-stat-cpu').getBoundingClientRect();
    const cpu = document.querySelector('.fh-dual-cpu').getBoundingClientRect();
    const gpu = document.querySelector('.fh-dual-gpu').getBoundingClientRect();
    return {
      cpuInside: cpu.top >= card.top && cpu.bottom <= card.bottom && cpu.right <= card.right,
      gpuInside: gpu.top >= card.top && gpu.bottom <= card.bottom && gpu.right <= card.right,
      nonOverlap: gpu.top >= cpu.bottom,
    };
  });
  expect(dualBounds).toEqual({ cpuInside: true, gpuInside: true, nonOverlap: true });

  // Bottom left-aligned Light Frosted Windows 11 Taskbar (Start + Search + Running apps)
  const tbBox = await page.locator('.fh-taskbar').boundingBox();
  expect(tbBox.height).toBeGreaterThanOrEqual(50);
  expect(tbBox.height).toBeLessThanOrEqual(64);
  await expect(page.locator('.fh-tb-start svg')).toBeVisible();
  await expect(page.locator('.fh-tb-search svg')).toBeVisible();
  await expect(page.locator('.fh-app-btn')).toHaveCount(4);
  await expect(page.locator('.fh-app-btn.active')).toHaveCount(1);

  // Right taskbar tray: Mic icon + dot + 4-bar level meter, Camera icon + dot, and Screen Cast icon + dot
  await expect(page.locator('.fh-tb-tray .fh-mic-btn')).toBeVisible();
  await expect(page.locator('.fh-mic-btn .fh-tray-dot')).toBeVisible();
  await expect(page.locator('.fh-mic-btn .fh-mic-bar')).toHaveCount(4);
  await expect(page.locator('.fh-tb-tray .fh-cam-btn')).toBeVisible();
  await expect(page.locator('.fh-cam-btn .fh-tray-dot')).toBeVisible();
  await expect(page.locator('.fh-cam-btn .fh-mic-meter')).toHaveCount(0);
  await expect(page.locator('.fh-tb-tray .fh-cast-btn')).toBeVisible();
  await expect(page.locator('.fh-cast-btn .fh-tray-dot')).toBeVisible();
  await expect(page.locator('.fh-tb-tray .fh-pad-btn')).toBeVisible();
  await expect(page.locator('.fh-pad-btn .fh-tray-dot')).toBeVisible();

  // Tapping Camera button toggles Phone Webcam and replaces Clock & Depth Wallpaper with camera viewfinder
  await page.evaluate(() => {
    window.__camCalls = [];
    window.__micCalls = [];
    window.__castCalls = [];
    window.__camState = { enabled: false, state: 'off', facing: 'front', virtualCam: false, hasFrame: false, frameSeq: 0 };
    window.__castState = { active: false, state: 'off', sunshineRunning: false, moonlightInstalled: true, moonlightPackage: 'com.limelight', problem: null };
    window.__phoneMicState = { state: 'standby', text: 'Standby', muted: false, live: false, inUse: false, onDemand: true, level: -90, peak: 0, output: null };
    window.__privacyState = { mic: false, camera: false, micApps: [], cameraApps: [] };
    const orig = window.fetch;
    window.fetch = (input, init) => {
      const url = typeof input === 'string' ? input : input.url;
      if (url.includes('/screen-cast/toggle')) {
        window.__castCalls.push(url);
        const wantOn = url.includes('on=true');
        window.__castState = {
          active: wantOn, state: wantOn ? 'active' : 'off', sunshineRunning: wantOn,
          moonlightInstalled: true, moonlightPackage: 'com.limelight', problem: null,
        };
        return Promise.resolve(new Response(JSON.stringify(window.__castState), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        }));
      }
      if (url.includes('/phone-mic/mute')) {
        window.__micCalls.push(url);
        const wantMute = url.includes('muted=true');
        window.__phoneMicState = { ...window.__phoneMicState, muted: wantMute, peak: wantMute ? 0 : 0.18 };
        return Promise.resolve(new Response(JSON.stringify({ muted: wantMute }), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        }));
      }
      if (url.includes('/phone-webcam/toggle')) {
        window.__camCalls.push(url);
        const turnOff = url.includes('on=false');
        window.__camState = {
          enabled: !turnOff, state: turnOff ? 'off' : 'live', facing: 'front', virtualCam: !turnOff, hasFrame: false, frameSeq: 0,
        };
        return Promise.resolve(new Response(JSON.stringify(window.__camState), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        }));
      }
      if (url.includes('/phone-webcam/frame')) {
        return Promise.resolve(new Response(null, { status: 404 }));
      }
      if (url.includes('/api/state')) {
        return orig(input, init).then(async (res) => {
          const data = await res.json();
          data.phoneWebcam = window.__camState;
          data.screenCast = window.__castState;
          data.phoneMic = window.__phoneMicState;
          data.privacy = window.__privacyState;
          return new Response(JSON.stringify(data), { status: 200, headers: { 'Content-Type': 'application/json' } });
        });
      }
      return orig(input, init);
    };
  });
  // Even if another PC mic is active, Phone Mic tray stays idle while phoneMic.inUse === false
  await page.evaluate(() => {
    window.__privacyState = { mic: true, camera: false, micApps: ['other-app'], cameraApps: [] };
  });
  await expect(page.locator('.fh-mic-btn')).toHaveClass(/\bidle\b/);
  await expect(page.locator('.fh-mic-btn')).not.toHaveClass(/\bin-use\b/);
  await expect(page.locator('.fh-mic-meter')).toHaveClass(/\bidle\b/);

  // PC opens Phone Mic (phoneMic.inUse === true) -> Mic icon & 4-bar wave meter activate immediately
  await page.evaluate(() => {
    window.__phoneMicState = { ...window.__phoneMicState, state: 'live', text: 'Live', live: true, inUse: true, level: -24, peak: 0.18, output: 'Speakers (Steam Streaming Microphone)' };
    window.__privacyState = { mic: true, camera: false, micApps: ['flowvoice'], cameraApps: [] };
  });
  await expect(page.locator('.fh-mic-btn')).toHaveClass(/\bin-use\b/);
  await expect(page.locator('.fh-mic-meter')).not.toHaveClass(/\bidle\b/);

  // Tapping Mic button mutes & unmutes Phone Mic
  await page.locator('.fh-mic-btn').click();
  await expect(page.locator('.fh-mic-btn')).toHaveClass(/\bmuted\b/);
  await page.locator('.fh-mic-btn').click();
  await expect(page.locator('.fh-mic-btn')).not.toHaveClass(/\bmuted\b/);
  await expect.poll(() => page.evaluate(() => window.__micCalls)).toEqual([
    '/agent/api/phone-mic/mute?muted=true',
    '/agent/api/phone-mic/mute?muted=false',
  ]);
  await page.locator('.fh-cam-btn').click();
  await expect(page.locator('.fh-depth')).toHaveClass(/\bcam-active\b/);
  await expect(page.locator('.fh-cam-layer')).toBeVisible();
  await expect(page.locator('.fh-cam-flip')).toBeVisible();
  await page.locator('.fh-cam-stop').click();
  await expect(page.locator('.fh-depth')).not.toHaveClass(/\bcam-active\b/);

  // Tapping Screen Cast button toggles Sunshine + Moonlight ON and OFF
  await expect(page.locator('.fh-cast-btn')).not.toHaveClass(/\bin-use\b/);
  await page.locator('.fh-cast-btn').click();
  await expect(page.locator('.fh-cast-btn')).toHaveClass(/\bin-use\b/);
  await page.locator('.fh-cast-btn').click();
  await expect(page.locator('.fh-cast-btn')).not.toHaveClass(/\bin-use\b/);
  await expect.poll(() => page.evaluate(() => window.__castCalls)).toEqual([
    '/agent/api/screen-cast/toggle?on=true',
    '/agent/api/screen-cast/toggle?on=false',
  ]);

  // Clicking Start sends Windows hotkey, Search sends Alt+Space, and Depth Clock toggles hide-all-except-Rainmeter
  // Holding Start opens Taskbar (action=taskbar), holding Search triggers PrintScreen (action=printscreen),
  // and clicking an active app icon toggles minimize (removing .active immediately).
  await page.evaluate(() => {
    window.__tbActions = [];
    window.__tbFocusCalls = [];
    const orig = window.fetch;
    window.fetch = (input, init) => {
      const url = typeof input === 'string' ? input : input.url;
      if (url.includes('/controls/running-apps/hotkey') || url.includes('/controls/running-apps/toggle-desktop')) {
        window.__tbActions.push(url);
        if (url.includes('toggle-desktop')) {
          return Promise.resolve(new Response(JSON.stringify({ ok: true, hidden: true, count: 2 }), {
            status: 200, headers: { 'Content-Type': 'application/json' },
          }));
        }
        return Promise.resolve(new Response(JSON.stringify({ ok: true }), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        }));
      }
      if (url.includes('/controls/running-apps/focus')) {
        window.__tbFocusCalls.push(url);
        return Promise.resolve(new Response(JSON.stringify({ ok: true, minimized: true }), {
          status: 200, headers: { 'Content-Type': 'application/json' },
        }));
      }
      return orig(input, init);
    };
  });
  await page.locator('.fh-tb-start').click();
  await page.locator('.fh-tb-search').click();

  // Long-press Start -> opens Taskbar (without firing short click), Long-press Search -> PrintScreen
  await page.evaluate(async () => {
    const hold = async (sel) => {
      const el = document.querySelector(sel);
      const r = el.getBoundingClientRect();
      const opts = { bubbles: true, cancelable: true, pointerId: 11, pointerType: 'touch', button: 0, clientX: r.left + r.width / 2, clientY: r.top + r.height / 2 };
      el.dispatchEvent(new PointerEvent('pointerdown', opts));
      await new Promise((res) => setTimeout(res, 520));
      el.dispatchEvent(new PointerEvent('pointerup', opts));
      el.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
    };
    await hold('.fh-tb-start');
    await hold('.fh-tb-search');
  });

  // Clicking the currently active running-app icon minimizes it (drops .active)
  const activeAppBtn = page.locator('.fh-app-btn.active').first();
  await expect(activeAppBtn).toBeVisible();
  await activeAppBtn.click();
  await expect(page.locator('.fh-app-btn.active')).toHaveCount(0);
  await expect.poll(() => page.evaluate(() => window.__tbFocusCalls.length)).toBe(1);

  // Tapping the clock/depth wallpaper area toggles desktop except Rainmeter (while tapping weather pill does NOT)
  await page.locator('.fh-weather').click();
  await page.locator('.fh-depth').click({ position: { x: 40, y: 40 } });
  await expect.poll(() => page.evaluate(() => window.__tbActions)).toEqual([
    '/agent/api/controls/running-apps/hotkey?action=start',
    '/agent/api/controls/running-apps/hotkey?action=search',
    '/agent/api/controls/running-apps/hotkey?action=taskbar',
    '/agent/api/controls/running-apps/hotkey?action=printscreen',
    '/agent/api/controls/running-apps/toggle-desktop',
  ]);

  // Clicking the currently active rail icon must NOT open the All Pages overview
  await page.locator('#dots .dot').nth(0).click();
  await expect(page.locator('#overview')).toBeHidden();

  // Clicking a right rail icon switches to AI quotas page styled with Fluent Daylight Mica
  await page.locator('#dots .dot').nth(1).click();
  await expect(page.locator('#dots .dot').nth(1)).toHaveClass(/\bon\b/);
  await expect(page.locator('#pager > .page').nth(1)).toHaveClass(/\bv-active\b/);
  await expect(page.locator('.w-quotas .q-card').first()).toBeVisible();
});

test('Vertical swipe moves pages along Y-axis and respects inner scrollable widgets', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await openFluent(page);

  await expect(page.locator('#pager > .page').nth(0)).toHaveClass(/\bv-active\b/);

  // Simulate upward vertical touch swipe on pager -> goes to page 1
  await page.evaluate(() => {
    const pager = document.getElementById('pager');
    const mk = (type, y) => {
      const touch = new Touch({ identifier: 1, target: pager, clientX: 300, clientY: y, pageX: 300, pageY: y });
      const ev = new TouchEvent(type, {
        bubbles: true, cancelable: true,
        touches: type === 'touchend' ? [] : [touch],
        changedTouches: [touch],
      });
      pager.dispatchEvent(ev);
    };
    mk('touchstart', 360);
    mk('touchmove', 260);
    mk('touchmove', 160);
    mk('touchend', 140);
  });

  await expect(page.locator('#pager > .page').nth(1)).toHaveClass(/\bv-active\b/);
  await expect(page.locator('#dots .dot').nth(1)).toHaveClass(/\bon\b/);

  // Simulate downward vertical touch swipe -> back to page 0
  await page.evaluate(() => {
    const pager = document.getElementById('pager');
    const mk = (type, y) => {
      const touch = new Touch({ identifier: 2, target: pager, clientX: 300, clientY: y, pageX: 300, pageY: y });
      const ev = new TouchEvent(type, {
        bubbles: true, cancelable: true,
        touches: type === 'touchend' ? [] : [touch],
        changedTouches: [touch],
      });
      pager.dispatchEvent(ev);
    };
    mk('touchstart', 120);
    mk('touchmove', 240);
    mk('touchmove', 340);
    mk('touchend', 360);
  });

  await expect(page.locator('#pager > .page').nth(0)).toHaveClass(/\bv-active\b/);
});

test('Bundled local depth wallpaper & Mica backdrops load immediately with zero PC dependency', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await page.route('**/api/wallpaper/depth**', (route) => route.abort());
  await page.route('https://api.open-meteo.com/**', (route) => route.fulfill({ json: WEATHER_MOCK }));
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false },
      rules: [],
      shortcuts: [],
      weather: { city: 'Hà Đông', lat: 20.9719, lon: 105.7788, unit: 'celsius', model: '' },
      display: { theme: 'fluent', pageBar: 'rail', pageBarSide: 'right', pageSwipeDirection: 'vertical', idleReturnSec: 0 },
      pages: [{ id: 'home', title: 'Home', icon: '🏠', enabled: true, widgets: [{ id: 'fh', type: 'fluent-home', x: 0, y: 0, w: 12, h: 6, options: {} }] }],
    }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.fh-wp-base')).toHaveClass(/\bloaded\b/);
  await expect(page.locator('.fh-wp-fg')).toHaveClass(/\bloaded\b/);
  await expect(page.locator('#fluentBackdrop')).toHaveClass(/\bon\b/);
  await expect(page.locator('#fluentShellMica')).toHaveClass(/\bon\b/);
  const srcs = await page.evaluate(() => [
    document.querySelector('.fh-wp-base').getAttribute('src'),
    document.querySelector('.fh-wp-fg').getAttribute('src'),
  ]);
  expect(srcs).toEqual(['wallpapers/depth-base.jpg', 'wallpapers/depth-fg.png']);
});

test('Idle dim lowers hardware brightness after 5 min and auto-brightens on Antigravity approval or session waiting', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await page.addInitScript(() => {
    window.__brightnessCalls = [];
    window.__phoneboxKey = 'test-key';
    window.Android = {
      setBrightness(key, value) {
        if (key === 'test-key') window.__brightnessCalls.push(Math.round(value * 100) / 100);
      },
      buzz() {},
      haptic() {},
    };
  });
  await openFluent(page, { display: { idleDimMin: 5 } });

  // Simulate 5+ minutes of no touch via clock offset + applyBurnIn check
  await page.evaluate(async () => {
    const main = await import('/panel/main.js');
    window.__origNow = Date.now;
    window.__clockOffset = 5 * 60_000 + 5000;
    Date.now = () => window.__origNow() + window.__clockOffset;
    main.applyBurnIn();
  });

  await expect(page.locator('body')).toHaveClass(/\bdimmed\b/);
  await expect.poll(() => page.evaluate(() => window.__brightnessCalls.at(-1))).toBe(0.02);

  // Antigravity permission prompt arrives -> automatically undims and restores system brightness (-1)
  await page.evaluate(async () => {
    const main = await import('/panel/main.js');
    main.approvals.push({
      id: 'agy-1',
      source: 'Antigravity',
      project: 'phonebox',
      tool: 'Bash',
      detail: 'dotnet test',
      expiresAt: Date.now() + 60_000,
    });
    main.renderApproval();
  });

  await expect(page.locator('body')).not.toHaveClass(/\bdimmed\b/);
  await expect(page.locator('#approval')).toBeVisible();
  await expect(page.locator('#apSource')).toContainText('Antigravity');
  await expect.poll(() => page.evaluate(() => window.__brightnessCalls.at(-1))).toBe(-1);

  // Clear approval, re-dim after another 5 min, then an Antigravity session enters waiting -> auto-brightens
  await page.evaluate(async () => {
    const main = await import('/panel/main.js');
    main.approvals.length = 0;
    main.renderApproval();
    window.onAgentStream('work', JSON.stringify({
      sessions: [{ id: 'antigravity:conv1', tool: 'antigravity', name: 'phonebox-conv', project: 'phonebox', status: 'busy', since: Date.now() }],
    }));
    window.__clockOffset += 5 * 60_000 + 5000;
    main.applyBurnIn();
  });

  await expect(page.locator('body')).toHaveClass(/\bdimmed\b/);
  await expect.poll(() => page.evaluate(() => window.__brightnessCalls.at(-1))).toBe(0.02);

  await page.evaluate(() => {
    window.onAgentStream('work', JSON.stringify({
      sessions: [{ id: 'antigravity:conv1', tool: 'antigravity', name: 'phonebox-conv', project: 'phonebox', status: 'waiting', waitingFor: 'Question', since: Date.now() }],
    }));
  });

  await expect(page.locator('body')).not.toHaveClass(/\bdimmed\b/);
  await expect.poll(() => page.evaluate(() => window.__brightnessCalls.at(-1))).toBe(-1);
  await page.evaluate(() => { if (window.__origNow) Date.now = window.__origNow; });
});

test('High-speed Touchpad mode hides all buttons, accelerates 1-finger move, handles 2-finger right-click/scroll, 3-finger swipe, and 5-finger exit', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await page.addInitScript(() => {
    window.__tpCalls = [];
    window.__phoneboxKey = 'test-key';
    window.Android = {
      trackpad(key, type, dx, dy, delta) {
        if (key === 'test-key') window.__tpCalls.push({ type, dx, dy, delta });
      },
      trackpadDrop() {},
      setBrightness() {},
      buzz() {},
      haptic() {},
    };
  });
  await openFluent(page);

  // Touchpad overlay does not appear until the user taps the Touchpad button
  await expect(page.locator('#pbTouchpadOverlay')).toHaveCount(0);
  await page.locator('.fh-pad-btn').click();

  // Full-screen button-free touchpad is active and hides #pager & #dots
  await expect(page.locator('body')).toHaveClass(/\btouchpad-active\b/);
  await expect(page.locator('#pbTouchpadOverlay')).toHaveClass(/\bon\b/);
  await expect(page.locator('#pbTouchpadOverlay button')).toHaveCount(0);
  await expect(page.locator('#pager')).toBeHidden();
  await expect(page.locator('#dots')).toBeHidden();

  // Dispatch realistic multi-touch gestures directly on the overlay
  await page.evaluate(() => {
    const el = document.getElementById('pbTouchpadOverlay');
    const fire = (type, pts, changed = pts) => {
      const mk = (p) => new Touch({ identifier: p.id, target: el, clientX: p.x, clientY: p.y, pageX: p.x, pageY: p.y });
      const ev = new TouchEvent(type, {
        bubbles: true, cancelable: true,
        touches: pts.map(mk),
        changedTouches: changed.map(mk),
      });
      el.dispatchEvent(ev);
    };

    // 1) 1-finger fast move (high-speed acceleration)
    fire('touchstart', [{ id: 1, x: 200, y: 200 }]);
    fire('touchmove', [{ id: 1, x: 260, y: 210 }]);
    fire('touchend', [], [{ id: 1, x: 260, y: 210 }]);

    // 2) 1-finger quick tap -> left click
    fire('touchstart', [{ id: 2, x: 300, y: 220 }]);
    fire('touchend', [], [{ id: 2, x: 300, y: 220 }]);

    // 3) 2-finger quick tap -> right click
    const twoTap = [{ id: 3, x: 320, y: 220 }, { id: 4, x: 380, y: 220 }];
    fire('touchstart', twoTap);
    fire('touchend', [], twoTap);

    // 4) 2-finger hold & drag -> smooth scroll
    fire('touchstart', [{ id: 5, x: 320, y: 260 }, { id: 6, x: 380, y: 260 }]);
    fire('touchmove', [{ id: 5, x: 320, y: 220 }, { id: 6, x: 380, y: 220 }]);
    fire('touchend', [], [{ id: 5, x: 320, y: 220 }, { id: 6, x: 380, y: 220 }]);

    // 5) 3-finger swipe up -> swipe3up (Task View)
    fire('touchstart', [{ id: 7, x: 280, y: 300 }, { id: 8, x: 340, y: 300 }, { id: 9, x: 400, y: 300 }]);
    fire('touchmove', [{ id: 7, x: 280, y: 220 }, { id: 8, x: 340, y: 220 }, { id: 9, x: 400, y: 220 }]);
    fire('touchend', [], [{ id: 7, x: 280, y: 220 }, { id: 8, x: 340, y: 220 }, { id: 9, x: 400, y: 220 }]);
  });

  const calls = await page.evaluate(() => window.__tpCalls);
  const moveCall = calls.find((c) => c.type === 'move');
  expect(moveCall).toBeTruthy();
  expect(moveCall.dx).toBeGreaterThan(60); // velocity acceleration > 1.0x
  expect(calls.some((c) => c.type === 'click')).toBe(true);
  expect(calls.some((c) => c.type === 'rightClick')).toBe(true);
  expect(calls.some((c) => c.type === 'scroll')).toBe(true);
  expect(calls.some((c) => c.type === 'swipe3up')).toBe(true);

  // 6) 5-finger touch -> immediately exits Touchpad mode and restores PhoneBox UI
  await page.evaluate(() => {
    const el = document.getElementById('pbTouchpadOverlay');
    const pts = [1, 2, 3, 4, 5].map((id) => new Touch({ identifier: id, target: el, clientX: 150 + id * 80, clientY: 240, pageX: 150 + id * 80, pageY: 240 }));
    el.dispatchEvent(new TouchEvent('touchstart', { bubbles: true, cancelable: true, touches: pts, changedTouches: pts }));
  });
  await expect(page.locator('body')).not.toHaveClass(/\btouchpad-active\b/);
  await expect(page.locator('#pbTouchpadOverlay')).not.toHaveClass(/\bon\b/);
  await expect(page.locator('#pager')).toBeVisible();
  await expect(page.locator('#dots')).toBeVisible();
});

test('Touchpad 2-finger scroll locks strictly to horizontal within 30° or vertical otherwise (never both) and suppresses 2-finger landing jitter', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await page.addInitScript(() => {
    window.__tpCalls = [];
    window.__phoneboxKey = 'test-key';
    window.Android = {
      trackpad(key, type, dx, dy, delta) {
        if (key === 'test-key') window.__tpCalls.push({ type, dx, dy, delta });
      },
      trackpadDrop() {},
      setBrightness() {},
      buzz() {},
      haptic() {},
    };
  });
  await openFluent(page);
  await page.locator('.fh-pad-btn').click();
  await expect(page.locator('#pbTouchpadOverlay')).toHaveClass(/\bon\b/);

  const res = await page.evaluate(() => {
    const el = document.getElementById('pbTouchpadOverlay');
    const fire = (type, pts, changed = pts) => {
      const mk = (p) => new Touch({ identifier: p.id, target: el, clientX: p.x, clientY: p.y, pageX: p.x, pageY: p.y });
      el.dispatchEvent(new TouchEvent(type, {
        bubbles: true, cancelable: true,
        touches: pts.map(mk),
        changedTouches: changed.map(mk),
      }));
    };

    // A) 2-finger swipe at ~24° off horizontal (dx=40, dy=18 -> <= 30°) followed by diagonal drift
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 1, x: 200, y: 200 }, { id: 2, x: 260, y: 200 }]);
    fire('touchmove', [{ id: 1, x: 240, y: 218 }, { id: 2, x: 300, y: 218 }]);
    fire('touchmove', [{ id: 1, x: 265, y: 255 }, { id: 2, x: 325, y: 255 }]);
    fire('touchend', [], [{ id: 1, x: 265, y: 255 }, { id: 2, x: 325, y: 255 }]);
    const horizCalls = window.__tpCalls.map((c) => c.type);

    // B) 2-finger swipe at ~56° off horizontal (dx=20, dy=-30 -> > 30°) followed by sideways drift
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 3, x: 300, y: 300 }, { id: 4, x: 360, y: 300 }]);
    fire('touchmove', [{ id: 3, x: 320, y: 270 }, { id: 4, x: 380, y: 270 }]);
    fire('touchmove', [{ id: 3, x: 355, y: 240 }, { id: 4, x: 415, y: 240 }]);
    fire('touchend', [], [{ id: 3, x: 355, y: 240 }, { id: 4, x: 415, y: 240 }]);
    const vertCalls = window.__tpCalls.map((c) => c.type);

    // C) 1st finger lands and jitters 4px before 2nd finger lands -> no accidental cursor 'move'
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 5, x: 400, y: 250 }]);
    fire('touchmove', [{ id: 5, x: 404, y: 252 }]);
    fire('touchstart', [{ id: 5, x: 404, y: 252 }, { id: 6, x: 464, y: 252 }], [{ id: 6, x: 464, y: 252 }]);
    fire('touchmove', [{ id: 5, x: 404, y: 212 }, { id: 6, x: 464, y: 212 }]);
    fire('touchend', [], [{ id: 5, x: 404, y: 212 }, { id: 6, x: 464, y: 212 }]);
    const landingCalls = window.__tpCalls.map((c) => c.type);

    return { horizCalls, vertCalls, landingCalls };
  });

  expect(res.horizCalls.length).toBeGreaterThan(0);
  expect(res.horizCalls.every((t) => t === 'hscroll')).toBe(true);

  expect(res.vertCalls.length).toBeGreaterThan(0);
  expect(res.vertCalls.every((t) => t === 'scroll')).toBe(true);

  expect(res.landingCalls.includes('move')).toBe(false);
  expect(res.landingCalls.some((t) => t === 'scroll')).toBe(true);
});

test('Touchpad FSM rejects staggered-lift taps, post-gesture bounce, edge-curtain taps, and accidental pinch during scroll', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await page.addInitScript(() => {
    window.__tpCalls = [];
    window.__phoneboxKey = 'test-key';
    window.Android = {
      trackpad(key, type, dx, dy, delta) {
        if (key === 'test-key') window.__tpCalls.push({ type, dx, dy, delta });
      },
      trackpadDrop() {},
      setBrightness() {},
      buzz() {},
      haptic() {},
    };
  });
  await openFluent(page);
  await page.locator('.fh-pad-btn').click();
  await expect(page.locator('#pbTouchpadOverlay')).toHaveClass(/\bon\b/);

  const res = await page.evaluate(async () => {
    const el = document.getElementById('pbTouchpadOverlay');
    const fire = (type, pts, changed = pts) => {
      const mk = (p) => new Touch({ identifier: p.id, target: el, clientX: p.x, clientY: p.y, pageX: p.x, pageY: p.y });
      el.dispatchEvent(new TouchEvent(type, {
        bubbles: true, cancelable: true,
        touches: pts.map(mk),
        changedTouches: changed.map(mk),
      }));
    };
    const wait = (ms) => new Promise((r) => setTimeout(r, ms));

    // 1) Scroll with slight natural finger spread (12px) -> stays scroll, never jumps to pinch/spread
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 1, x: 300, y: 200 }, { id: 2, x: 360, y: 200 }]);
    fire('touchmove', [{ id: 1, x: 294, y: 232 }, { id: 2, x: 366, y: 232 }]);
    // Staggered release: lift finger 2 first, move finger 1 slightly, then lift finger 1 -> DRAINING blocks move & click
    fire('touchend', [{ id: 1, x: 294, y: 232 }], [{ id: 2, x: 366, y: 232 }]);
    fire('touchmove', [{ id: 1, x: 298, y: 236 }]);
    fire('touchend', [], [{ id: 1, x: 298, y: 236 }]);
    // Immediate bounce tap within 100ms post-gesture cooldown -> blocked
    fire('touchstart', [{ id: 3, x: 300, y: 240 }]);
    fire('touchend', [], [{ id: 3, x: 300, y: 240 }]);
    await wait(380);
    const scrollDrainAndBounce = window.__tpCalls.map((c) => c.type);

    // 2) Deliberate opposite-direction spread (46px apart, centroid stationary) -> locks to pinch & emits spread
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 10, x: 300, y: 250 }, { id: 11, x: 360, y: 250 }]);
    fire('touchmove', [{ id: 10, x: 277, y: 250 }, { id: 11, x: 383, y: 250 }]);
    fire('touchend', [], [{ id: 10, x: 277, y: 250 }, { id: 11, x: 383, y: 250 }]);
    const pinchCalls = window.__tpCalls.map((c) => c.type);

    // 3) Staggered 2-finger tap -> exactly 1 rightClick, 0 click
    await wait(120);
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 20, x: 400, y: 250 }]);
    fire('touchstart', [{ id: 20, x: 400, y: 250 }, { id: 21, x: 460, y: 250 }], [{ id: 21, x: 460, y: 250 }]);
    fire('touchend', [{ id: 20, x: 400, y: 250 }], [{ id: 21, x: 460, y: 250 }]);
    fire('touchend', [], [{ id: 20, x: 400, y: 250 }]);
    await wait(380);
    const staggeredRightClick = window.__tpCalls.map((c) => c.type);

    // 4) Edge Curtain tap near left border (x=6 < 14px) -> rejected, 0 click
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 30, x: 6, y: 250 }]);
    fire('touchend', [], [{ id: 30, x: 6, y: 250 }]);
    await wait(380);
    const edgeCurtainTap = window.__tpCalls.map((c) => c.type);

    // 5) One finger leads by 30px while 2nd finger lags (2px) during scroll start -> must NOT trigger pinch/spread or rightClick
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 40, x: 300, y: 200 }, { id: 41, x: 360, y: 200 }]);
    fire('touchmove', [{ id: 40, x: 300, y: 230 }, { id: 41, x: 360, y: 202 }]);
    fire('touchmove', [{ id: 40, x: 300, y: 260 }, { id: 41, x: 360, y: 232 }]);
    fire('touchend', [], [{ id: 40, x: 300, y: 260 }, { id: 41, x: 360, y: 232 }]);
    const laggingFingerScroll = window.__tpCalls.map((c) => c.type);

    // 6) Staggered 2-finger lift where remaining finger drags 15px -> must NOT trigger rightClick
    await wait(120);
    window.__tpCalls.length = 0;
    fire('touchstart', [{ id: 50, x: 320, y: 220 }, { id: 51, x: 380, y: 220 }]);
    fire('touchend', [{ id: 50, x: 320, y: 220 }], [{ id: 51, x: 380, y: 220 }]);
    fire('touchmove', [{ id: 50, x: 320, y: 235 }]);
    fire('touchend', [], [{ id: 50, x: 320, y: 235 }]);
    const draggedTwoFingerLift = window.__tpCalls.map((c) => c.type);

    return {
      scrollDrainAndBounce, pinchCalls, staggeredRightClick, edgeCurtainTap,
      laggingFingerScroll, draggedTwoFingerLift,
    };
  });

  expect(res.scrollDrainAndBounce.some((t) => t === 'scroll')).toBe(true);
  expect(res.scrollDrainAndBounce.includes('spread')).toBe(false);
  expect(res.scrollDrainAndBounce.includes('pinch')).toBe(false);
  expect(res.scrollDrainAndBounce.includes('move')).toBe(false);
  expect(res.scrollDrainAndBounce.includes('click')).toBe(false);

  expect(res.pinchCalls).toEqual(['spread']);
  expect(res.staggeredRightClick).toEqual(['rightClick']);
  expect(res.edgeCurtainTap).toEqual([]);
  expect(res.laggingFingerScroll.some((t) => t === 'scroll')).toBe(true);
  expect(res.laggingFingerScroll.includes('spread')).toBe(false);
  expect(res.laggingFingerScroll.includes('pinch')).toBe(false);
  expect(res.laggingFingerScroll.includes('rightClick')).toBe(false);
  expect(res.draggedTwoFingerLift).toEqual([]);
});

test('Fluent Music panel expands to full panel width with lyrics on the left and Expressive player on the right', async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 500 });
  await openFluent(page, {
    pages: [
      {
        id: 'home',
        title: 'Home',
        icon: '🏠',
        enabled: true,
        widgets: [{ id: 'fh', type: 'fluent-home', x: 0, y: 0, w: 12, h: 6, options: { showRemaining: true } }],
      },
      {
        id: 'music',
        title: 'Music',
        icon: '🎵',
        enabled: true,
        widgets: [
          { id: 'media', type: 'media', x: 0, y: 0, w: 8, h: 6, options: {} },
          { id: 'clock', type: 'clock', x: 8, y: 0, w: 4, h: 6, options: {} },
        ],
      },
    ],
  });

  // Switch to the Music page via the right icon rail
  await page.locator('#dots .dot').nth(1).click();
  const media = page.locator('.w-media');
  await expect(media).toBeVisible();

  const before = await page.evaluate(() => {
    const grid = document.querySelector('.w-media').closest('.grid').getBoundingClientRect();
    const card = document.querySelector('.w-media').getBoundingClientRect();
    return { gridW: grid.width, cardW: card.width };
  });
  expect(before.cardW).toBeLessThan(before.gridW * 0.75);

  // Tap expand button -> fills full panel, lyrics left, player right (large square art on top)
  await media.locator('.m-act-expand').click();
  await expect(media).toHaveClass(/\bm-expanded\b/);

  const expanded = await page.evaluate(() => {
    const card = document.querySelector('.w-media');
    const grid = card.closest('.grid').getBoundingClientRect();
    const c = card.getBoundingClientRect();
    const ly = card.querySelector('.m-lyrics-stage').getBoundingClientRect();
    const top = card.querySelector('.m-top').getBoundingClientRect();
    const art = card.querySelector('.art-wrap').getBoundingClientRect();
    const txt = card.querySelector('.m-text').getBoundingClientRect();
    const pills = card.querySelector('.m-pill-pair').getBoundingClientRect();
    const prog = card.querySelector('.m-progress').getBoundingClientRect();
    const ctrl = card.querySelector('.m-controls').getBoundingClientRect();
    return {
      fillsGridW: Math.abs(c.width - grid.width) <= 2,
      fillsGridH: Math.abs(c.height - grid.height) <= 2,
      playerRightOfLyrics: top.left >= ly.right - 2 && prog.left >= ly.right - 2 && ctrl.left >= ly.right - 2,
      artIsLargeSquare: art.width >= 120 && Math.abs(art.width - art.height) <= 3,
      artAboveText: art.bottom <= txt.top + 2,
      pillsRightOfText: pills.left >= txt.right - 2,
      progBelowTop: prog.top >= top.bottom - 2,
      ctrlBelowProg: ctrl.top >= prog.bottom - 2,
      ctrlInsideCard: ctrl.bottom <= c.bottom + 1,
    };
  });
  expect(expanded).toEqual({
    fillsGridW: true,
    fillsGridH: true,
    playerRightOfLyrics: true,
    artIsLargeSquare: true,
    artAboveText: true,
    pillsRightOfText: true,
    progBelowTop: true,
    ctrlBelowProg: true,
    ctrlInsideCard: true,
  });

  // Tap expand button again -> collapses back to 8x6 slot
  await media.locator('.m-act-expand').click();
  await expect(media).not.toHaveClass(/\bm-expanded\b/);
  const after = await page.evaluate(() => {
    const grid = document.querySelector('.w-media').closest('.grid').getBoundingClientRect();
    const card = document.querySelector('.w-media').getBoundingClientRect();
    return { gridW: grid.width, cardW: card.width };
  });
  expect(after.cardW).toBeLessThan(after.gridW * 0.75);
});
