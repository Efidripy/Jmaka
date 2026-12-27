const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const { PNG } = require("pngjs");
const { withTestApp } = require("./test-app");

function ffmpeg(...args) {
  return execFileSync("ffmpeg", ["-v", "error", ...args], { windowsHide: true, timeout: 20000 });
}

// Asymmetric, static bands expose both a shifted crop and a second 16:9 crop.
function makeVideo(storage, name, reverse) {
  const png = new PNG({ width: 180, height: 320 });
  const colors = [0xce1457ff, 0xf88533ff, 0xe9c317ff, 0x04a07bff, 0x2889deff,
    0x4c46c8ff, 0x9032caff, 0x199bbcff, 0x65b543ff];
  for (let y = 0; y < png.height; y++) {
    for (let x = 0; x < png.width; x++) {
      const row = Math.floor(y / png.height * colors.length);
      const color = x < 20 ? 0xfafafaff : colors[reverse ? 8 - row : row];
      png.data.writeUInt32BE(color, 4 * (y * png.width + x));
    }
  }
  const file = path.join(storage, name);
  fs.writeFileSync(file + ".png", PNG.sync.write(png));
  ffmpeg("-loop", "1", "-i", file + ".png", "-t", "1", "-r", "24", "-threads", "1",
    "-pix_fmt", "yuv420p", "-c:v", "libx264", file);
  return file;
}

function compare(preview, file, seconds) {
  const { width, height, data } = PNG.sync.read(preview);
  const bytes = ffmpeg("-ss", String(seconds), "-i", file, "-frames:v", "1",
    "-vf", `scale=${width}:${height}`, "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1");
  assert.equal(bytes.length, width * height * 3);
  let error = 0;
  let samples = 0;
  for (let y = 4; y < height - 4; y += 2) {
    for (let x = 4; x < width - 4; x += 2) {
      const pixel = y * width + x;
      for (let channel = 0; channel < 3; channel++) {
        error += Math.abs(data[4 * pixel + channel] - bytes[3 * pixel + channel]);
        samples++;
      }
    }
  }
  assert(samples > 0 && error / samples < 10, `Preview vs MP4 at ${seconds}s: ${error / samples}`);
}

withTestApp(async ({ browser, url, storage }) => {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(20000);
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  const stage = page.locator(".video-preview-stage");
  const player = page.locator("#videoEditPreview");
  const ready = () => page.waitForFunction(() => {
    const video = document.querySelector("#videoEditPreview");
    return !video.seeking && video.readyState >= 2 && !document.querySelector("#videoResetClip").disabled;
  });
  const select = async index => {
    await page.locator(".timeline-clip-open").nth(index).click();
    await ready();
  };
  const upload = async (name, reverse) => {
    await page.setInputFiles("#videoUploadInput", makeVideo(storage, name, reverse));
    await page.waitForFunction(name => document.querySelector("#videoContext").textContent.includes(name), name);
    if (reverse) await page.click("#videoAddPreview");
    await ready();
  };
  const pan = async direction => {
    const { x, y, width, height } = await stage.boundingBox();
    await page.mouse.move(x + width / 2, y + height / 2);
    await page.mouse.down();
    await page.mouse.move(x + width / 2, y + height / 2 + direction * height * 2, { steps: 8 });
    await page.mouse.up();
  };
  const render = async () => {
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith("/video-process")),
      page.click("#videoEditSave"),
    ]);
    assert.equal(response.status(), 202, await response.text());
    await page.waitForFunction(() => {
      const v = document.querySelector("#videoEditPreview");
      return v.currentSrc.includes("video-out/") && v.readyState >= 2 && !v.seeking;
    });
    const output = await player.evaluate(v => new URL(v.currentSrc).pathname.split("/").pop());
    return { body: response.request().postDataJSON(), file: path.join(storage, "video-out", output) };
  };

  await page.goto(url);
  await page.click("#videoEditToolBtn");
  await upload("A.mp4", false);
  await pan(1);
  const top = await stage.screenshot();
  await page.click("#videoModeVidcov");
  await pan(-1);
  await page.click('[data-size-limit="10mb"]');
  await page.click('[data-tool="rotate"]');
  await page.click("#videoRotateCw");
  await page.click("#videoRotateCcw");
  await page.setViewportSize({ width: 1024, height: 768 });
  const resized = await stage.screenshot();
  await page.setViewportSize({ width: 1440, height: 900 });
  await upload("B.mp4", true);
  await pan(-1);
  const bottom = await stage.screenshot();
  const first = await render();
  assert.deepEqual(first.body.sourceClips.map(c => c.offsetY), [0, 1]);
  compare(top, first.file, 0.3);
  compare(resized, first.file, 0.3);
  compare(bottom, first.file, 1.3);
  await select(0);
  const second = await render();
  assert.deepEqual(first.body, second.body, "Selecting a different clip changed the export");
  compare(top, second.file, 0.3);
  compare(bottom, second.file, 1.3);

  await select(0);
  await page.click('[data-tool="crop"]');
  await page.click('[data-crop-ratio="9:16"]');
  await page.click('[data-tool="trim"]');
  const portrait = await stage.screenshot();
  const phone = await render();
  compare(portrait, phone.file, 0.3);
  compare(await stage.screenshot(), phone.file, 0.3);
  assert.equal(await player.evaluate(v => getComputedStyle(v).objectFit), "contain");

  await select(0);
  await page.click('[data-tool="crop"]');
  const corner = await page.locator("#videoCropRect .br").boundingBox();
  await page.mouse.move(corner.x + 5, corner.y + 5);
  await page.mouse.down();
  await page.mouse.move(corner.x - 20, corner.y - 20, { steps: 5 });
  await page.mouse.up();
  assert.equal(await page.locator(".video-crop-ratio-btn.is-active").count(), 0);
  await page.click('[data-tool="trim"]');
  const free = await stage.screenshot();
  const custom = await render();
  compare(free, custom.file, 0.3);
  assert.deepEqual(errors, []);
  console.log("Preview pixels match decoded MP4 after pan, mode, rotation, resize, clip selection, portrait and custom crop.");
}).catch(error => {
  console.error(error);
  process.exitCode = 1;
});
