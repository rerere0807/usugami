(() => {
  "use strict";
  // Invoked once for the document chosen in the popup, in Chrome's isolated world.
  if (!/^https?:$/.test(location.protocol) || window !== window.top || document.contentType === "application/pdf") return false;
  const slot = "__usugamiPageControllerV2";
  if (globalThis[slot]) globalThis[slot]();
  const life = new AbortController();
  let target = window, page = "", scheduled = 0, timer = 0, reset = true, lastGeometry = "";
  let picker = null, outline = null, tip = null, candidate = null, targetEvents = null;
  const alive = () => !life.signal.aborted && chrome.runtime?.id;
  const listen = (node, name, fn, options = {}) => node.addEventListener(name, fn, { ...options, signal: life.signal });
  function send(message) {
    if (!alive()) { dispose(); return; }
    try {
      chrome.runtime.sendMessage({ ...message, page }).then(reply => {
        if (reply?.stop) dispose();
      }).catch(() => { if (!chrome.runtime?.id) dispose(); });
    } catch (_) { dispose(); }
  }
  function cancelPicker() {
    picker?.abort(); picker = null;
    outline?.remove(); tip?.remove();
    candidate = outline = tip = null;
  }
  function dispose() {
    cancelPicker(); targetEvents?.abort();
    life.abort();
    clearInterval(timer); cancelAnimationFrame(scheduled);
    chrome.runtime.onMessage.removeListener(handle);
    if (globalThis[slot] === dispose) delete globalThis[slot];
  }
  function end(reason) {
    send({ type: "usugami-end", reason });
    dispose();
  }
  function publish() {
    scheduled = 0;
    if (!alive()) { dispose(); return; }
    if (!page || picker || document.visibilityState !== "visible") return;
    if (target !== window && !target.isConnected) { end("removed"); return; }
    const ratio = window.devicePixelRatio;
    const geometry = [window.screenX, window.screenY, window.innerWidth, window.innerHeight, ratio].join(":");
    if (geometry !== lastGeometry) reset = true;
    lastGeometry = geometry;
    // Include the frame's offset in case the outer document moves as well.
    const rect = target === window ? null : target.getBoundingClientRect();
    const x = rect ? target.scrollLeft - rect.left : window.scrollX;
    const y = rect ? target.scrollTop - rect.top : window.scrollY;
    send({ type: "usugami-scroll", kind: reset ? "reset" : "scroll", x, y, ratio });
    reset = false;
  }
  function schedule() {
    if (!scheduled && page && !picker && document.visibilityState === "visible") scheduled = requestAnimationFrame(publish);
  }
  function useTarget(node) {
    cancelPicker();
    targetEvents?.abort(); targetEvents = new AbortController();
    target = node;
    if (node !== window) target.addEventListener("scroll", schedule, { passive: true, signal: targetEvents.signal });
    reset = true; schedule();
  }
  function findBox(event) {
    for (const element of event.composedPath()) {
      if (!(element instanceof HTMLElement) || element === document.documentElement || element === document.body) continue;
      const style = getComputedStyle(element);
      if ((element.scrollHeight > element.clientHeight + 1 && /^(auto|scroll|overlay)$/.test(style.overflowY)) ||
          (element.scrollWidth > element.clientWidth + 1 && /^(auto|scroll|overlay)$/.test(style.overflowX))) return element;
    }
    return null;
  }
  function startPicker() {
    picker = new AbortController();
    const options = { capture: true, signal: picker.signal };
    const decoration = css => {
      const item = document.createElement("div");
      item.setAttribute("aria-hidden", "true");
      item.style.cssText = "all:initial;position:fixed;z-index:2147483647;pointer-events:none;box-sizing:border-box;" + css;
      document.documentElement.append(item);
      return item;
    };
    outline = decoration("display:none;border:3px solid #2563eb;border-radius:6px;background:#2563eb10;");
    tip = decoration("left:50%;top:18px;transform:translateX(-50%);padding:10px 16px;background:#13243a;color:#fff;border-radius:10px;font:600 14px/1.6 system-ui;box-shadow:0 4px 18px #0003;");
    tip.textContent = "追従させるスクロール枠をクリック　Esc で中止";
    window.addEventListener("pointermove", event => {
      candidate = findBox(event);
      if (!candidate) { outline.style.display = "none"; return; }
      const r = candidate.getBoundingClientRect();
      Object.assign(outline.style, { display: "block", left: r.x + "px", top: r.y + "px", width: r.width + "px", height: r.height + "px" });
    }, options);
    function block(event) { event.preventDefault(); event.stopImmediatePropagation(); }
    for (const type of ["pointerdown", "pointerup", "mousedown", "mouseup"]) window.addEventListener(type, block, options);
    window.addEventListener("click", event => {
      block(event);
      if (!event.isTrusted) return;
      const box = findBox(event);
      if (!box) { tip.textContent = "青い枠の中をクリックしてください　Esc で中止"; return; }
      useTarget(box);
    }, options);
    window.addEventListener("keydown", event => {
      if (event.key === "Escape") { block(event); end("idle"); }
    }, options);
    // Do not leave interception active if the worker disappears while the chooser is open.
    const timeout = setTimeout(() => end("idle"), 30000);
    picker.signal.addEventListener("abort", () => clearTimeout(timeout), { once: true });
  }
  function handle(message, sender, reply) {
    if (sender.id !== chrome.runtime.id || sender.tab || !message) return;
    if (message.type === "usugami-begin" && !page && typeof message.page === "string" && /^[a-f0-9]{32}$/.test(message.page)) {
      page = message.page;
      if (message.pick) startPicker(); else useTarget(window);
      timer = setInterval(() => {
        if (!alive()) { dispose(); return; }
        if (picker) send({ type: "usugami-picking" });
        else schedule();
      }, 1000);
      reply({ started: true });
      return;
    }
    if (!page || message.page !== page) return;
    if (message.type === "usugami-stop") { dispose(); reply({ stopped: true }); return; }
    if (message.type !== "usugami-wheel" || picker || document.visibilityState !== "visible") return;
    if (![message.dx, message.dy].every(n => Number.isInteger(n) && Math.abs(n) <= 2400)) return;
    if (target !== window && !target.isConnected) { end("removed"); return; }
    target.scrollBy({ left: message.dx / window.devicePixelRatio, top: message.dy / window.devicePixelRatio, behavior: "instant" });
    schedule(); reply({ scrolled: true });
  }
  globalThis[slot] = dispose;
  chrome.runtime.onMessage.addListener(handle);
  listen(window, "scroll", schedule, { passive: true });
  listen(window, "resize", () => { reset = true; schedule(); }, { passive: true });
  listen(window, "pagehide", () => end("idle"), { once: true });
  listen(document, "visibilitychange", () => {
    if (document.visibilityState !== "visible") end("idle");
  });
  const startupTimeout = setTimeout(() => { if (!page) dispose(); }, 5000);
  life.signal.addEventListener("abort", () => clearTimeout(startupTimeout), { once: true });
  return true;
})();
