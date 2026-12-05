import { createLoadingIndicator } from "./loading-indicator.js";

const params = new URLSearchParams(location.search);
const themeBase = params.get("themeBase");
const mode = params.get("mode");
const variant = params.get("variant");
const language = params.get("lang");
const canvas = document.getElementById("scene");
const bridge = window.chrome?.webview;
const post = (type, details = {}) => bridge?.postMessage({
  source: "launcher-theme-player", schemaVersion: 1, type, mode, ...details,
});
const errorMessage = (error) => error instanceof Error ? error.message : String(error);

// 显示器可以是 165Hz，主题场景不需要那么高的帧率：统一压到约 60fps。
// 每帧都要重画整块画布、并且让 DWM 合成一次，165fps→60fps 把这块开销降到三分之一左右；
// 60Hz 的机器上这里是等价空操作（本来就是 60）。
// 注意：这是全局替换 requestAnimationFrame，所以「跳过的那一帧」必须由自己重新排一次队，
// 否则渲染器那句 `rafId = requestAnimationFrame(onFrame)` 之后就没有下一帧了（画面直接停住）。
const themeFrameInterval = 1000 / 60;
const nativeRequestFrame = window.requestAnimationFrame.bind(window);
const nativeCancelFrame = window.cancelAnimationFrame.bind(window);
const frameWaiters = new Map();
let nextFrameId = 1;
let lastThemeFrame = 0;
// 节流层真正放行、交给渲染器的帧回调次数。宿主（C#）拿它判断「画面还在不在推进」：
// 计数不涨就说明时间轴停摆了，无论页面自报 visible 还是 hidden。
let drawnFrames = 0;

// 一格里的所有 waiter 一起放行。
// 这里以前只放行「第一个到期的」，而 frameWaiters 是全局的：页面里同时有两个 rAF 消费者时
// （loading 场景的渲染器 + 加载转圈自己的动画循环），每帧都是同一个先注册的 waiter 抢到格子，
// 另一个被无限重新排队 —— 结果就是转圈在动、画布停在第一帧，时间轴永远 0s。
// 现在按「格子」放行：这一格到期就把排队的全部跑掉，帧率上限还是 60fps，不会多画。
function flushWaiters(timestamp) {
  if (frameWaiters.size === 0) return;
  const due = [...frameWaiters.values()];
  frameWaiters.clear();
  for (const waiter of due) {
    drawnFrames += 1;
    try {
      waiter.callback(timestamp);
    } catch (error) {
      // 一个回调炸了不该带走同格的其他回调；照旧让它作为未捕获错误冒出去，
      // main.js 的 window.onerror 会把消息转给宿主。
      setTimeout(() => { throw error; }, 0);
    }
  }
}

function scheduleFrame(id) {
  const waiter = frameWaiters.get(id);
  if (!waiter) return;
  waiter.handle = nativeRequestFrame((timestamp) => {
    if (!frameWaiters.has(id)) return;
    if (timestamp - lastThemeFrame >= themeFrameInterval - 1) {
      lastThemeFrame = timestamp;
      flushWaiters(timestamp);
      return;
    }
    // 还没到下一格，再等一帧；不自己开定时器，免得和 vsync 抢节奏。
    scheduleFrame(id);
  });
}

window.requestAnimationFrame = (callback) => {
  const id = nextFrameId++;
  frameWaiters.set(id, { callback, handle: 0 });
  scheduleFrame(id);
  return id;
};

window.cancelAnimationFrame = (id) => {
  const waiter = frameWaiters.get(id);
  if (!waiter) return;
  frameWaiters.delete(id);
  if (waiter.handle) nativeCancelFrame(waiter.handle);
};

if (["en", "ja", "zh-CN", "zh-Hant"].includes(language)) document.documentElement.lang = language;
const indicator = mode === "game" ? createLoadingIndicator(variant, themeBase) : null;
let rendererStop;
let stopped = false;
let firstFrame = false;
let heartbeatTimer = 0;

function onFirstFrame() {
  if (firstFrame || stopped) return;
  firstFrame = true;
  indicator?.show();
  post("firstFrame");
}

function onVisibilityChanged() {
  indicator?.setSuspended(document.hidden);
  post("visibility", { hidden: document.hidden });
}

function onHostMessage(event) {
  if (event.data?.type === "loadingStatus") indicator?.setStatus(event.data);
  if (event.data?.type === "nudge") nudgePlayback();
}

// 宿主侧的「自愈」：C# 发现帧计数一段时间不涨（画面停摆）会敲这里。
// 只做两件事：把节流层的基准清零让下一帧立刻放行，再触发一次 visibilitychange
// 让渲染器重置时间戳基准并重新排队。不新增任何 rAF 节流 / 取消逻辑。
function nudgePlayback() {
  lastThemeFrame = 0;
  document.dispatchEvent(new Event("visibilitychange"));
}

// 心跳：用 setInterval 而不是 rAF —— 页面被判定隐藏、rAF 停掉时它照样发得出去，
// 宿主才能区分「真的最小化了」和「可见却卡住了」。500ms 一跳，成本可以忽略。
function startHeartbeat() {
  return window.setInterval(() => {
    if (stopped) return;
    const state = indicator?.debugState?.();
    const timeline = globalThis.__launcherThemeState;
    post("heartbeat", {
      frames: drawnFrames,
      hidden: Boolean(document.hidden),
      cueFrames: state?.cueFrames ?? -1,
      cueSuspended: state?.suspended ?? false,
      cueHasCue: state?.hasCue ?? false,
      elapsed: Number.isFinite(timeline?.elapsed) ? Math.round(timeline.elapsed * 100) / 100 : -1,
      sceneElapsed: Number.isFinite(timeline?.sceneElapsed) ? Math.round(timeline.sceneElapsed * 100) / 100 : -1,
    });
  }, 500);
}

function stop() {
  if (stopped) return;
  stopped = true;
  if (heartbeatTimer) window.clearInterval(heartbeatTimer);
  heartbeatTimer = 0;
  rendererStop?.();
  bridge?.removeEventListener("message", onHostMessage);
  document.removeEventListener("visibilitychange", onVisibilityChanged);
  indicator?.stop();
}

window.stopThemePlayback = stop;
window.addEventListener("pagehide", stop, { once: true });
window.addEventListener("error", (event) => {
  if (!stopped && event instanceof ErrorEvent) post("error", { message: event.message });
});
window.addEventListener("unhandledrejection", (event) => {
  if (!stopped) post("error", { message: errorMessage(event.reason) });
});
bridge?.addEventListener("message", onHostMessage);
document.addEventListener("visibilitychange", onVisibilityChanged);
onVisibilityChanged();
heartbeatTimer = startHeartbeat();

try {
  // A bad renderer must not take down the unrelated editions' module graphs.
  switch (variant) {
    case "iv": {
      const { startIvThemePlayback } = await import("./iv-renderer.js");
      if (!stopped) rendererStop = startIvThemePlayback(canvas, themeBase, mode, onFirstFrame);
      break;
    }
    case "v":
    case "v-legacy": {
      const { startVThemePlayback } = await import("./v-renderer.js");
      if (!stopped) rendererStop = startVThemePlayback(canvas, themeBase, mode, onFirstFrame, indicator);
      break;
    }
    case "v-new":
    case "ol": {
      const { startEditionThemePlayback } = await import("./edition-renderers.js");
      if (!stopped) rendererStop = startEditionThemePlayback(canvas, themeBase, mode, variant, onFirstFrame, indicator);
      break;
    }
    case "vi": {
      const { startViThemePlayback } = await import("./vi-renderer.js");
      if (!stopped) rendererStop = startViThemePlayback(canvas, themeBase, mode, onFirstFrame);
      break;
    }
    default:
      throw new Error(`Unsupported theme variant: ${variant}`);
  }
} catch (error) {
  if (!stopped) post("error", { message: errorMessage(error) });
  stop();
}
