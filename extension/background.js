"use strict";
importScripts("bridge.js");
const bridge = UsugamiBridge;
const badges = {
  idle: ["", "#475569"], picking: ["…", "#4f46e5"], connecting: ["…", "#4f46e5"],
  ok: ["ON", "#087561"], error: ["!", "#9c5007"], busy: ["!", "#9c5007"],
  expired: ["!", "#9c5007"],
  badkey: ["KEY", "#b91c1c"], nokey: ["", "#475569"], storage: ["!", "#b91c1c"],
  blocked: ["!", "#9c5007"], removed: ["!", "#9c5007"]
};
let target = null, state = "idle", key = null, changing = false, releasing = Promise.resolve();
let lastError = "";
const ready = bridge.loadKey().then(value => { key = value; }).catch(() => { lastError = "storage"; });
const popupUrl = chrome.runtime.getURL("options.html");

function report(next) {
  state = next;
  const [text, color] = badges[next];
  void chrome.action.setBadgeText({ text }).catch(() => {});
  void chrome.action.setBadgeBackgroundColor({ color }).catch(() => {});
}
function status() {
  return { state: lastError || (state === "idle" && !key ? "nokey" : state), paired: !!key, active: !!target, pick: !!target?.pick };
}
function sendTab(t, message) {
  return chrome.tabs.sendMessage(t.tab, { ...message, page: t.page }, { documentId: t.documentId });
}
async function stop(reason = "idle", release = true) {
  const t = target;
  target = null;
  report(reason);
  if (!t) return releasing;
  t.controller.abort();
  clearTimeout(t.watchdog);
  if (t.documentId) void sendTab(t, { type: "usugami-stop" }).catch(() => {});
  if (release && t.channel) {
    // A quick restart on another page must wait for the previous signed stop to arrive.
    releasing = t.channel.send("stop", {}, new AbortController().signal).catch(() => {});
    await releasing;
  }
}
function armWatchdog(t) {
  clearTimeout(t.watchdog);
  t.watchdog = setTimeout(() => { if (target === t) void stop("idle"); }, 5500);
}
function fail(t, error) {
  if (target !== t) return;
  const reason = ["busy", "badkey", "nokey", "blocked", "removed", "storage", "expired"].includes(error.message)
    ? error.message : t.first ? "error" : "expired";
  void stop(reason, reason === "removed");
}
async function start(pick, replacement) {
  await stop();
  if (!replacement && !key) { report("nokey"); return; }
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab || !Number.isInteger(tab.id) || !/^https?:\/\//i.test(tab.url || "") || tab.incognito) { report("blocked"); return; }
  const t = {
    tab: tab.id, window: tab.windowId, page: bridge.random(), pick, controller: new AbortController(),
    pending: null, sending: false, first: true, wheelStarted: false
  };
  target = t; report("connecting");
  try {
    // Confirm that the paired app is listening before touching the page.
    const credential = replacement ? await bridge.pair(replacement, t.controller.signal) : key;
    if (target !== t) return;
    t.channel = await bridge.connect(credential, t.controller.signal);
    if (target !== t) return;
    if (replacement) {
      try { await bridge.saveKey(credential); }
      catch (_) { throw new Error("storage"); }
      key = credential;
    }
    if (target !== t) return;
    try {
      const active = await chrome.tabs.get(t.tab);
      if (target !== t || !active.active || active.incognito || active.windowId !== t.window || active.url !== tab.url) throw new Error("blocked");
      const results = await chrome.scripting.executeScript({ target: { tabId: t.tab, frameIds: [0] }, files: ["content.js"], world: "ISOLATED" });
      const top = results.find(r => r.frameId === 0);
      if (!top?.result || !top.documentId || target !== t) throw new Error("blocked");
      t.documentId = top.documentId;
      armWatchdog(t);
      if (pick) report("picking");
      const ack = await sendTab(t, { type: "usugami-begin", pick });
      if (!ack?.started) throw new Error("blocked");
    } catch (_) { throw new Error("blocked"); }
  } catch (error) { fail(t, error); }
}
const valid = m => ["reset", "scroll"].includes(m.kind) &&
  [m.x, m.y].every(n => Number.isFinite(n) && Math.abs(n) < 1e8) &&
  Number.isFinite(m.ratio) && m.ratio >= 0.1 && m.ratio <= 10;

async function wheel(t) {
  try {
    while (target === t) {
      const { dx, dy } = await t.channel.send("wheel", {});
      if (target !== t) return;
      if (!dx && !dy) continue;
      const tab = await chrome.tabs.get(t.tab);
      const browser = await chrome.windows.get(t.window);
      if (target !== t || !tab.active || tab.windowId !== t.window || !browser.focused) continue;
      const reply = await sendTab(t, { type: "usugami-wheel", dx, dy });
      if (!reply?.scrolled && t === target) throw new Error("removed");
    }
  } catch (error) { fail(t, error); }
}
async function deliver(t) {
  if (t.sending) return;
  t.sending = true;
  try {
    while (target === t && t.pending) {
      const data = t.pending;
      t.pending = null;
      // After spending time in the box chooser the original five-second challenge may have expired.
      if (t.first && t.pick) t.channel = await bridge.connect(key, t.controller.signal);
      if (target !== t) return;
      if (t.first) data.kind = "reset";
      await t.channel.send("scroll", data);
      if (target !== t) return;
      t.first = false;
      if (state !== "ok") report("ok");
      if (!t.wheelStarted) { t.wheelStarted = true; void wheel(t); }
    }
  } catch (error) { fail(t, error); }
  finally { t.sending = false; }
}
async function control(message) {
  await ready;
  if (message.type === "usugami-status") return status();
  if (changing) return status();
  changing = true;
  try {
    if (message.type === "usugami-stop") await stop();
    else if (message.type === "usugami-forget") {
      await stop();
      key = null;
      await bridge.forget(); await chrome.storage.local.remove("connectionKey");
      lastError = ""; report("nokey");
    } else if (message.type === "usugami-start") {
      if (message.key !== undefined && !bridge.validKey(message.key)) return { ...status(), invalid: true };
      const candidate = message.key === undefined ? null : await bridge.importKey(message.key);
      lastError = "";
      await start(message.pick === true, candidate);
    }
    return status();
  } catch (_) { lastError = "storage"; await stop("storage"); return status(); }
  finally { changing = false; }
}
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (!message || sender.id !== chrome.runtime.id) return;
  if (!sender.tab && sender.url === popupUrl) {
    void control(message).then(respond).catch(() => respond({ state: "error" }));
    return true;
  }
  const t = target;
  if (!t || !t.documentId || !sender.tab || sender.frameId !== 0 || sender.tab.id !== t.tab || sender.documentId !== t.documentId ||
      sender.tab.windowId !== t.window || sender.tab.incognito || message.page !== t.page) {
    if (sender.tab) respond({ stop: true });
    return;
  }
  if (message.type === "usugami-end" || !sender.tab.active) {
    void stop(message.reason === "removed" ? "removed" : "idle");
    respond({ stop: true }); return;
  }
  if (message.type === "usugami-picking" && t.pick && t.first) { armWatchdog(t); respond({}); return; }
  if (message.type !== "usugami-scroll" || !valid(message)) return;
  armWatchdog(t);
  t.pending = {
    kind: t.pending?.kind === "reset" ? "reset" : message.kind,
    page: t.page, x: message.x, y: message.y, ratio: message.ratio
  };
  void deliver(t);
  respond({});
});
chrome.tabs.onActivated.addListener(info => {
  if (target && info.windowId === target.window && info.tabId !== target.tab) void stop();
});
chrome.tabs.onRemoved.addListener(id => { if (target?.tab === id) void stop(); });
chrome.tabs.onUpdated.addListener((id, change) => {
  if (target?.tab === id && (change.status === "loading" || change.discarded || change.url)) void stop();
});
chrome.tabs.onDetached.addListener(id => { if (target?.tab === id) void stop(); });
chrome.windows.onFocusChanged.addListener(id => {
  if (target && id !== chrome.windows.WINDOW_ID_NONE && id !== target.window) void stop();
});
report("idle");
