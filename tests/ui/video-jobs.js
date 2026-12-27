const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const path = require("node:path");
const { withTestApp } = require("./test-app");

withTestApp(async ({ browser, url, storage }) => {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  page.setDefaultTimeout(20000);
  const errors = [];
  page.on("pageerror", e => errors.push(e.message));
  const source = path.join(storage, "busy.mp4");
  execFileSync("ffmpeg", [
    "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=12:d=60",
    "-c:v", "libx264", "-threads", "1", "-preset", "ultrafast", source,
  ], { windowsHide: true, timeout: 20000 });
  await page.goto(url);
  await page.click("#videoEditToolBtn");
  await page.setInputFiles("#videoUploadInput", source);
  await page.waitForSelector("#videoResetClip:enabled");
  await page.click('[data-tool="speed"]');
  await page.locator("#videoSpeedRange").press("Home");
  await page.click("#videoModeVidcov");
  await page.waitForSelector("#videoPlan.is-error");
  assert(await page.isDisabled("#videoEditSave"));
  await page.click('[data-size-limit="10mb"]');
  await page.waitForSelector("#videoPlan:not(.is-error)");
  const [submitted] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/video-process")),
    page.click("#videoEditSave"),
  ]);
  assert.equal(submitted.status(), 202, await submitted.text());
  const { jobId } = await submitted.json();
  await page.waitForSelector("#videoCancelJob:visible");
  await page.click("#videoEditClose");
  await page.reload();
  const [resumed] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith(`/video/jobs/${jobId}`)),
    page.click("#videoEditToolBtn"),
  ]);
  assert.equal(resumed.status(), 200);
  assert(await page.isDisabled("#videoEditSave"));
  page.once("dialog", dialog => dialog.accept());
  const [deletion] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/delete-video")),
    page.click("#videoOriginalsList .video-list-actions button"),
  ]);
  assert.equal(deletion.status(), 409);
  assert.equal((await deletion.json()).code, "video_in_use");
  await page.waitForSelector('#videoOriginalsList [role="alert"]');
  const [canceled] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith(`/video/jobs/${jobId}/cancel`)),
    page.click("#videoCancelJob"),
  ]);
  assert.equal(canceled.status(), 200);
  await page.waitForSelector("#videoCancelJob", { state: "hidden" });
  const job = await (await fetch(url + `/video/jobs/${jobId}`)).json();
  assert([4, "CANCELED"].includes(job.status));
  assert.equal(job.relativeOutputPath, null);
  const history = await (await fetch(url + "/video-history")).json();
  assert.deepEqual(history.map(x => x.kind), ["upload"]);
  assert.deepEqual(errors, []);
  console.log("Budget warning, job recovery after reload, busy-file feedback and cancellation passed.");
}, "/jmaka").catch(error => {
  console.error(error);
  process.exitCode = 1;
});
