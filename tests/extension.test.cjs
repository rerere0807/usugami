// Run with Node 22+. The live browser + WPF test is in tests/browser.test.cjs.
const { readFileSync } = require("node:fs");
const { webcrypto, createHmac } = require("node:crypto");
const vm = require("node:vm");
const assert = require("node:assert/strict");
const path = require("node:path");
const root = path.join(__dirname, "..", "extension");
const source = file => readFileSync(path.join(root, file), "utf8");
const tick = () => new Promise(resolve => setImmediate(resolve));
const wait = async fn => {
  for (let i = 0; i < 100; i++) { if (fn()) return; await tick(); }
  assert.fail("Expected asynchronous event");
};
const id = "a".repeat(32), page = "1".repeat(32);

function manifestCheck() {
  const manifest = JSON.parse(source("manifest.json"));
  assert.deepEqual(manifest.permissions.sort(), ["activeTab", "scripting", "storage"]);
  assert.deepEqual(manifest.host_permissions, ["http://127.0.0.1/*"]);
  assert.equal(manifest.content_scripts, undefined);
  assert.equal(manifest.web_accessible_resources, undefined);
  assert.equal(manifest.optional_permissions, undefined);
  assert.equal(manifest.incognito, "not_allowed");
  assert.equal(manifest.update_url, undefined);
  assert.match(manifest.content_security_policy.extension_pages, /default-src 'none'; script-src 'self';/);
  assert.doesNotMatch(manifest.content_security_policy.extension_pages, /unsafe-eval|unsafe-inline|https?:\/\/(?!127\.0\.0\.1:47831;)/);
  assert.equal(manifest.externally_connectable, undefined);
  assert.match(manifest.content_security_policy.extension_pages, /connect-src http:\/\/127\.0\.0\.1:47831;/);
  for (const script of ["background.js", "options.js", "content.js", "bridge.js"]) new vm.Script(source(script));
}

async function checkPage() {
  const frames = new Map(), interval = new Set(), tasks = new Set(), sent = [];
  let nextFrame = 0, handler;
  const window = Object.assign(new EventTarget(), { scrollX: 0, scrollY: 300, devicePixelRatio: 1.25,
    innerWidth: 1100, innerHeight: 680, screenX: 0, screenY: 40,
    scrollBy({ left, top }) { this.scrollX += left; this.scrollY += top; }
  });
  window.top = window;
  const document = Object.assign(new EventTarget(), { visibilityState: "visible" });
  const runtime = { id, sendMessage: async message => { sent.push(message); return {}; },
    onMessage: { addListener(fn) { handler = fn; }, removeListener(fn) { if (handler === fn) handler = undefined; } } };
  const context = vm.createContext({ window, document, location: { protocol: "http:" }, AbortController,
    chrome: { runtime }, setInterval(fn) { interval.add(fn); return fn; }, clearInterval(fn) { interval.delete(fn); },
    setTimeout(fn) { tasks.add(fn); return fn; }, clearTimeout(fn) { tasks.delete(fn); },
    requestAnimationFrame(fn) { frames.set(++nextFrame, fn); return nextFrame; }, cancelAnimationFrame(n) { frames.delete(n); } });
  const flush = () => { for (const [n, fn] of frames) { frames.delete(n); fn(); } };
  const send = message => { let answer; handler({ ...message, page }, { id }, r => { answer = r; }); return answer; };
  assert.equal(vm.runInContext(source("content.js"), context), true);
  flush(); assert.equal(sent.length, 0, "no data before activation");
  assert.equal(send({ type: "usugami-begin" }).started, true);
  flush(); assert.equal(sent[0].kind, "reset"); assert.equal(sent[0].y, 300);
  window.scrollY = 501.5;
  window.dispatchEvent(new Event("scroll")); window.dispatchEvent(new Event("scroll"));
  assert.equal(frames.size, 1); flush();
  assert.equal(sent.at(-1).kind, "scroll"); assert.equal(sent.at(-1).y, 501.5);
  send({ type: "usugami-wheel", dx: 125, dy: -125 }); flush();
  assert.equal(window.scrollX, 100); assert.equal(window.scrollY, 401.5);
  send({ type: "usugami-wheel", dx: 2401, dy: -125 }); flush(); assert.equal(window.scrollX, 100);
  window.devicePixelRatio = 2; interval.forEach(fn => fn()); flush(); assert.equal(sent.at(-1).kind, "reset");
  vm.runInContext(source("content.js"), context); send({ type: "usugami-begin" }); flush();
  assert.equal(interval.size, 1, "reinjection does not accumulate listeners");
  document.visibilityState = "hidden"; document.dispatchEvent(new Event("visibilitychange"));
  assert.equal(sent.at(-1).type, "usugami-end");
  assert.equal(interval.size, 0); assert.equal(tasks.size, 0); assert.equal(handler, undefined);
  const before = sent.length; window.dispatchEvent(new Event("scroll")); flush(); assert.equal(sent.length, before);
}

async function checkClient() {
  const seen = [];
  const context = vm.createContext({
    TextEncoder, crypto: webcrypto, AbortController, setTimeout, clearTimeout, chrome: { runtime: { id } },
    fetch: async (url, options) => {
      seen.push({ url, options });
      return { status: 204, headers: { get: name => name.endsWith("Result") ? page : "c".repeat(64) } };
    }
  });
  vm.runInContext(source("bridge.js"), context);
  const api = vm.runInContext("UsugamiBridge", context);
  const pairing = "d".repeat(32);
  const key = await api.importKey(pairing);
  assert.equal(key.extractable, false);
  await assert.rejects(api.connect({ id, key }, new AbortController().signal), /badkey/);
  assert.equal(seen.length, 1, "no scroll sent to unverified listener");
  assert.equal(seen[0].url, "http://127.0.0.1:47831/v2/hello");
  assert.equal(seen[0].options.redirect, "error"); assert.equal(seen[0].options.credentials, "omit");
  assert.equal(JSON.stringify(seen).includes(pairing), false);
  assert.equal(seen[0].options.referrerPolicy, "no-referrer");
  assert.equal(seen[0].options.cache, "no-store");
  assert.equal(api.validKey(pairing + "\n"), false);
  await assert.rejects(api.pair(key, new AbortController().signal), /badkey/);
  assert.equal(seen.length, 2);
  assert.equal(seen[1].url, "http://127.0.0.1:47831/v2/pair");
  assert.equal(seen[1].options.body.length, 376);
  assert.equal(JSON.stringify(seen).includes(pairing), false, "registration code is never transmitted");
  const sign = text => createHmac("sha256", pairing).update("usugami/2\n" + text).digest("hex");
  let count = 0;
  context.fetch = async (url, options) => {
    const route = url.split("/").at(-1), body = options.body;
    const sequence = options.headers["X-Usugami-Sequence"];
    const result = route === "hello" ? page : route === "wheel" ? "120,30" : "ok";
    const signed = [route, page, sequence, body].join("\n");
    const proof = route === "hello" ? sign("hello\n" + body + "\n" + page) : sign("response\n" + signed + "\n" + result);
    if (route !== "hello") assert.equal(options.headers["X-Usugami-Proof"], sign("request\n" + signed));
    ++count;
    const wire = count === 2 ? "119,30" : result;
    return { status: 204, headers: { get: name => name.endsWith("Result") ? wire : proof } };
  };
  const ctl = new AbortController();
  const channel = await api.connect({ id, key }, ctl.signal);
  await assert.rejects(channel.send("wheel", {}), /badkey/, "tampered wheel response");
  assert.equal((await channel.send("wheel", {})).dy, 30);
  await assert.rejects(channel.send("other", {}), /invalid/);
  ctl.abort();
  await assert.rejects(channel.send("wheel", {}), /stopped/);
  assert.equal(count, 3, "no requests for invalid or aborted commands");
}

async function checkWorker() {
  const event = () => ({ addListener(fn) { this.fire = fn; } });
  const events = { onActivated: event(), onRemoved: event(), onUpdated: event(), onDetached: event() };
  const onMessage = event(), onFocusChanged = event(), calls = [], scripts = [], badges = [], delivers = [];
  const tab = { id: 5, windowId: 10, active: true, url: "https://example.test/hidden-title" };
  let connected = false, hold, activate, key = false;
  const popup = { id, url: "chrome-extension://" + id + "/options.html" };
  const sender = { id, tab, frameId: 0, documentId: "doc-1" };
  const api = { random: () => page, validKey: k => typeof k === "string" && /^[a-f0-9]{32}$/.test(k),
    loadKey: async () => null, importKey: async k => ({ opaque: true }), saveKey: async () => { key = true; },
    pair: async k => { if (!connected) throw new Error("badkey"); return { id, key: k }; },
    forget: async () => { key = false; },
    connect: async (k, signal) => {
      if (!connected) throw new Error("badkey");
      return { send: async (method, data) => {
        if (method === "wheel") return new Promise((resolve, reject) => signal.addEventListener("abort", () => reject(new Error("stopped")), { once: true }));
        calls.push({ method, data });
        if (hold && method === "scroll") await new Promise(resolve => { activate = resolve; });
      } };
    }
  };
  const chrome = {
    storage: { local: { remove: async () => {} } },
    tabs: { ...events, query: async () => [tab], get: async () => tab, sendMessage: async (target, message, opts) => {
      delivers.push({ target, message, opts }); return { started: true };
    } },
    windows: { WINDOW_ID_NONE: -1, onFocusChanged, get: async () => ({ focused: true }) },
    scripting: { executeScript: async args => { scripts.push(args); return [{ frameId: 0, documentId: "doc-1", result: true }]; } },
    runtime: { id, getURL: () => popup.url, onMessage },
    action: { setBadgeText: async ({ text }) => badges.push(text), setBadgeBackgroundColor: async () => {} }
  };
  vm.runInNewContext(source("background.js"), { chrome, UsugamiBridge: api, importScripts() {}, AbortController, setTimeout, clearTimeout });
  function command(message) { return new Promise(resolve => onMessage.fire(message, popup, resolve)); }
  function send(message, from = sender) { let result; onMessage.fire(message, from, r => { result = r; }); return result; }
  const scroll = { type: "usugami-scroll", page, kind: "scroll", x: 0, y: 30, ratio: 1, url: tab.url };
  assert.equal((await command({ type: "usugami-status" })).state, "nokey");
  assert.equal(send(scroll).stop, true);
  assert.equal((await command({ type: "usugami-start", key: "invalid" })).invalid, true);
  assert.equal((await command({ type: "usugami-start", key: id })).state, "badkey");
  assert.equal(key, false, "a rejected pairing must not be stored");
  assert.equal(scripts.length, 0, "no script on unverified page");
  connected = true;
  await command({ type: "usugami-start", key: id });
  assert.equal(scripts.length, 1); assert.equal(scripts[0].world, "ISOLATED");
  assert.equal(delivers.at(-1).opts.documentId, sender.documentId);
  for (const invalid of [{ frameId: 2 }, { documentId: "doc-2" }, { id: "wrong" }, { tab: { ...tab, id: 212 } }]) send(scroll, { ...sender, ...invalid });
  for (const m of [{ x: "1" }, { y: Infinity }, { ratio: 0 }, { kind: "move" }, { page: "other" }]) send({ ...scroll, ...m });
  send({ type: "usugami-forget", page }); assert.equal(key, true);
  assert.equal(calls.length, 0);
  send(scroll); await tick();
  assert.equal(calls[0].data.kind, "reset");
  assert.deepEqual(Object.keys(calls[0].data).sort(), ["kind", "page", "ratio", "x", "y"]);
  assert.equal(badges.at(-1), "ON");
  hold = true; send({ ...scroll, y: 55 }); await wait(() => activate);
  send({ ...scroll, y: 56 }); send({ ...scroll, y: 120 }); send({ ...scroll, y: 160 });
  hold = false; activate(); await tick(); assert.deepEqual(calls.map(c => c.data.y), [30, 55, 160]);
  onFocusChanged.fire(-1); await tick(); assert.equal((await command({ type: "usugami-status" })).active, true);
  events.onActivated.fire({ tabId: 7, windowId: 10 }); await tick();
  assert.equal(calls.at(-1).method, "stop");
  assert.equal(send(scroll).stop, true, "old documents cannot resume after leaving the tab");
  assert.equal((await command({ type: "usugami-forget" })).paired, false);
  assert.equal(key, false);
  tab.incognito = true;
  assert.equal((await command({ type: "usugami-start", key: id })).state, "blocked");
  tab.incognito = false;
  tab.url = "chrome://settings"; await command({ type: "usugami-start", key: id });
  assert.equal(scripts.length, 1);
}
(async () => {
  manifestCheck(); await checkPage(); await checkClient(); await checkWorker();
  console.log("PASS: opt-in permissions, one-time pairing privacy, wheel response integrity, start/stop, cleanup, DPI-aware wheel, server verification, non-extractable keys, document and tab scope, validation, coalescing and no URL forwarding.");
})().catch(error => { console.error(error); process.exitCode = 1; });
