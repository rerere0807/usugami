// Optional, run on Windows via .\build.ps1 -BrowserTest. Uses an isolated, disposable Chromium profile.
"use strict";
const assert = require("node:assert/strict");
const { randomBytes } = require("node:crypto");
const { spawn } = require("node:child_process");
const { once } = require("node:events");
const fs = require("node:fs");
const http = require("node:http");
const path = require("node:path");
const { createInterface } = require("node:readline");
const { setTimeout: delay } = require("node:timers/promises");
const { chromium } = require("playwright");
const root = path.resolve(__dirname, ".."), obj = path.join(root, "obj");
const packageIndex = process.argv.indexOf("--package");
const extension = path.join(packageIndex > 0 ? path.resolve(process.argv[packageIndex + 1]) : path.join(root, "dist"), "extension");
const screenshots = process.argv.includes("--screenshots");
const channel = process.argv.includes("--edge") ? "msedge" : "chromium";

async function until(fn, expected, name) {
  const end = Date.now() + 6500;
  let actual;
  do {
    actual = await fn();
    if (actual === expected) return;
    await delay(40);
  } while (Date.now() < end);
  assert.equal(actual, expected, name);
}

// An extension popup is not a normal tab, so Playwright doesn't list it in context.pages().
async function popupFor(session, page, id) {
  const tabs = await session.send("Target.getTargets", { filter: [{ type: "tab" }] });
  const tab = tabs.targetInfos.find(t => t.url === page.url());
  assert.ok(tab);
  await session.send("Extensions.triggerAction", { id, targetId: tab.targetId });
  let popup;
  await until(async () => {
    const targets = await session.send("Target.getTargets");
    popup = targets.targetInfos.find(t => t.url === "chrome-extension://" + id + "/options.html");
    return !!popup;
  }, true, "Actual browser popup");
  const { sessionId } = await session.send("Target.attachToTarget", { targetId: popup.targetId });
  let next = 0;
  function rpc(method, params) {
    return new Promise((resolve, reject) => {
      const request = { id: ++next, method, params };
      const done = (error, value) => {
        clearTimeout(timeout); session.off("Target.receivedMessageFromTarget", receive);
        if (error) reject(error); else resolve(value);
      };
      function receive(event) {
        if (event.sessionId !== sessionId) return;
        const message = JSON.parse(event.message);
        if (message.id === request.id) done(message.error && new Error(message.error.message), message.result);
      }
      const timeout = setTimeout(() => done(new Error("No popup response: " + method)), 4000);
      session.on("Target.receivedMessageFromTarget", receive);
      session.send("Target.sendMessageToTarget", { sessionId, message: JSON.stringify(request) }).catch(done);
    });
  }
  async function evaluate(expression) {
    const { result, exceptionDetails } = await rpc("Runtime.evaluate", { expression, returnByValue: true });
    if (exceptionDetails) throw new Error(exceptionDetails.text);
    return result.value;
  }
  async function close() {
    const isOpen = async () => (await session.send("Target.getTargets")).targetInfos.some(t => t.targetId === popup.targetId);
    if (await isOpen()) {
      try { await evaluate("window.close()"); }
      catch (error) { if (await isOpen()) throw error; }
    }
    await until(isOpen, false, "Popup dismissed");
  }
  return { rpc, evaluate, close };
}

async function run() {
  const fixture = fs.readFileSync(path.join(__dirname, "scroll-test.html"));
  const server = http.createServer((request, response) => {
    response.setHeader("Content-Type", "text/html; charset=utf-8");
    response.end(fixture);
  });
  const desktop = spawn(path.join(obj, "DesktopHarness.exe"), [], {
    cwd: obj, windowsHide: true, stdio: ["pipe", "pipe", "inherit"]
  });
  const exit = once(desktop, "exit");
  const lines = createInterface({ input: desktop.stdout })[Symbol.asyncIterator]();
  async function command(line) {
    desktop.stdin.write(line + "\n");
    const result = await lines.next();
    if (result.done) throw new Error("Desktop harness closed unexpectedly");
    return result.value;
  }
  let context;
  try {
    const secret = randomBytes(16).toString("hex");
    assert.equal(await command(secret), "ready");
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    context = await chromium.launchPersistentContext("", {
      channel, headless: true, viewport: { width: 1280, height: 720 },
      // Permit Playwright's pipe to simulate the toolbar click only in this empty, temporary profile.
      args: ["--enable-unsafe-extension-debugging", "--disable-extensions-except=" + extension, "--load-extension=" + extension]
    });
    const worker = context.serviceWorkers()[0] || await context.waitForEvent("serviceworker", { timeout: 8000 });
    const page = context.pages()[0];
    await page.goto("http://127.0.0.1:" + server.address().port + "/");
    await page.bringToFront();
    const control = (type, extra) => worker.evaluate(data => control(data), { type: "usugami-" + type, ...extra });
    const state = async () => (await control("status")).state;
    const expectState = value => until(state, value, "Extension state");
    const offset = value => until(() => command("read"), value, "Desktop scroll offset");
    assert.equal(await state(), "nokey");
    await offset("off 0 0");
    const wrong = await control("start", { key: randomBytes(16).toString("hex") });
    assert.equal(wrong.state, "badkey", "Unpaired client");
    assert.equal(wrong.paired, false);
    // A v1 installation may have left the old plaintext value. Do not silently use it as a v2 key.
    assert.equal(await worker.evaluate(async () => {
      await chrome.storage.local.set({ connectionKey: bridge.random() });
      return !(await bridge.loadKey()) && !Object.hasOwn(await chrome.storage.local.get(null), "connectionKey");
    }), true, "legacy key removed");
    const firstCode = await command("pair");
    assert.notEqual(firstCode, secret);
    await control("start", { key: firstCode });
    await expectState("ok");
    assert.equal(await worker.evaluate(async () => {
      const saved = await bridge.loadKey();
      return saved?.key?.extractable === false && saved.key.algorithm.name === "HMAC" && saved.key.algorithm.hash.name === "SHA-256";
    }), true, "persisted browser key is non-extractable");
    await offset("on 0 0");
    const peak = await page.locator("#peak").boundingBox();
    const total = await page.locator("#total").boundingBox();
    const ink = [peak.x + peak.width / 2, peak.y + peak.height / 2, total.x, total.y + total.height / 2, total.width];
    await command("ink " + ink.join(" "));
    if (screenshots) {
      await page.screenshot({ path: path.join(obj, "page-before.png") });
      await command("before");
    }
    await page.evaluate(() => scrollTo(0, 180));
    await offset("on 0 -180");
    assert.equal((await page.locator("#peak").boundingBox()).y, peak.y - 180);
    if (screenshots) {
      await page.screenshot({ path: path.join(obj, "page-after.png") });
      await command("after");
    }
    await command("wheel -120 y");
    await offset("on 0 -300");
    await page.evaluate(() => scrollTo(0, 0));
    await offset("on 0 0");
    // rAF updates are coalesced. Returning to the start must also return the ink exactly to its anchor.
    await page.evaluate(async () => {
      for (const direction of [1, -1]) {
        for (let i = 0; i < 45; i++) {
          await new Promise(requestAnimationFrame);
          scrollBy(0, direction * 11);
        }
      }
    });
    assert.equal(await page.evaluate(() => scrollY), 0);
    await offset("on 0 0");
    // Wait for the platform's real keyboard scroll distance, including any smooth-scroll animation.
    await page.evaluate(() => { window.pagingDone = new Promise(resolve => {
      document.addEventListener("scrollend", () => resolve(window.scrollY), { once: true });
    }); });
    await page.keyboard.press("PageDown");
    const paged = await page.evaluate(() => window.pagingDone);
    assert.ok(paged > 300);
    await offset("on 0 " + -paged);
    await page.evaluate(() => scrollTo(0, 0));
    await offset("on 0 0");
    const otherPage = await context.newPage();
    await otherPage.bringToFront();
    await expectState("idle");
    await otherPage.close();
    await page.bringToFront();
    await control("start");
    await expectState("ok"); await offset("on 0 0");
    // A failed replacement must leave the original working pairing usable.
    await control("stop");
    const rejected = await control("start", { key: firstCode });
    assert.equal(rejected.state, "badkey");
    assert.equal(rejected.paired, true);
    await worker.evaluate(async () => { key = await bridge.loadKey(); });
    await control("start"); await expectState("ok");
    await command("stop");
    await offset("off 0 0"); await expectState("expired");
    assert.equal((await control("status")).active, false);
    await command("listen");
    await control("start"); await expectState("ok");
    await control("stop"); await offset("off 0 0");
    await page.locator("#box").scrollIntoViewIfNeeded();
    await control("start", { pick: true });
    await expectState("picking");
    await page.keyboard.press("Escape");
    await expectState("idle");
    await control("start", { pick: true });
    await expectState("picking");
    await page.locator("#box").click({ position: { x: 140, y: 110 } });
    await expectState("ok"); await offset("on 0 0");
    await command("wheel -120 y");
    await offset("on 0 -120");
    await command("wheel -100 x");
    await offset("on -100 -120");
    await page.evaluate(() => scrollBy(0, 65));
    await offset("on -100 -185");
    await page.evaluate(() => document.getElementById("box").remove());
    await expectState("removed");
    await offset("off -100 -185");
    await control("stop");
    await control("start"); await expectState("ok");
    await page.reload(); await expectState("idle"); await offset("off -100 -185");
    await control("forget"); await expectState("nokey");
    // Exercise a regular tab without the bridge's localhost host permission. No traffic leaves the fixture.
    await page.route("https://library.test/**", route => route.fulfill({ contentType: "text/html; charset=utf-8", body: fixture }));
    await page.goto("https://library.test/");
    await page.bringToFront();
    // Browser UI may still point at the previous document when navigation has just completed.
    await until(() => worker.evaluate(async () => {
      const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
      return !!tab && tab.status === "complete" && !tab.url;
    }), true, "Unprivileged tab before user gesture");
    const id = new URL(worker.url()).host;
    const rootSession = await context.browser().newBrowserCDPSession();
    let popup = await popupFor(rootSession, page, id);
    const popupState = () => popup.evaluate("document.querySelector('#statusCard')?.dataset.state");
    const click = name => popup.evaluate("document.getElementById('" + name + "').click()");
    await until(popupState, "nokey", "Initial pairing prompt");
    await until(() => worker.evaluate(async () => {
      const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
      return tab?.url === "https://library.test/";
    }), true, "ActiveTab grant for the chosen document");
    if (screenshots) {
      await delay(220);
      const { data } = await popup.rpc("Page.captureScreenshot", { format: "png" });
      fs.writeFileSync(path.join(obj, "pairing.png"), Buffer.from(data, "base64"));
    }
    await click("start");
    assert.equal(await popup.evaluate("document.querySelector('#message').hidden"), false);
    await popup.evaluate("document.querySelector('#key').value = " + JSON.stringify(await command("pair")) + "; void 0");
    await click("start");
    await expectState("ok");
    assert.equal(await popup.evaluate("document.querySelector('#key').value.length"), 0);
    await popup.close();
    assert.equal(await page.evaluate(() => {
      return !window.__usugamiPageControllerV2 && typeof window.UsugamiBridge === "undefined" && !window.chrome?.runtime?.id;
    }), true, "page cannot access the isolated extension context");
    await page.evaluate(() => scrollTo(0, 150));
    await offset("on -100 -335");
    popup = await popupFor(rootSession, page, id);
    await until(popupState, "ok", "Popup opened mid-session");
    await click("stop"); await expectState("idle");
    await until(popupState, "idle", "Popup stopped");
    await click("forget"); assert.equal((await control("status")).paired, true);
    await click("forget"); await until(popupState, "nokey", "Popup unpaired");
    assert.equal(await worker.evaluate(async () => !!await bridge.loadKey()), false);
    assert.equal(await worker.evaluate(async () => Object.hasOwn(await chrome.storage.local.get(null), "connectionKey")), false);
    if (screenshots) {
      for (const file of ["toolbar.png", "usage.png", "scroll.png", "pairing.png"]) fs.copyFileSync(path.join(obj, file), path.join(root, "docs", file));
    }
    console.log("PASS: " + channel + ", WPF, popup, pairing, page and nested scrolling, horizontal and vertical wheel, navigation, stop and unpair.");
  } finally {
    if (context) await context.close();
    server.close();
    if (desktop.exitCode === null) desktop.stdin.end("quit\n");
    const [code] = await exit;
    if (code !== 0) process.exitCode = 1;
  }
}
run().catch(error => { console.error(error); process.exitCode = 1; });
