const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { PNG } = require("pngjs");
const pixelmatch = require("pixelmatch").default;
const { withTestApp } = require("./test-app");

async function drag(page, selector, dx, dy, interrupt) {
  const box = await page.locator(selector).boundingBox();
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x + dx, y + dy, { steps: 4 });
  if (interrupt) await interrupt();
  await page.mouse.up();
}

function sameBox(actual, expected, tolerance = 0.1) {
  for (const key of ["x", "y", "width", "height"]) {
    assert(Math.abs(actual[key] - expected[key]) < tolerance, `${key}: ${actual[key]} != ${expected[key]}`);
  }
}

async function submit(page, button, endpoint) {
  const [response] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith(endpoint) && r.request().method() === "POST"),
    page.click(button),
  ]);
  assert.equal(response.status(), 200, await response.text());
  await page.locator(button).waitFor({ state: "hidden" });
  return { sent: response.request().postDataJSON(), saved: await response.json() };
}

async function readImage(page, path) {
  return page.evaluate(async src => {
    const img = new Image();
    img.src = src + "?verify=" + crypto.randomUUID();
    await img.decode();
    const canvas = document.createElement("canvas");
    canvas.width = img.width;
    canvas.height = img.height;
    const ctx = canvas.getContext("2d");
    ctx.drawImage(img, 0, 0);
    const corners = [[0.1, 0.1], [0.9, 0.1], [0.1, 0.9], [0.9, 0.9]].map(([x, y]) => {
      const [r, g, b] = ctx.getImageData(img.width * x, img.height * y, 1, 1).data;
      if (r > 200 && g > 150 && b < 100) return "Y";
      if (r > 180 && g < 100 && b < 100) return "R";
      if (g > 150 && r < 100 && b < 150) return "G";
      if (b > 180 && r < 100 && g < 150) return "B";
      return "?";
    });
    return [img.width, img.height, corners.join("")];
  }, path);
}

async function comparePreview(page, preview, src) {
  const { width, height, data } = PNG.sync.read(preview);
  const rendered = await page.evaluate(async ({ src, width, height }) => {
    const img = new Image();
    img.src = src;
    await img.decode();
    const canvas = document.createElement("canvas");
    canvas.width = width;
    canvas.height = height;
    canvas.getContext("2d").drawImage(img, 0, 0, width, height);
    return canvas.toDataURL().split(",")[1];
  }, { src, width, height });
  const result = PNG.sync.read(Buffer.from(rendered, "base64"));
  const diff = pixelmatch(data, result.data, null, width, height, { threshold: 0.15 }) / (width * height);
  assert(diff < 0.035, `${src} differs from preview by ${(diff * 100).toFixed(2)}%`);
}

async function checkCrop(page, image) {
  const rect = page.locator("#cropRect");
  await page.click("#cropToolBtn");
  await rect.waitFor();
  const initial = await rect.boundingBox();
  const grip = page.locator("#cropRect .br");
  assert(await grip.evaluate(el => {
    const r = el.getBoundingClientRect();
    return document.elementFromPoint(r.left - 4, r.top - 4) === el;
  }), "The grab target must extend beyond the visible corner.");
  for (const interrupt of ["blur", "lostpointercapture", "pointercancel", "buttons"]) {
    await drag(page, "#cropRect .br", -26, -16, async () => {
      const before = await rect.boundingBox();
      await page.evaluate(reason => {
        const stage = document.querySelector("#cropStage");
        if (reason === "blur") window.dispatchEvent(new Event("blur"));
        else if (reason === "pointercancel") stage.dispatchEvent(new PointerEvent("pointercancel", { pointerId: 1 }));
        else if (reason === "buttons") stage.dispatchEvent(new PointerEvent("pointermove", { pointerId: 1, buttons: 0 }));
        else stage.releasePointerCapture(1);
      }, interrupt);
      await page.mouse.move(initial.x + 35, initial.y + 35);
      sameBox(await rect.boundingBox(), before);
    });
  }
  assert((await rect.boundingBox()).width < initial.width - 30);
  await drag(page, "#cropRect", -20, 15);
  const selected = await rect.boundingBox();
  await page.mouse.move(4, 4);
  sameBox(await rect.boundingBox(), selected);
  for (let i = 0; i < 4; i++) await page.click("#cropRotateRight");
  sameBox(await rect.boundingBox(), selected);
  await page.click("#cropRotateRight");
  assert.equal(await page.locator(".aspect-btn.is-active").textContent(), "9:16");
  await page.click("#cropRotateLeft");
  sameBox(await rect.boundingBox(), selected);
  await page.keyboard.press("+");
  const zoomed = await page.locator("#cropImg").boundingBox();
  await page.click("#cropRotateRight");
  await page.click("#cropRotateLeft");
  sameBox(await page.locator("#cropImg").boundingBox(), zoomed);
  sameBox(await rect.boundingBox(), selected);
  await page.click("#cropRotateLeft");
  const photo = await page.locator("#cropImg").boundingBox();
  const area = await rect.boundingBox();
  const { sent, saved } = await submit(page, "#cropApply", "/crop");
  assert.equal(sent.rotateDeg, 270);
  assert.equal(sent.storedName, image.storedName);
  sameBox(sent, {
    x: (area.x - photo.x) * 400 / photo.width, y: (area.y - photo.y) * 640 / photo.height,
    width: area.width * 400 / photo.width, height: area.height * 640 / photo.height,
  }, 1);
  assert.deepEqual(await readImage(page, saved.originalRelativePath), [sent.width, sent.height, "GYRB"]);
  assert.deepEqual(await readImage(page, saved.originalSourceRelativePath), [640, 400, "RGBY"]);
  await page.click("#cropToolBtn");
  await page.click("#cropFull");
  await page.click("#cropRotateRight");
  const again = await submit(page, "#cropApply", "/crop");
  assert.equal(again.sent.rotateDeg, 90);
  assert.deepEqual([again.saved.imageWidth, again.saved.imageHeight], [400, 640]);
  assert.deepEqual(await readImage(page, again.saved.originalRelativePath), [400, 640, "BRYG"]);
  assert.deepEqual(await readImage(page, again.saved.previewRelativePath), [320, 512, "BRYG"]);
  await page.click("#imageEditToolBtn");
  await page.click(`#imageEditTopList [data-id="${image.storedName}"]`);
  const edit = await submit(page, "#imageEditApply", "/save-edit");
  assert.deepEqual(await readImage(page, edit.saved.relativePath), [400, 640, "BRYG"]);
}

async function checkSplit(page, mode, letters) {
  const first = letters.slice(0, -1);
  const last = letters.at(-1);
  const slot = letter => page.locator(`#${mode}Item${letter}`);
  const pending = Promise.withResolvers();
  const release = Promise.withResolvers();
  const finished = Promise.withResolvers();
  await page.route("**/history", async route => {
    pending.resolve();
    await release.promise;
    await route.fulfill({ json: [] });
    finished.resolve();
  }, { times: 1 });
  await page.click(`#${mode}ToolBtn`);
  await pending.promise;
  await page.keyboard.press("Escape");
  await page.click(`#${mode}ToolBtn`);
  await page.waitForSelector(`#${mode}Apply:enabled`);
  const before = [];
  for (const letter of first) {
    const item = slot(letter);
    const start = await item.boundingBox();
    await item.hover();
    await page.mouse.wheel(0, -100);
    await page.waitForFunction(([id, width]) => document.getElementById(id).getBoundingClientRect().width > width,
      [`${mode}Item${letter}`, start.width]);
    await drag(page, `#${mode}Item${letter}`, 17, -11);
    before.push(await item.boundingBox());
  }
  await page.click(`#${mode}PickTarget${last}`);
  const other = page.locator(`#${mode}Gallery .split-thumb:not(.is-selected)`).last();
  const name = await other.getAttribute("data-sn");
  await other.click();
  await page.waitForSelector(`#${mode}Apply:enabled`);
  release.resolve();
  await finished.promise;
  assert((await slot(last).locator("img").getAttribute("src")).includes(name));
  for (const [i, letter] of first.entries()) sameBox(await slot(letter).boundingBox(), before[i]);
  await page.click(`#${mode}PickTargetA`);
  await page.locator(`#${mode}Gallery .split-thumb.is-selected`).first().click();
  sameBox(await slot("A").boundingBox(), before[0]);
  const preview = await page.locator(`#${mode}Stage`).screenshot();
  const { sent, saved } = await submit(page, `#${mode}Apply`, "/" + mode);
  assert.equal(sent["storedName" + last], name);
  for (const [i, letter] of first.entries()) assert(Math.abs(sent[letter.toLowerCase()].w - before[i].width) < 0.1);
  assert.deepEqual((await readImage(page, saved.relativePath)).slice(0, 2), [1280, 720]);
  await comparePreview(page, preview, saved.relativePath);
}

async function checkScale(page) {
  await page.click("#oknoScaleToolBtn");
  await page.waitForSelector("#oknoScaleApply:enabled");
  await page.click("#oknoScaleZoomIn");
  await page.click("#oknoScaleZoomIn");
  await drag(page, "#oknoScaleImgViewport", 20, -14);
  const photo = page.locator("#oknoScaleImg");
  const card = page.locator("#oknoScaleCard");
  const before = await photo.boundingBox();
  const original = await card.boundingBox();
  await drag(page, "#oknoScaleHandleLeft", 34, 0);
  sameBox(await photo.boundingBox(), before);
  await drag(page, "#oknoScaleHandleRight", 18, 0);
  sameBox(await photo.boundingBox(), before);
  const after = await card.boundingBox();
  assert(Math.abs(after.width - (original.width - 32)) < 0.1);
  await page.setViewportSize({ width: 390, height: 844 });
  await page.waitForFunction(w => document.querySelector("#oknoScaleCard").offsetWidth < w * 0.8, after.width);
  const narrow = await card.boundingBox();
  const photoNarrow = await photo.boundingBox();
  const ratio = narrow.height / after.height;
  assert(Math.abs(narrow.width - after.width * ratio) < 0.1);
  assert(Math.abs(photoNarrow.width - before.width * ratio) < 0.1);
  assert(Math.abs(photoNarrow.x - narrow.x - (before.x - after.x) * ratio) < 0.1);
  assert(Math.abs(photoNarrow.y - narrow.y - (before.y - after.y) * ratio) < 0.1);
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.waitForFunction(w => document.querySelector("#oknoScaleCard").offsetWidth >= w - 1, after.width);
  sameBox(await photo.boundingBox(), before, 0.2);
  const preview = await page.locator("#oknoScaleStage").screenshot();
  const { sent, saved } = await submit(page, "#oknoScaleApply", "/oknoscale");
  const scale = 640 / before.width;
  sameBox({ x: sent.x, y: sent.y, width: sent.w, height: sent.h }, {
    x: (after.x - before.x) * scale, y: (after.y - before.y) * scale,
    width: after.width * scale, height: after.height * scale,
  }, 0.1);
  assert.deepEqual((await readImage(page, saved.relativePath)).slice(0, 2), [1920, 1080]);
  assert.match(saved.relativePath, /^oknoscale\/.+\.jpg$/);
  const file = await page.request.get(new URL(saved.relativePath, page.url()).href);
  assert.equal(file.headers()["content-type"], "image/jpeg");
  assert.deepEqual([...(await file.body()).subarray(0, 3)], [255, 216, 255]);
  await comparePreview(page, preview, saved.relativePath);
}

async function checkFixedWindow(page) {
  await page.click("#oknoFixToolBtn");
  await page.waitForSelector("#oknoFixApply:enabled");
  await page.click("#oknoFixZoomIn");
  await drag(page, "#oknoFixImgViewport", 15, -12);
  const preview = await page.locator("#oknoFixCard").screenshot();
  const { saved } = await submit(page, "#oknoFixApply", "/oknofix");
  await comparePreview(page, preview, saved.relativePath);
}

async function checkApi(page, url, storage, image) {
  const storedName = image.storedName;
  const post = (route, data) => page.request.post(url + route, { data });
  const crop = { storedName, x: 0, y: 0, width: 640, height: 400 };
  const before = await (await fetch(url + "/composites")).json();
  for (const operation of ["save-edit", "render"]) {
    const invalid = await post(`/images/${storedName}/${operation}`, { details: { blur: 101 } });
    assert.equal(invalid.status(), 400);
  }
  assert.equal((await post("/crop", { ...crop, rotateDeg: 45 })).status(), 400);
  assert.deepEqual(await readImage(page, image.originalRelativePath), [400, 640, "BRYG"]);
  const resized = await post("/resize", { storedName, width: 1280 });
  assert.equal(resized.status(), 200);
  assert.equal((await post("/crop", { ...crop, rotateDeg: 180 })).status(), 200);
  assert.deepEqual(await readImage(page, image.originalRelativePath), [640, 400, "YBGR"]);
  assert.equal((await post("/crop", crop)).status(), 200);
  assert.deepEqual(await readImage(page, image.originalRelativePath), [640, 400, "RGBY"]);
  assert.deepEqual(await (await fetch(url + "/composites")).json(), before);
  const history = await (await fetch(url + "/history")).json();
  const row = history.find(x => x.storedName === storedName);
  assert.deepEqual(row.resized, {});
  assert.equal(row.size, fs.statSync(path.join(storage, row.originalRelativePath)).size);
  assert(!fs.existsSync(path.join(storage, (await resized.json()).relativePath)));

  const edit = before.find(it => it.kind === "edit");
  assert.equal((await post("/delete-composite", { relativePath: edit.relativePath })).status(), 200);
  assert(!fs.existsSync(path.join(storage, edit.relativePath)));
  assert(!fs.existsSync(path.join(storage, edit.previewRelativePath)));

  const batch = new FormData();
  batch.append("files", new Blob([fs.readFileSync(path.join(storage, image.originalRelativePath))]), "valid.jpg");
  batch.append("files", new Blob(["invalid"]), "invalid.jpg");
  assert.equal((await fetch(url + "/upload", { method: "POST", body: batch })).status, 400);
  assert.deepEqual(await (await fetch(url + "/history")).json(), history);
  for (const dir of ["upload", "upload-original", "preview"]) {
    assert.equal(fs.readdirSync(path.join(storage, dir)).length, history.length);
  }
  assert(!fs.readdirSync(path.join(storage, "data")).some(name => name.includes(".upload.")));
}

async function checkMobileCrop({ browser, url, images, storage }) {
  const image = images.at(-1);
  // Simulate a pre-upload-original history row in the disposable test store.
  fs.unlinkSync(path.join(storage, "upload-original", image.storedName));
  const page = await browser.newPage({ viewport: { width: 320, height: 720 }, hasTouch: true });
  page.setDefaultTimeout(8000);
  await page.goto(url + "/");
  await page.waitForSelector("#filesTbody tr.is-active");
  for (const [language, left, right] of [
    ["En", "Rotate 90° counterclockwise", "Rotate 90° clockwise"],
    ["Es", "Girar 90° en sentido antihorario", "Girar 90° en sentido horario"],
  ]) {
    await page.tap(`#lang${language}Btn`);
    await page.tap("#cropToolBtn");
    await page.waitForSelector("#cropApply:enabled");
    await page.getByRole("button", { name: left, exact: true }).tap();
    await page.getByRole("button", { name: right, exact: true }).tap();
    await page.tap("#cropCancel");
  }
  await page.tap("#langRuBtn");
  await page.tap("#cropToolBtn");
  await page.tap("#cropFull");
  await page.tap("#cropRotateRight");
  const { saved } = await submit(page, "#cropApply", "/jmaka/crop");
  assert.deepEqual(await readImage(page, saved.originalRelativePath), [400, 640, "BRYG"]);
  assert.deepEqual(await readImage(page, saved.originalSourceRelativePath), [640, 400, "RGBY"]);

  const storedName = image.storedName;
  const writes = [0, 90, 180, 270].map(rotateDeg => page.request.post(url + "/crop", {
    data: { storedName, x: 0, y: 0, width: 640, height: 640, rotateDeg }
  }));
  writes.push(page.request.post(url + "/resize", { data: { storedName, width: 1280 } }));
  for (const response of await Promise.all(writes)) assert.equal(response.status(), 200);
  const result = await readImage(page, saved.originalRelativePath);
  const preview = await readImage(page, saved.previewRelativePath);
  const row = (await (await fetch(url + "/history")).json()).find(x => x.storedName === storedName);
  assert.deepEqual(result.slice(0, 2), [row.imageWidth, row.imageHeight]);
  assert.equal(preview[2], result[2]);
  const resized = "resized/1280/" + storedName;
  assert.equal(fs.existsSync(path.join(storage, resized)), Boolean(row.resized[1280]));
  if (row.resized[1280]) assert.equal((await readImage(page, resized))[2], result[2]);
  assert.equal((await page.request.post(url + "/delete", { data: { storedName } })).status(), 200);
  assert(!fs.existsSync(path.join(storage, saved.originalSourceRelativePath)));
}

withTestApp(async ({ browser, url, images, storage }) => {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(8000);
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  await page.goto(url);
  await page.waitForSelector("#filesTbody tr.is-active");
  await checkCrop(page, images.at(-1));
  await checkSplit(page, "split", ["A", "B"]);
  await checkSplit(page, "split3", ["A", "B", "C"]);
  await checkScale(page);
  await checkFixedWindow(page);
  await checkApi(page, url, storage, images.at(-1));
  assert.deepEqual(errors, []);
  console.log("Crop, pointer release, Edit, Split, Split3, OknoFix and OknoScale passed.");
}).then(() => withTestApp(checkMobileCrop, "/jmaka"))
  .then(() => console.log("Mobile crop, RU/EN/ES, subpath, legacy source recovery and concurrent writes passed."))
  .catch(error => {
    console.error(error);
    process.exitCode = 1;
  });
