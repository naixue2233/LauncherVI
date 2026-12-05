const ASSET_ORIGIN = "https://theme-assets.local";
const MAX_CUE_BYTES = 64 * 1024;

function cueUrl(path, extension) {
  if (typeof path !== "string" || !path.startsWith("media/") || !path.endsWith(extension) ||
      !/^[a-z0-9._/-]+$/i.test(path) || path.split("/").some((part) => !part || part === "." || part === "..")) {
    throw new Error(`Invalid loading-cue path: ${path}`);
  }
  return `${ASSET_ORIGIN}/${path}`;
}

function readImage(path, extension) {
  return new Promise((resolve, reject) => {
    const image = new Image();
    image.alt = "";
    image.decoding = "async";
    image.onload = () => resolve(image);
    image.onerror = () => reject(new Error(`Could not load loading cue: ${path}`));
    image.src = cueUrl(path, extension);
  });
}

function formatCaption({ layout, information, percentage, entering }) {
  const info = typeof information === "string" ? information.trim() : "";
  const percent = Number.isFinite(percentage) && percentage >= 0 && percentage <= 100
    ? `${Math.round(percentage)}%` : "";
  switch (layout) {
    case "Iv":
      return `${percent ? `${percent} ` : ""}${typeof entering === "string" ? entering : ""} - ${info}`;
    case "V":
      return percent ? `${info} ${percent}...` : `${info}…`;
    default:
      return percent ? `${percent} ${info}` : info;
  }
}

// A status line carries its own progress counters — "(已完成 20000)",
// "(2 MB / 14 MB)", "· 约 3 分钟" — so the raw text changes on every tick while
// the phase stays the same. Compare only the words that name the phase:
// the trailing ETA, bracketed payloads, digits, punctuation and spacing are all
// dropped. The bracketed slot is the progress payload by convention, so the
// count format ("(已完成 20000)") and the pair format ("(20000 / 21000)") of the
// same phase fold together too.
function captionPhase(message) {
  let skeleton = String(message).split(" · ")[0];
  for (let pass = 0; pass < 3; pass++) {
    const stripped = skeleton.replace(/\([^()]*\)|\[[^\[\]]*\]|（[^（）]*）|［[^［］]*］|【[^【】]*】/g, "");
    if (stripped === skeleton) break;
    skeleton = stripped;
  }
  return skeleton.replace(/[^\p{L}\p{M}]+/gu, "").toLowerCase();
}

function sampleMatrix(frames, position) {
  const floor = Math.floor(position);
  const a = frames[floor % frames.length];
  const b = frames[(floor + 1) % frames.length];
  return a.map((value, index) => value + (b[index] - value) * (position - floor));
}

export function createLoadingIndicator(variant, themeBase) {
  if (themeBase !== `${ASSET_ORIGIN}/`) return null;
  const root = document.getElementById("loading-indicator");
  const caption = document.getElementById("loading-caption");
  const spinner = document.getElementById("loading-spinner");
  root.dataset.variant = variant;

  let stopped = false;
  let visible = false;
  let suspended = document.hidden;
  let frame = 0;
  // 转圈自己画了多少帧。宿主把它和画布的帧数分开看，才能分辨「整个画面没在动」
  // 和「画布在动、只有转圈停住」这两种完全不同的故障。
  let cueFrames = 0;
  let lastTime = null;
  let elapsed = 0;
  let captionPhaseName = null;
  let drawCue;

  function updateFrame(now) {
    frame = 0;
    if (suspended || stopped || !visible || !drawCue) return;    if (lastTime !== null) {
      const delta = now - lastTime;
      if (delta > 0 && delta <= 250) elapsed += delta / 1000;
    }
    lastTime = now;
    cueFrames += 1;
    drawCue(elapsed);
    schedule();
  }

  function schedule() {
    if (!frame && !stopped && !suspended && visible && drawCue) frame = requestAnimationFrame(updateFrame);
  }

  function setCue(children, draw) {
    if (stopped) return;
    spinner.replaceChildren(...children);
    spinner.classList.add("has-cue");
    drawCue = draw;
    schedule();
  }

  function reportCueFailure(error) {
    if (!stopped) console.warn("Theme loading cue could not be loaded:", error);
  }

  async function loadViCue() {
    const response = await fetch(cueUrl("media/cue.json", ".json"), { credentials: "omit", redirect: "error" });
    if (!response.ok) throw new Error(`Missing VI cue timeline (${response.status})`);
    const text = await response.text();
    if (text.length > MAX_CUE_BYTES) throw new Error("VI cue timeline is too large.");
    const data = JSON.parse(text);
    const validVector = (vector, length) => Array.isArray(vector) && vector.length === length && vector.every(Number.isFinite);
    if (data.texture?.url !== "cue.png" || !validVector(data.texture.drawRect, 4) ||
        data.texture.drawRect.some((value) => Math.abs(value) > 128) ||
        !Number.isFinite(data.fps) || data.fps <= 0 || data.fps > 240 ||
        !Array.isArray(data.frames) || data.frames.length < 1 || data.frames.length > 240 ||
        data.frameCount !== data.frames.length || data.frames.some((vector) => !validVector(vector, 6))) {
      throw new Error("VI cue timeline is invalid.");
    }
    const image = await readImage("media/cue.png", ".png");
    if (stopped) return;
    const canvas = document.createElement("canvas");
    const context = canvas.getContext("2d");
    if (!context) return;
    setCue([canvas], (time) => {
      const pixels = Math.max(1, Math.round(canvas.clientWidth * Math.min(window.devicePixelRatio || 1, 2)));
      if (canvas.width !== pixels || canvas.height !== pixels) canvas.width = canvas.height = pixels;
      context.resetTransform();
      context.clearRect(0, 0, pixels, pixels);
      const scale = pixels / 64;
      context.setTransform(scale, 0, 0, scale, 57 * scale, 57 * scale);
      context.transform(...sampleMatrix(data.frames, time * data.fps));
      context.imageSmoothingEnabled = data.texture.smooth === true;
      context.drawImage(image, ...data.texture.drawRect);
    });
  }

  if (variant === "iv") {
    void readImage("media/textures/cd_spinner.webp", ".webp").then((image) => setCue([image])).catch(reportCueFailure);
  } else if (variant === "vi") {
    void loadViCue().catch(reportCueFailure);
  }

  return {
    show() {
      if (stopped) return;
      visible = true;
      root.hidden = false;
      schedule();
    },
    setStatus(data) {
      if (stopped) return;
      const message = formatCaption(data);
      if (caption.textContent !== message) {
        caption.textContent = message;
        // Refresh a changed status in place. A progress update must not reset
        // the indicator's cue, the scene clock, or media playback — nor the
        // caption's sweep, which would look like a stutter whenever a counter
        // ticks. Only a real phase change rewinds the sweep.
        const phase = captionPhase(message);
        const phaseChanged = phase !== captionPhaseName;
        captionPhaseName = phase;
        if (phaseChanged && variant === "iv" && visible && !suspended) {
          for (const animation of caption.getAnimations()) {
            if (animation.animationName === "caption-sweep") animation.currentTime = 0;
          }
        }
      }
      if (Number.isFinite(data.scale)) {
        const scale = Math.min(1.4, Math.max(0.75, data.scale));
        root.style.setProperty("--loading-scale", String(scale));
      }
    },
    setSavingsCue(images, animation, opacity) {
      if (stopped) return;
      if (Number.isFinite(opacity) && opacity >= 0 && opacity <= 1)
        root.style.setProperty("--hud-black-alpha", String(opacity));
      if (Number.isFinite(animation?.frames) && animation.frames > 0 &&
          Number.isFinite(animation.fps) && animation.fps > 0)
        spinner.style.setProperty("--spin-duration", `${Math.min(10, Math.max(.1, animation.frames / animation.fps))}s`);
      setCue(images);
    },
    setMatrixCue(image, timeline) {
      setCue([image], (time) => {
        spinner.style.transform = `matrix(${sampleMatrix(timeline.matrices, time * timeline.fps).join(",")},0,0)`;
      });
    },
    setSuspended(value) {
      suspended = value;
      root.dataset.suspended = String(value);
      lastTime = null;
      if (value && frame) {
        cancelAnimationFrame(frame);
        frame = 0;
      }
      schedule();
    },
    stop() {
      stopped = true;
      if (frame) cancelAnimationFrame(frame);
      frame = 0;
      root.dataset.suspended = "true";
    },
    // 只给心跳用的自述状态；不参与任何渲染决策。
    debugState() {
      return { cueFrames, suspended, visible, hasCue: Boolean(drawCue), pending: Boolean(frame) };
    },
  };
}
