// Verify the published file:// experience, including narrow screens, without opening personal tabs.
"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { pathToFileURL, fileURLToPath } = require("node:url");
const { chromium } = require("playwright");
const root = path.resolve(__dirname, "..");
const dir = process.argv[2] ? path.resolve(process.argv[2]) : path.join(root, "dist");

async function testGuide() {
  const browser = await chromium.launch({ channel: "chromium", headless: true });
  try {
    const context = await browser.newContext({ offline: true });
    const page = await context.newPage();
    const errors = [];
    page.on("request", r => { if (!r.url().startsWith("file:")) errors.push("Nonlocal asset: " + r.url()); });
    page.on("pageerror", e => errors.push(e.message));
    page.on("console", msg => { if (msg.type() === "error") errors.push(msg.text()); });
    for (const name of ["README", "SECURITY"]) {
      await page.goto(pathToFileURL(path.join(dir, name + ".html")).href);
      assert.equal(await page.locator("script").count(), 0);
      assert.equal(await page.locator("main img").count(), name === "README" ? 4 : 0);
      assert.equal(await page.locator("main table").count(), name === "README" ? 4 : 3);
      assert.ok(await page.locator("img").evaluateAll(images => images.every(i => i.complete && i.naturalWidth && i.naturalHeight)));
      assert.equal(await page.locator("nav a").count(), await page.locator("main h2").count());
      const links = await page.locator("a").evaluateAll(nodes => nodes.map(a => ({
        url: a.href, valid: !a.hash || !!document.getElementById(decodeURIComponent(a.hash.slice(1)))
      })));
      for (const {url, valid} of links) {
        assert.ok(valid, "Missing heading: " + url);
        if (url.startsWith("file:")) assert.ok(fs.existsSync(fileURLToPath(url)), "Missing file: " + url);
        else assert.ok(url.startsWith("https://"));
      }
      for (const width of [1360, 865, 760, 390, 320]) {
        await page.setViewportSize({ width, height: 850 });
        assert.ok(await page.evaluate(() => document.body.scrollWidth <= innerWidth), "Horizontal overflow: " + name + " " + width);
        if (width === 1360 || width === 390)
          await page.screenshot({ path: path.join(root, "obj", name + "-" + width + ".png") });
      }
      if (name === "README") {
        await page.locator("main a").first().click();
        await page.waitForFunction(() => Math.abs(document.getElementById("ページ追従").getBoundingClientRect().top - 24) < 2, null, { timeout: 2000 });
      }
    }
    assert.deepEqual(errors, []);
    console.log("PASS: offline guides, local images, contents, anchors, tables and 320-1360 px viewports.");
  } finally { await browser.close(); }
}
testGuide().catch(error => { console.error(error); process.exitCode = 1; });
