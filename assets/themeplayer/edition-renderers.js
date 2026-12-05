const STAGE_WIDTH = 1280;
const STAGE_HEIGHT = 720;
const MAX_TIMELINE_BYTES = 128 * 1024;
const MAX_FRAME_COUNT = 32;
const MAX_DELTA_SECONDS = 0.25;
// 可见状态下挂钟走了这么久而时间轴一动没动，就认定它停摆了，用真实经过时间补一格。
const STALL_WALL_CLOCK_SECONDS = 1;
// hidden 只当「暂停推进」的提示，不当永久的免死金牌：真隐藏的页面拿不到 rAF 回调，
// 所以超过这个宽限期还有帧回调，说明 hidden 报的是假话。
const HIDDEN_GRACE_SECONDS = 1;
// 幕布最多驻留 revealSeconds 的这么多倍墙钟时间，超过就按已揭幕处理。
const CURTAIN_HOLD_FACTOR = 2;

const VNEW_IDS = Object.freeze([6, 7, 8, 9, 10, 11, 12, 14, 15, 16, 17]);
const OL_IDS = Object.freeze([3, 4, 5, 18, 19, 20]);

export function startEditionThemePlayback(canvas, rawThemeBase, requestedMode, variant, onFirstFrame, indicator) {
  'use strict';

  let stopped = false;
  let firstFrame = false;
  let completed = false;
  let failed = false;
  let frameHandle = 0;
  let lastTimestamp = null;
  // 与 lastTimestamp 平行的挂钟，用来判断「可见却一直没推进」；hidden 期间会被清掉，
  // 那是暂停不是补帧，最小化省下来的时间不能算进时间轴。
  let lastWallClock = null;
  // 页面第一次报 hidden 的挂钟时间，配合 HIDDEN_GRACE_SECONDS 识别误报。
  let hiddenSinceWall = null;
  // 进入暂停（hidden）的挂钟时刻，恢复时把它从幕布驻留里扣掉。
  let pausedWallStart = null;
  // 幕布开始压黑的挂钟时间，给「揭幕」设一个驻留上限。
  let curtainWallStart = null;
  let elapsed = 0;
  let sceneElapsed = 0;
  let sceneIndex = 0;
  let timeline = null;
  let logoTimeline = null;
  let order = [];
  let sceneImages = [];
  let logoImage = null;
  let themeBase = null;
  let context = null;

  const mode = requestedMode;
  const edition = variant;
  const stage = [STAGE_WIDTH, STAGE_HEIGHT];
  const cache = new Map();

  const stop = () => {
    stopped = true;
    if (frameHandle) cancelAnimationFrame(frameHandle);
    frameHandle = 0;
    lastTimestamp = null;
  };

  const postHostMessage = (type, details = {}) => {
    const bridge = globalThis.window?.chrome?.webview;
    if (!bridge || typeof bridge.postMessage !== 'function') return;
    bridge.postMessage({
      source: 'launcher-theme-player',
      schemaVersion: 1,
      type,
      mode,
      ...details,
    });
  };

  const fail = (error) => {
    if (stopped || failed || completed) return;
    failed = true;
    stop();
    postHostMessage('error', {
      message: error instanceof Error ? error.message : String(error),
    });
  };

  const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
  const quartOut = (value) => 1 - (1 - clamp(value, 0, 1)) ** 4;
  const sineOut = (value) => Math.sin(clamp(value, 0, 1) * Math.PI / 2);

  function parseThemeBase(raw) {
    if (typeof raw !== 'string' || !raw) throw new Error('缺少 themeBase 参数。');
    let base;
    try {
      base = new URL(raw);
    } catch {
      throw new Error('themeBase 不是有效 URL。');
    }
    if (base.protocol !== 'https:' || base.hostname !== 'theme-assets.local' || base.port ||
        base.username || base.password || base.pathname !== '/' || base.search || base.hash) {
      throw new Error('themeBase 必须是 https://theme-assets.local/ 根地址。');
    }
    return base;
  }

  function normalizeAssetPath(rawPath, extension) {
    if (typeof rawPath !== 'string' || !rawPath) throw new Error('主题资源路径为空。');
    let path = rawPath.replace(/^site\//i, '');
    if (path.startsWith('/') || path.includes('\\') || path.split('/').some((part) => !part || part === '.' || part === '..')) {
      throw new Error(`主题资源路径无效：${rawPath}`);
    }
    if (!/^media\/[a-z0-9._/-]+$/i.test(path) || !path.toLowerCase().endsWith(extension)) {
      throw new Error(`主题资源类型不受支持：${rawPath}`);
    }
    return path;
  }

  function assetUrl(rawPath, extension) {
    const path = normalizeAssetPath(rawPath, extension);
    const url = new URL(path, themeBase);
    if (url.origin !== 'https://theme-assets.local' || url.pathname !== `/${path}` ||
        url.search || url.hash || url.username || url.password) {
      throw new Error(`主题资源路径越过允许的素材源：${rawPath}`);
    }
    return url;
  }

  async function fetchJson(rawPath) {
    const path = normalizeAssetPath(rawPath, '.json');
    const key = `json:${path}`;
    if (cache.has(key)) return cache.get(key);
    const response = await fetch(assetUrl(path, '.json'), {
      method: 'GET',
      mode: 'cors',
      credentials: 'omit',
      redirect: 'error',
      referrerPolicy: 'no-referrer',
      cache: 'default',
      headers: { Accept: 'application/json' },
    });
    if (!response.ok) throw new Error(`素材请求失败：${path} (${response.status})`);
    const text = await response.text();
    if (text.length > MAX_TIMELINE_BYTES) throw new Error(`时间线过大：${path}`);
    let value;
    try {
      value = JSON.parse(text);
    } catch {
      throw new Error(`时间线 JSON 无效：${path}`);
    }
    cache.set(key, value);
    return value;
  }

  function loadImage(rawPath) {
    const extension = rawPath.toLowerCase().endsWith('.png') ? '.png' : '.webp';
    const path = normalizeAssetPath(rawPath, extension);
    const key = `image:${path}`;
    if (cache.has(key)) return cache.get(key);
    const promise = new Promise((resolve, reject) => {
      const image = new Image();
      image.decoding = 'async';
      image.onload = () => resolve(image);
      image.onerror = () => reject(new Error(`图片加载失败：${path}`));
      image.src = assetUrl(path, extension).href;
    });
    cache.set(key, promise);
    return promise;
  }

  function validateCommonTimeline(data) {
    if (!data || data.version !== 1 || data.context !== 'CTX_GAMELOAD_NEWS' ||
        !Array.isArray(data.stage) || data.stage.join('x') !== '1280x720' ||
        !Array.isArray(data.orders) || data.orders.length !== 3 ||
        !data.timing || !Number.isFinite(data.timing.revealSeconds) ||
        !Number.isFinite(data.timing.nextFadeAtSeconds) || !Number.isFinite(data.timing.darkenSeconds) ||
        !Number.isFinite(data.timing.curtainAlpha) || data.timing.revealSeconds < 0 ||
        data.timing.nextFadeAtSeconds < data.timing.revealSeconds || data.timing.darkenSeconds <= 0 ||
        data.timing.curtainAlpha < 0 || data.timing.curtainAlpha > 1 ||
        !data.hud || typeof data.hud.spinner !== 'string' || typeof data.hud.spinnerTimeline !== 'string') {
      throw new Error('版本主题时间线无效。');
    }
    normalizeAssetPath(data.hud.spinner, '.webp');
    normalizeAssetPath(data.hud.spinnerTimeline, '.json');
    const allowed = new Set(edition === 'ol' ? OL_IDS : VNEW_IDS);
    for (const candidate of data.orders) {
      if (!Array.isArray(candidate) || candidate.length === 0 || candidate.length > MAX_FRAME_COUNT ||
          new Set(candidate).size !== candidate.length || candidate.some((id) => !allowed.has(id))) {
        throw new Error('版本主题场景顺序无效。');
      }
    }
    if (!data.intro || !Number.isFinite(data.intro.durationSeconds) || data.intro.durationSeconds <= 0) {
      throw new Error('版本主题片头时长无效。');
    }
    if (edition === 'ol') {
      if (data.mode !== 'gta-online-static' || !data.logo || data.logo.placement !== 'independent' ||
          typeof data.logo.image !== 'string' || typeof data.logo.timeline !== 'string') {
        throw new Error('GTA Online 独立标志配置无效。');
      }
      normalizeAssetPath(data.logo.image, '.png');
      normalizeAssetPath(data.logo.timeline, '.json');
    }
    return data;
  }

  function validateSpinner(data) {
    if (!data || data.fps !== 30 || !Array.isArray(data.matrices) || data.matrices.length === 0 ||
        data.matrices.length > 120 || data.matrices.some((matrix) =>
          !Array.isArray(matrix) || matrix.length !== 4 || matrix.some((value) => !Number.isFinite(value)))) {
      throw new Error('转圈时间线无效。');
    }
    return data;
  }

  function validateLogo(data) {
    if (!data || data.fps !== 30 || !Array.isArray(data.origin) || data.origin.length !== 2 ||
        data.origin.some((value) => !Number.isFinite(value)) || !Array.isArray(data.bounds) ||
        data.bounds.length !== 4 || data.bounds.some((value) => !Number.isFinite(value)) ||
        data.bounds[2] <= data.bounds[0] || data.bounds[3] <= data.bounds[1] ||
        !Array.isArray(data.frames) || data.frames.length === 0 || data.frames.length > 300 ||
        data.frames.some((frame) => frame !== null &&
          (!Array.isArray(frame) || frame.length !== 4 || frame.some((value) => !Number.isFinite(value))))) {
      throw new Error('GTA Online 标志时间线无效。');
    }
    return data;
  }

  function framePath(id) {
    return `media/frames/loadingnewsscreenbg${id}.webp`;
  }

  function resizeCanvas() {
    const { width, height } = canvas.getBoundingClientRect();
    const dpr = Math.min(2, Math.max(1, window.devicePixelRatio || 1));
    const pixelsWide = Math.max(1, Math.round(width * dpr));
    const pixelsHigh = Math.max(1, Math.round(height * dpr));
    if (canvas.width !== pixelsWide) canvas.width = pixelsWide;
    if (canvas.height !== pixelsHigh) canvas.height = pixelsHigh;
    context.setTransform(pixelsWide / STAGE_WIDTH, 0, 0, pixelsHigh / STAGE_HEIGHT, 0, 0);
    context.imageSmoothingEnabled = true;
  }

  function clear() {
    context.save();
    context.setTransform(1, 0, 0, 1, 0, 0);
    context.fillStyle = '#000';
    context.fillRect(0, 0, canvas.width, canvas.height);
    context.restore();
  }

  function drawImage(image) {
    if (!image) return;
    context.drawImage(image, 0, 0, STAGE_WIDTH, STAGE_HEIGHT);
  }

  function drawCurtain(position) {
    const timing = timeline.timing;
    if (position >= timing.revealSeconds) {
      // 这一幕的揭幕已经正常走完，驻留计时作废；下一次加幕重新计。
      curtainWallStart = null;
      const opacity = timing.curtainAlpha * quartOut((position - timing.nextFadeAtSeconds) / timing.darkenSeconds);
      if (opacity <= 0) return;
      context.fillStyle = `rgba(0,0,0,${clamp(opacity, 0, 1)})`;
      context.fillRect(0, 0, STAGE_WIDTH, STAGE_HEIGHT);
      return;
    }

    const wall = performance.now();
    curtainWallStart ??= wall;
    // 驻留上限：时间轴一帧没走时 position 恒为 0，幕布就恒为 curtainAlpha（现场 0.99），
    // 画面等于全黑且永不解冻。压了 revealSeconds 两倍的墙钟时间就按「已揭幕」处理 ——
    // 少一段渐显，总比界面一直黑着强。正常播放时走到 revealSeconds 只花 revealSeconds 秒，
    // 这道闸不会误伤。
    if (wall - curtainWallStart > timing.revealSeconds * CURTAIN_HOLD_FACTOR * 1000)
      return;

    const opacity = timing.curtainAlpha * (1 - sineOut(position / timing.revealSeconds));
    if (opacity <= 0) return;
    context.fillStyle = `rgba(0,0,0,${clamp(opacity, 0, 1)})`;
    context.fillRect(0, 0, STAGE_WIDTH, STAGE_HEIGHT);
  }

  function logoFrameAt(time) {
    if (!logoTimeline) return null;
    const index = clamp(Math.floor(time * logoTimeline.fps), 0, logoTimeline.frames.length - 1);
    return logoTimeline.frames[index];
  }

  function drawLogo(time) {
    const frame = logoFrameAt(time);
    if (!frame || !logoImage) return;
    const [scaleX, scaleY, dx, dy] = frame;
    const [originX, originY] = logoTimeline.origin;
    const [left, top, right, bottom] = logoTimeline.bounds;
    const width = (right - left) * scaleX;
    const height = (bottom - top) * scaleY;
    context.drawImage(
      logoImage,
      originX + dx + left * scaleX,
      originY + dy + top * scaleY,
      width,
      height,
    );
  }

  function drawLauncher(time) {
    clear();
    const duration = timeline.intro.durationSeconds;
    const progress = clamp(time / duration, 0, 0.999999);
    const index = Math.min(order.length - 1, Math.floor(progress * order.length));
    drawImage(sceneImages[index]);
    const local = (progress * order.length) % 1;
    context.fillStyle = `rgba(0,0,0,${1 - quartOut(local)})`;
    context.fillRect(0, 0, STAGE_WIDTH, STAGE_HEIGHT);
    if (edition === 'ol') drawLogo(time);
  }

  function drawGame() {
    clear();
    drawImage(sceneImages[sceneIndex]);
    drawCurtain(sceneElapsed);
  }

  function render() {
    if (!context || !timeline || sceneImages.length === 0) return;
    resizeCanvas();
    if (mode === 'launcher') drawLauncher(elapsed);
    else drawGame();
  }

  function postCompleted() {
    if (completed || stopped || failed) return;
    completed = true;
    stop();
    postHostMessage('completed');
  }

  function tick(timestamp) {
    frameHandle = 0;
    if (stopped || failed || completed) return;

    const wall = performance.now();
    const hidden = Boolean(globalThis.document?.hidden);

    if (hidden) {
      hiddenSinceWall ??= wall;
      if (wall - hiddenSinceWall < HIDDEN_GRACE_SECONDS * 1000) {
        // 最小化 / 切到后台：暂停推进（这段时间不算补帧），但下一帧照样排队 ——
        // 以前这里直接 return 连帧都不排，一旦可见性事件没再报一次 visible，
        // 时间轴就永久停在 0，幕布一直压在 curtainAlpha 上，画面全黑。
        if (pausedWallStart === null) pausedWallStart = wall;
        lastTimestamp = null;
        lastWallClock = null;
        requestFrame();
        return;
      }
      // 超过宽限期还有帧回调：真隐藏的页面 Chromium 会整个停掉 rAF，所以 hidden 是误报
      // （场景层折叠后 WebView 没切回 visible 就是这样）。按可见继续推进，让画面自己解冻。
    } else {
      hiddenSinceWall = null;
    }

    if (pausedWallStart !== null) {
      // 暂停期间的墙钟不计入幕布驻留，否则每次最小化回来都会被判成「已揭幕」。
      if (curtainWallStart !== null)
        curtainWallStart += wall - pausedWallStart;
      pausedWallStart = null;
    }

    const rawDelta = lastTimestamp === null ? 0 : Math.max(0, (timestamp - lastTimestamp) / 1000);
    let step = rawDelta > MAX_DELTA_SECONDS ? 0 : Math.min(rawDelta, MAX_DELTA_SECONDS);
    // 挂钟兜底：可见了却一秒多没推进，说明帧时间戳这条路靠不住（切回可见时它会倒退），
    // 用真实经过时间补一格，补的幅度仍然受 MAX_DELTA_SECONDS 约束。
    const wallDelta = lastWallClock === null ? 0 : Math.max(0, (wall - lastWallClock) / 1000);
    if (step <= 0 && wallDelta > STALL_WALL_CLOCK_SECONDS)
      step = Math.min(wallDelta, MAX_DELTA_SECONDS);
    lastTimestamp = timestamp;
    lastWallClock = wall;
    elapsed += step;
    // 供宿主诊断用：时间轴实际走到哪了。宿主看不到画布，只能靠这组数字区分
    // 「时间轴在推进、只是没显示出来」和「时间轴本身停住」。
    globalThis.__launcherThemeState = { elapsed, sceneElapsed, step };

    if (mode === 'launcher') {
      render();
      if (elapsed >= timeline.intro.durationSeconds) {
        elapsed = timeline.intro.durationSeconds;
        render();
        postCompleted();
        return;
      }
    } else {
      sceneElapsed += step;
      while (sceneElapsed >= timeline.sceneSeconds) {
        sceneElapsed -= timeline.sceneSeconds;
        sceneIndex = (sceneIndex + 1) % order.length;
      }
      render();
    }
    if (!firstFrame) {
      firstFrame = true;
      onFirstFrame();
    }
    requestFrame();
  }

  function requestFrame() {
    // 不用 document.hidden 挡排队：排队本身不需要页面可见，隐藏时 rAF 本来就不会回调；
    // 而页面明明可见、hidden 却卡住时，挡掉排队就等于永久停摆。
    if (!stopped && !failed && !completed && sceneImages.length && !frameHandle)
      frameHandle = requestAnimationFrame(tick);
  }

  function resetClock() {
    lastTimestamp = null;
    lastWallClock = null;
    requestFrame();
  }

  async function start() {
    try {
      if (!canvas || typeof canvas.getContext !== 'function') throw new Error('当前环境不支持 Canvas。');
      if (mode !== 'launcher' && mode !== 'game') throw new Error('mode 必须是 launcher 或 game。');
      if (edition !== 'v-new' && edition !== 'ol') throw new Error(`不支持的版本主题：${edition}`);
      themeBase = parseThemeBase(rawThemeBase);
      context = canvas.getContext('2d', { alpha: false });
      if (!context) throw new Error('当前环境不支持 Canvas 2D。');

      timeline = validateCommonTimeline(await fetchJson('media/timeline.json'));
      if (stopped) return;
      if (mode === 'game' && indicator) {
        void Promise.all([loadImage(timeline.hud.spinner), fetchJson(timeline.hud.spinnerTimeline)])
          .then(([image, cue]) => indicator.setMatrixCue(image, validateSpinner(cue)))
          .catch((error) => console.warn('Loading cue could not be loaded:', error));
      }
      order = timeline.orders[0].slice();
      sceneImages = await Promise.all(order.map((id) => loadImage(framePath(id))));
      if (mode === 'launcher' && edition === 'ol') {
        logoTimeline = validateLogo(await fetchJson(timeline.logo.timeline));
        logoImage = await loadImage(timeline.logo.image);
      }
      timeline.sceneSeconds = timeline.timing.nextFadeAtSeconds + timeline.timing.darkenSeconds;
      if (!stopped) requestFrame();
    } catch (error) {
      fail(error);
    }
  }

  void start();

  if (globalThis.document) {
    globalThis.document.addEventListener('visibilitychange', resetClock, { passive: true });
    globalThis.window?.addEventListener('blur', resetClock, { passive: true });
    globalThis.window?.addEventListener('focus', requestFrame, { passive: true });
  }

  return () => {
    if (stopped) return;
    stop();
  };
}