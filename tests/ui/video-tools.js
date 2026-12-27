const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const path = require("node:path");
const { withTestApp } = require("./test-app");

async function checkTiffRejection(page, url) {
  const buffer = execFileSync("ffmpeg", [
    "-v", "error", "-f", "lavfi", "-i", "color=c=red:size=32x24",
    "-frames:v", "1", "-threads", "1", "-c:v", "tiff", "-f", "image2pipe", "pipe:1",
  ], { windowsHide: true, timeout: 15000 });
  const fakeJpeg = { name: "photo.jpg", mimeType: "image/jpeg", buffer };
  for (const [endpoint, field] of [["upload", "files"], ["upload-video-overlay-template", "file"]]) {
    const response = await page.request.post(url + "/" + endpoint, { multipart: { [field]: fakeJpeg } });
    assert.equal(response.status(), 400, endpoint);
  }
  assert.equal((await (await fetch(url + "/history")).json()).length, 4);
  assert.deepEqual(await (await fetch(url + "/video-overlay-templates")).json(), []);
}

async function checkUpload(page, storage, name, size, count) {
  const file = path.join(storage, name);
  const audio = count === 1 ? [
    "-f", "lavfi", "-i", "sine=f=440:d=4", "-f", "lavfi", "-i", "sine=f=880:d=4",
    "-map", "0:v", "-map", "1:a", "-map", "2:a", "-c:a", "aac",
  ] : [];
  execFileSync("ffmpeg", [
    "-v", "error", "-f", "lavfi", "-i", `testsrc2=size=${size}:rate=24:duration=${count === 1 ? 4 : 2}`,
    ...audio, "-c:v", "libx264", "-threads", "1", "-pix_fmt", "yuv420p", file,
  ], { windowsHide: true, timeout: 15000 });
  const [response] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/upload-video")),
    page.setInputFiles("#videoUploadInput", file),
  ]);
  assert.equal(response.status(), 202, await response.text());
  await page.waitForFunction(count =>
    document.querySelectorAll("#videoOriginalsList .video-list-item").length === count &&
    !document.querySelector("#videoUploadBtn").disabled &&
    document.querySelector("#videoEditPreview").readyState >= 2, count);
}

async function drag(page, handle, fraction, steps) {
  const width = (await page.locator("#videoTimelineSegments").boundingBox()).width;
  const rect = await handle.boundingBox();
  const x = rect.x + rect.width / 2;
  const y = rect.y + rect.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x + fraction * width, y, { steps });
  await page.mouse.up();
}

async function checkTimeline(page) {
  const strip = page.locator("#videoTimelineSegments");
  const segments = strip.locator(".timeline-selection");
  const split = async fraction => {
    const rect = await strip.boundingBox();
    await page.mouse.click(rect.x + rect.width * fraction, rect.y + 20);
    await page.click("#videoSplitSegment");
  };
  await page.click("#videoTimelineZoomIn");
  await page.click("#videoTimelineZoomIn");
  assert.equal(await strip.locator(".timeline-handle").count(), 0, "Hidden boundaries should not have handles");
  await strip.click({ position: { x: 2, y: 20 } });
  await page.click("#videoTimelineZoomFit");
  await strip.locator(".start").click();
  assert.equal(await page.textContent("#videoTrimStartLabel"), "00:00.0");
  assert(await page.isDisabled("#videoAddSegment"));
  for (const steps of [1, 10, 20]) {
    await page.click("#videoResetClip");
    await split(0.5);
    await drag(page, segments.nth(0).locator(".end"), 0.1, steps);
    assert.equal(await segments.count(), 2);
    assert.equal(await page.textContent("#videoTrimEndLabel"), "00:02.0");
    assert.match(await page.textContent("#videoEditSave"), /00:04\.0$/);
  }
  await split(0.75);
  assert.equal(await segments.count(), 3);
  await page.click("#videoRemoveSegment");
  assert.equal(await segments.count(), 2);
  await page.click("#videoAddSegment");
  assert.equal(await segments.count(), 3);
  await page.click("#videoResetClip");
  await split(0.5);
  await drag(page, segments.first().locator(".end"), -0.25, 10);
  await drag(page, segments.last().locator(".start"), 0.25, 10);
  assert.equal(await page.textContent(".timeline-clip-duration"), "00:02.0");
}

async function selectClip(page, index) {
  await page.locator(".timeline-clip-open").nth(index).click();
  await page.waitForSelector("#videoResetClip:enabled");
}

async function checkScrubbing(page) {
  await page.click("#videoPlayMontage");
  const bar = page.locator("#videoMontageScrub");
  await bar.waitFor();
  const { x, y, width, height } = await bar.boundingBox();
  await page.mouse.move(x + width * 0.1, y + height / 2);
  await page.mouse.down();
  await page.mouse.move(x + width * 0.65, y + height / 2, { steps: 18 });
  await page.mouse.up();
  await page.waitForFunction(() => {
    const player = document.querySelector("#videoEditPreview");
    return !player.paused && document.querySelector("#videoContext").textContent.includes("two.mp4");
  });
  await page.click("#videoReturnToEdit");
}

async function checkMobileAddMenu(browser, url) {
  const phone = await browser.newPage({ viewport: { width: 320, height: 720 }, hasTouch: true, isMobile: true });
  await phone.goto(url);
  await phone.tap("#videoEditToolBtn");
  await phone.locator("#videoOriginalsList .video-list-meta").filter({ hasText: "two.mp4" }).tap();
  await phone.waitForSelector("#videoResetClip:enabled");
  await phone.tap('[data-tool="crop"]');
  await phone.tap("#videoTimelineAddBtn");
  for (const [width, height] of [[320, 720], [720, 320], [390, 844]]) {
    await phone.setViewportSize({ width, height });
    await phone.waitForFunction(() => {
      const rows = [...document.querySelectorAll("#videoTimelineAddMenu button")];
      return rows.length === 3 && rows.every(row => {
        const r = row.getBoundingClientRect();
        return row.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
      });
    });
  }
  await phone.locator("#videoTimelineAddMenu button").filter({ hasText: "third.mp4" }).tap();
  await phone.waitForSelector('.timeline-clip-open[title="third.mp4"]');
  assert.equal(await phone.locator(".timeline-clip-item").count(), 2);
  await phone.close();
}

withTestApp(async ({ browser, url, storage }) => {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(15000);
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  await checkTiffRejection(page, url);
  await page.goto(url);
  await page.click("#videoEditToolBtn");
  await checkUpload(page, storage, "one.mov", "320x180", 1);
  assert.equal(await page.getAttribute("#videoOriginalsList a", "download"), "one.mp4");
  await checkTimeline(page);
  await page.click('[data-tool="speed"]');
  await page.locator("#videoSpeedRange").press("End");
  assert.match(await page.textContent("#videoEditSave"), /00:01\.0$/);
  const [track] = await Promise.all([
    page.waitForResponse(r => r.url().includes("/video/audio/")),
    page.selectOption("#videoAudioTrack", "1"),
  ]);
  assert.equal(track.status(), 200);
  const audio = await page.request.get(track.url());
  assert.equal(audio.headers()["content-type"], "audio/mp4");
  assert((await audio.body()).length > 1000);
  await page.click("#videoShowSource");
  await page.waitForSelector("#videoPlayToggle:enabled");
  assert.equal(await page.locator("#videoEditPreview").evaluate(v => v.playbackRate), 1);
  await page.click("#videoReturnToEdit");
  await page.waitForSelector("#videoResetClip:enabled");
  assert.equal(await page.inputValue("#videoSpeedRange"), "2");
  await checkUpload(page, storage, "two.mp4", "240x320", 2);
  assert(await page.isDisabled("#videoRotateCw"));
  assert.equal(await page.locator(".timeline-clip-item").count(), 1);
  await page.click("#videoTimelineAddBtn");
  await page.keyboard.press("Escape");
  assert(await page.isVisible("#videoEditModal"));
  assert(await page.isHidden("#videoTimelineAddMenu"));
  await page.click("#videoTimelineAddBtn");
  await page.click("#videoTimelineAddMenu button:not(:disabled)");
  await page.waitForSelector("#videoResetClip:enabled");
  assert.equal(await page.inputValue("#videoSpeedRange"), "1");
  await page.click('[data-tool="rotate"]');
  await page.click("#videoRotateCcw");
  await page.click('[data-tool="flip"]');
  await page.click("#videoFlipH");
  await page.click('[data-tool="crop"]');
  await page.click('[data-crop-ratio="1:1"]');
  const stage = await page.locator(".video-preview-stage").boundingBox();
  assert(Math.abs(stage.width - stage.height) < 1);
  const [uploaded] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/upload-video-overlay-template")),
    page.setInputFiles("#videoOverlayInput", path.resolve(__dirname, "../Jmaka.Api.Tests/Fixtures/alpha.heic")),
  ]);
  assert.equal(uploaded.status(), 200, await uploaded.text());
  const overlay = await uploaded.json();
  await page.locator("#videoOverlayPreview:not([hidden])").evaluate(img => img.decode());
  assert.match(overlay.relativePath, /\.png$/);
  // Start the seek before the second track is ready. Crossing into B must keep playing.
  await page.route("**/video/audio/**", async route => {
    await new Promise(resolve => setTimeout(resolve, 750));
    await route.continue();
  }, { times: 1 });
  await selectClip(page, 0);
  assert.equal(await page.inputValue("#videoAudioTrack"), "1");
  assert.equal(await page.locator(".timeline-selection").count(), 2);
  await checkScrubbing(page);

  await page.click("#videoPlayMontage");
  await page.waitForFunction(() => {
    const v = document.querySelector("#videoEditPreview");
    return v.currentTime >= 3 && v.playbackRate === 2;
  });
  assert.match(await page.textContent("#videoDuration"), /00:03\.0/);
  await page.waitForFunction(() => document.querySelector("#videoContext").textContent.includes("two.mp4"));
  await page.waitForSelector("#videoResetClip:enabled");

  await checkUpload(page, storage, "third.mp4", "180x320", 3);
  assert(await page.isVisible("#videoAddPreview"));
  assert.match(await page.textContent("#videoEditSave"), /00:03\.0$/);
  const [response] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/video-process")),
    page.click("#videoEditSave"),
  ]);
  assert.equal(response.status(), 202, await response.text());
  const sent = response.request().postDataJSON();
  assert.equal(sent.overlayTemplateRelativePath, overlay.relativePath);
  assert.equal(sent.sourceClips.length, 2);
  assert.equal(sent.sourceClips[0].segments.length, 2);
  assert.equal(sent.sourceClips[0].speed, 2);
  assert.equal(sent.sourceClips[0].audioTrack, 1);
  assert.equal(sent.sourceClips[1].rotateDeg, 270);
  assert.equal(sent.sourceClips[1].flipH, true);
  assert.equal(sent.sourceClips[1].speed, 1);
  assert.equal(sent.outputAspectRatio, 1);
  await page.click("#videoEditClose");
  await page.click("#videoEditToolBtn");
  assert(await page.isDisabled("#videoEditSave"));
  await page.waitForSelector("#videoProcessedList .video-list-item");
  await page.waitForFunction(() => document.querySelector("#videoEditPreview").currentSrc.includes("video-out/"));
  assert(await page.isDisabled("#videoEditSave"));
  assert(await page.isDisabled("#videoRotateCw"));
  const history = await (await fetch(url + "/video-history")).json();
  const output = history.find(item => item.kind === "processed");
  assert(output && Math.abs(output.durationSeconds - 3) < 0.1, JSON.stringify(output));
  const frame = execFileSync("ffmpeg", [
    "-v", "error", "-i", path.join(storage, output.relativePath), "-frames:v", "1",
    "-vf", "scale=32:32:flags=area", "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1",
  ], { windowsHide: true, timeout: 15000 });
  const green = (11 * 32 + 22) * 3;
  assert(frame[green] < 30 && frame[green + 1] > 220 && frame[green + 2] < 30, "Missing HEIC overlay in MP4");
  page.once("dialog", dialog => dialog.accept());
  await page.click("#videoProcessedList .video-list-actions button");
  await page.waitForFunction(() => !document.querySelector("#videoEditPreview").getAttribute("src"));
  assert.equal((await (await fetch(url + "/video-history")).json()).filter(i => i.kind === "processed").length, 0);

  await selectClip(page, 1);
  await page.click("#videoResetClip");
  assert.match(await page.textContent("#videoEditSave"), /00:03\.0$/);
  await page.click("#videoResetBtn");
  assert.match(await page.textContent("#videoEditSave"), /00:06\.0$/);
  await selectClip(page, 0);
  assert.equal(await page.locator(".timeline-selection").count(), 1);
  assert.equal(await page.inputValue("#videoSpeedRange"), "1");
  assert.equal(await page.inputValue("#videoAudioTrack"), "0");
  assert.equal(await page.inputValue("#videoOverlaySelect"), "");
  assert.deepEqual(errors, []);
  await checkMobileAddMenu(browser, url);
  console.log("Video timeline, preview, scoped edits, export, overlay, queue recovery, deletion and TIFF rejection passed.");
}, "/jmaka").catch(error => {
  console.error(error);
  process.exitCode = 1;
});
