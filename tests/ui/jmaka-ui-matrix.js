const fs = require("fs");
const path = require("path");
const { withTestApp } = require("./test-app");

const OUT_DIR = path.resolve(process.env.JMAKA_UI_ARTIFACTS || path.join(__dirname, "artifacts"), "ui-matrix");

const viewports = [
  { name: "desktop-1440x900", width: 1440, height: 900 },
  { name: "tablet-768x1024", width: 768, height: 1024 },
  { name: "mobile-390x844", width: 390, height: 844 },
  { name: "mobile-320x720", width: 320, height: 720 },
];

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

function ensureDir(dir) {
  fs.mkdirSync(dir, { recursive: true });
}

async function captureForViewport(browser, url, vp) {
  const ctx = await browser.newContext({ viewport: { width: vp.width, height: vp.height }, timezoneId: "UTC" });
  const page = await ctx.newPage();
  page.setDefaultTimeout(8000);
  // Only the visual matrix fixes the random logo and upload dates across captures.
  await page.addInitScript(() => { Math.random = () => 0.25; });
  await page.route("**/history", async route => {
    const response = await route.fetch();
    assert(response.ok(), `${vp.name}: history returned ${response.status()}`);
    const rows = await response.json();
    rows.forEach((row, i) => { row.createdAt = new Date(Date.UTC(2026, 0, 1, 12, 0, 30 - i)).toISOString(); });
    await route.fulfill({ response, json: rows });
  }, { times: 1 });
  const consoleErrors = [];
  const pageErrors = [];
  page.on("console", (msg) => {
    if (msg.type() === "error") consoleErrors.push(msg.text());
  });
  page.on("pageerror", (err) => pageErrors.push(String(err)));
  await page.goto(url, { waitUntil: "networkidle" });
  await page.waitForSelector("#filesTbody tr.is-active");

  const capture = name => page.screenshot({
    path: path.join(OUT_DIR, `${vp.name}-${name}.png`), fullPage: true, animations: "disabled"
  });
  await capture("main");

  const modalButtons = [
    { id: "#cropToolBtn", shot: "crop" },
    { id: "#splitToolBtn", shot: "split" },
    { id: "#split3ToolBtn", shot: "split3" },
    { id: "#oknoFixToolBtn", shot: "oknofix" },
    { id: "#oknoScaleToolBtn", shot: "oknoscale" },
    { id: "#imageEditToolBtn", shot: "imageedit" },
    { id: "#videoEditToolBtn", shot: "videoedit" },
  ];

  for (const item of modalButtons) {
    const btn = page.locator(item.id).first();
    assert(await btn.isEnabled(), `${vp.name}/${item.shot}: tool unavailable`);
    await btn.focus();
    await btn.click();
    const modal = page.locator('.modal:not([hidden])').first();
    await modal.waitFor();
    if (item.shot === "imageedit") await page.waitForSelector("#imageEditTopList [data-id]");
    else if (item.shot !== "videoedit") await modal.locator(".modal-actions .primary:enabled").waitFor();
    assert((await modal.count()) === 1, `${vp.name}/${item.shot}: modal did not open`);
    const dialog = modal.locator('[role="dialog"]').first();
    assert((await dialog.count()) === 1, `${vp.name}/${item.shot}: missing dialog role`);
    assert((await dialog.getAttribute('aria-modal')) === 'true', `${vp.name}/${item.shot}: missing aria-modal`);
    await dialog.locator(":scope:focus-within").waitFor();

    await page.keyboard.press('Tab');
    const trapped = await page.evaluate(() => {
      const openModal = document.querySelector('.modal:not([hidden]) [role="dialog"]');
      return !!openModal && openModal.contains(document.activeElement);
    });
    assert(trapped, `${vp.name}/${item.shot}: focus escaped dialog`);

    const overflow = await page.evaluate(() => ({
      document: document.documentElement.scrollWidth - document.documentElement.clientWidth,
      modal: (() => {
        const el = document.querySelector('.modal:not([hidden])');
        return el ? el.scrollWidth - el.clientWidth : 0;
      })()
    }));
    assert(overflow.document <= 1, `${vp.name}/${item.shot}: document horizontal overflow ${overflow.document}px`);
    assert(overflow.modal <= 1, `${vp.name}/${item.shot}: modal horizontal overflow ${overflow.modal}px`);

    const clipped = await dialog.evaluate(card => {
      const bounds = card.getBoundingClientRect();
      const controls = card.querySelectorAll(".modal-footer button:not([hidden]), .split-target, .split-stage, .crop-stage");
      return [...controls].filter(el => {
        const r = el.getBoundingClientRect();
        return r.width && (r.left < bounds.left - 1 || r.right > bounds.right + 1 ||
          r.top < bounds.top - 1 || r.bottom > bounds.bottom + 1);
      }).map(el => el.id);
    });
    assert(!clipped.length, `${vp.name}/${item.shot}: clipped controls ${clipped}`);

    if (item.shot === 'videoedit') {
      const stage = await dialog.locator(".video-preview-stage").boundingBox();
      assert(stage && stage.height > 100 && Math.abs(stage.width / stage.height - 16 / 9) < 0.03,
        `${vp.name}: invalid video viewport ${JSON.stringify(stage)}`);
      const footerGeometry = await page.evaluate(() => {
        const footer = document.querySelector('#videoEditModal .video-footer');
        const process = document.querySelector('#videoEditSave');
        if (!footer || !process) return null;
        const footerRect = footer.getBoundingClientRect();
        const processRect = process.getBoundingClientRect();
        return {
          viewportWidth: window.innerWidth,
          footer: { left: footerRect.left, right: footerRect.right, width: footerRect.width },
          footerStyles: (() => {
            const style = getComputedStyle(footer);
            return { display: style.display, flexDirection: style.flexDirection, alignItems: style.alignItems, overflow: style.overflow, direction: style.direction };
          })(),
          process: { left: processRect.left, right: processRect.right, width: processRect.width },
          rightStyles: (() => {
            const right = process.closest('.video-footer-right');
            const style = right ? getComputedStyle(right) : null;
            const rect = right ? right.getBoundingClientRect() : null;
            return style ? { display: style.display, width: style.width, marginLeft: style.marginLeft, justifyContent: style.justifyContent, alignSelf: style.alignSelf, transform: style.transform, position: style.position, direction: style.direction, rect: rect ? { left: rect.left, right: rect.right, width: rect.width } : null, offsetLeft: right.offsetLeft, parentClass: right.parentElement && right.parentElement.className, parentIsFooter: right.parentElement === footer } : null;
          })(),
          processStyles: (() => {
            const style = getComputedStyle(process);
            return { width: style.width, marginLeft: style.marginLeft, position: style.position };
          })()
        };
      });
      const footerVisible = footerGeometry
        && footerGeometry.footer.left >= -1
        && footerGeometry.footer.right <= footerGeometry.viewportWidth + 1
        && footerGeometry.process.left >= -1
        && footerGeometry.process.right <= footerGeometry.viewportWidth + 1;
      assert(footerVisible, `${vp.name}/videoedit: footer or Process control is clipped: ${JSON.stringify(footerGeometry)}`);
    }
    await capture(item.shot);
    await page.keyboard.press("Escape");
    await modal.waitFor({ state: "hidden" });
    assert((await page.locator('.modal:not([hidden])').count()) === 0, `${vp.name}/${item.shot}: Escape did not close modal`);
    await page.locator(`${item.id}:focus`).waitFor();
  }

  assert(consoleErrors.length === 0, `${vp.name}: console errors: ${consoleErrors.join(' | ')}`);
  assert(pageErrors.length === 0, `${vp.name}: page errors: ${pageErrors.join(' | ')}`);

  await ctx.close();
}

async function main() {
  ensureDir(OUT_DIR);
  for (const vp of viewports) {
    await withTestApp(({ browser, url }) => captureForViewport(browser, url, vp));
  }
  console.log(`UI matrix done: ${OUT_DIR}`);
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
