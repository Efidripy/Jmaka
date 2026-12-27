const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { PNG } = require("pngjs");
const { withTestApp } = require("./test-app");

function fixture(file, name = file) {
  const buffer = fs.readFileSync(path.resolve(__dirname, "../Jmaka.Api.Tests/Fixtures", file));
  return { name, mimeType: "application/octet-stream", buffer };
}

async function submitFiles(page, selector, files, endpoint, expected = 200) {
  const [response] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/" + endpoint) && r.request().method() === "POST"),
    page.setInputFiles(selector, files),
  ]);
  assert.equal(response.status(), expected, await response.text());
  return response.json();
}

withTestApp(async ({ browser, url, images, storage }) => {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(10000);
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  await page.goto(url);
  await page.waitForSelector("#filesTbody tr.is-active");
  for (const selector of ["#fileInput", "#videoOverlayInput"]) {
    const accept = (await page.getAttribute(selector, "accept")).split(",");
    for (const ext of [".avif", ".heic", ".heif", ".hif"]) assert(accept.includes(ext), selector + " " + ext);
  }
  for (const [language, phrase] of [["En", "Single AVIF"], ["Es", "Las fotos individuales"], ["Ru", "Одиночные фото"]]) {
    await page.click("#lang" + language + "Btn");
    await page.click("#helpBtn");
    const help = await page.innerText("#helpModal");
    assert(help.includes(phrase));
    if (language === "Ru") assert.doesNotMatch(help, /Press the disk|Each clip can|Merge multiple originals|— compose/);
    await page.click("#helpClose");
  }

  const [avif, heic] = await submitFiles(page, "#fileInput",
    [fixture("rgb.avif", "sample.AVIF"), fixture("rotated.heic", "camera.HEIC")], "upload");
  assert.deepEqual([avif.imageWidth, avif.imageHeight, heic.imageWidth, heic.imageHeight], [96, 64, 64, 96]);
  assert(await page.isHidden("#result"), "Raw upload responses should only be visible in debug mode.");
  for (const item of [avif, heic]) {
    assert.match(item.storedName, /\.jpg$/);
    const row = page.locator('#filesTbody tr[data-stored-name="' + item.storedName + '"]');
    await row.locator(".col-orig img").evaluate(img => img.decode());
    for (const src of [item.originalRelativePath, item.previewRelativePath]) {
      const file = await page.request.get(url + "/" + src);
      assert.equal(file.headers()["content-type"], "image/jpeg");
    }
  }

  // A bad second file must roll back the batch and leave the prior edit target selected.
  for (const multi of ["multi.avif", "multi.heic"]) {
    const rejected = await submitFiles(page, "#fileInput", [fixture("rgb.heic"), fixture(multi)], "upload", 400);
    assert.equal(rejected.code, "invalid_image");
    await page.waitForSelector("#saveBtn:enabled");
    assert.match(await page.innerText("#hint"), /серии снимков/);
    assert.equal(await page.getAttribute("#filesTbody tr.is-active", "data-stored-name"), heic.storedName);
  }
  const count = images.length + 2;
  for (const folder of ["upload", "upload-original", "preview"]) {
    assert.equal(fs.readdirSync(path.join(storage, folder)).length, count);
  }
  assert.equal((await (await page.request.get(url + "/history")).json()).length, count);
  await page.click("#cropToolBtn");
  await page.click("#cropFull");
  await page.click("#cropRotateLeft");
  const [crop] = await Promise.all([page.waitForResponse(r => r.url().endsWith("/crop")), page.click("#cropApply")]);
  assert.equal(crop.status(), 200, await crop.text());
  assert.equal(crop.request().postDataJSON().storedName, heic.storedName);
  const saved = await crop.json();
  assert.deepEqual([saved.imageWidth, saved.imageHeight], [96, 64]);
  await page.locator("#cropApply").waitFor({ state: "hidden" });

  for (const [event, file] of [["drop", "rgb.avif"], ["paste", "grid10.heic"]]) {
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith("/upload")),
      page.evaluate(({ event, file, bytes }) => {
        const data = new DataTransfer();
        data.items.add(new File([new Uint8Array(bytes)], file));
        if (event === "drop") document.querySelector(".page").dispatchEvent(new DragEvent(event, { dataTransfer: data }));
        else document.dispatchEvent(new ClipboardEvent(event, { clipboardData: data }));
      }, { event, file, bytes: [...fixture(file).buffer] }),
    ]);
    assert.equal(response.status(), 200, await response.text());
    assert.equal((await response.json())[0].originalName, file);
  }

  await page.click("#videoEditToolBtn");
  const overlay = "upload-video-overlay-template";
  for (const [file, name] of [["alpha.avif", "one.avif"], ["alpha.heic", "two.HEIC"], ["alpha.heic", "three.heif"]]) {
    const item = await submitFiles(page, "#videoOverlayInput", fixture(file, name), overlay);
    assert.match(item.fileName, /\.png$/);
    assert.equal(item.originalName, name);
    await page.waitForFunction(value => document.querySelector("#videoOverlaySelect").value === value, item.relativePath);
    const response = await page.request.get(url + "/" + item.relativePath);
    assert.equal(response.headers()["content-type"], "image/png");
    const bytes = await response.body();
    assert.equal(bytes.length, item.size);
    const png = PNG.sync.read(bytes);
    assert.deepEqual([png.width, png.height], [96, 64]);
    assert.equal(png.data[4 * (8 * png.width + 8) + 3], 0);
    assert.equal(png.data[4 * (8 * png.width + 80) + 3], 255);
  }
  for (const invalid of [fixture("rgb.avif", "fake.heic"), fixture("rgb.heic", "fake.png")]) {
    const result = await submitFiles(page, "#videoOverlayInput", invalid, overlay, 400);
    assert.equal(result.code, "invalid_image");
  }
  assert.equal((await (await page.request.get(url + "/video-overlay-templates")).json()).length, 3);
  assert(!fs.readdirSync(path.join(storage, "data")).some(name => name.includes(".upload.")));
  assert.deepEqual(errors, []);
  console.log("AVIF/HEIC selection, drop, paste, crop, batch rollback and RGBA overlays passed.");
}).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
