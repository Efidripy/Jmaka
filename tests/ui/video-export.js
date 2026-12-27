const assert = require("node:assert/strict");
const { execFileSync } = require("node:child_process");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const { setTimeout: delay } = require("node:timers/promises");
const { withTestApp } = require("./test-app");

const options = { windowsHide: true, timeout: 20000 };
const ffmpeg = (...args) => execFileSync("ffmpeg", ["-nostdin", "-v", "error", ...args], options);
const stripes = ["FF0000", "FFFF00", "FF00FF", "00FF00", "00FFFF", "0000FF", "FFFFFF", "FF8000", "00A040"];

function makeSources(storage) {
  // A has nine horizontal bands, a left-edge marker and three distinct one-second scenes.
  const scene = [
    "color=black:s=162x288:r=24:d=3",
    ...stripes.map((rgb, i) => `drawbox=y=${i * 32}:w=iw:h=32:c=0x${rgb}:t=fill`),
    "drawbox=w=iw:h=ih:c=white:t=fill:enable='between(t,1,2)'",
    "drawbox=w=iw:h=ih:c=cyan:t=fill:enable='gte(t,2)'",
    "drawbox=w=24:h=ih:c=white:t=fill",
  ].join(",");
  const video = ["-c:v", "libx264", "-threads", "1", "-pix_fmt", "yuv420p"];
  ffmpeg("-f", "lavfi", "-i", scene,
    "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3", "-f", "lavfi", "-i", "sine=f=880:r=48000:d=3",
    "-map", "0:v", "-map", "1:a", "-map", "2:a", ...video, "-c:a", "aac", path.join(storage, "a.mp4"));
  ffmpeg("-f", "lavfi", "-i", "color=lime:s=162x288:r=24:d=2,drawbox=y=144:w=iw:h=144:c=magenta:t=fill",
    ...video, path.join(storage, "b.mp4"));
  ffmpeg("-f", "lavfi", "-i", "color=blue:s=200x100", "-frames:v", "1", "-threads", "1", path.join(storage, "band.png"));
}

async function completed(response) {
  assert.equal(response.status, 202, await response.text());
  const location = response.headers.get("location");
  assert(location, "Missing status URL");
  const endpoint = new URL(location, response.url);
  const deadline = Date.now() + 90000;
  while (Date.now() < deadline) {
    await delay(400);
    const status = await fetch(endpoint, { signal: AbortSignal.timeout(10000) });
    assert.equal(status.status, 200);
    const job = await status.json();
    if ([0, 1, "QUEUED", "RUNNING"].includes(job.status)) continue;
    assert([2, "SUCCEEDED"].includes(job.status), JSON.stringify(job));
    return job;
  }
  assert.fail("Timed out waiting for " + endpoint.pathname);
}

function frame(file, time) {
  const pixels = ffmpeg("-ss", String(time), "-i", file, "-frames:v", "1", "-vf", "scale=72:72:flags=neighbor",
    "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1");
  assert.equal(pixels.length, 72 * 72 * 3);
  return (x, y, rgb) => {
    const index = (Math.floor(y * 72) * 72 + Math.floor(x * 72)) * 3;
    const actual = pixels.subarray(index, index + 3);
    assert(Buffer.from(rgb, "hex").every((c, i) => Math.abs(c - actual[i]) < 36),
      `t=${time} (${x},${y}): expected ${rgb}, got ${actual.toString("hex")}`);
  };
}

function checkTone(file, time, hz) {
  const pcm = ffmpeg("-ss", String(time), "-i", file, "-t", "0.25", "-ac", "1", "-ar", "8000", "-f", "s16le", "pipe:1");
  assert(pcm.length >= 3800, "Missing audio samples at " + time);
  let peak = 0, crossings = 0, previous = 0;
  for (let i = 0; i < pcm.length; i += 2) {
    const sample = pcm.readInt16LE(i);
    if (sample > 0 && previous <= 0) crossings++;
    peak = Math.max(peak, Math.abs(sample));
    previous = sample;
  }
  const frequency = crossings * 16000 / pcm.length;
  assert(hz ? peak > 500 && Math.abs(frequency - hz) < 20 : peak < 80,
    `t=${time}: expected ${hz} Hz, got ${frequency} Hz, peak ${peak}`);
}

test("Video exports match the chosen clips, framing and audio", async t => withTestApp(async ({ url, storage }) => {
  makeSources(storage);
  async function upload(name) {
    const form = new FormData();
    form.append("file", new Blob([fs.readFileSync(path.join(storage, name))]), name);
    const route = name.endsWith(".png") ? "upload-video-overlay-template" : "upload-video";
    const response = await fetch(url + "/" + route, { method: "POST", body: form });
    if (route === "upload-video") return (await completed(response)).storedName;
    assert.equal(response.status, 200);
    return (await response.json()).relativePath;
  }
  const a = { storedName: await upload("a.mp4"), audioTrack: 1 };
  const b = { storedName: await upload("b.mp4"), offsetY: 1 };
  const overlay = await upload("band.png");
  const post = (route, payload) => fetch(url + "/" + route, {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(payload),
    signal: AbortSignal.timeout(30000),
  });
  const request = (sourceClips, extra) => ({
    storedName: sourceClips[0].storedName, sourceStoredNames: sourceClips.map(c => c.storedName), sourceClips,
    outputWidth: 1280, outputAspectRatio: 16 / 9, encodingMode: "BALANCED", targetSizeMb: 1, ...extra,
  });
  async function plan(payload) {
    const response = await post("video-plan", payload);
    assert.equal(response.status, 200);
    return response.json();
  }

  async function render(payload, seconds, audioCount) {
    const job = await completed(await post("video-process", payload));
    const file = path.join(storage, job.relativeOutputPath);
    assert(fs.statSync(file).size <= payload.targetSizeMb * 1024 * 1024, "Output exceeds byte budget");
    const { streams, format } = JSON.parse(execFileSync("ffprobe",
      ["-v", "error", "-show_streams", "-show_format", "-of", "json", file], options));
    const video = streams.find(stream => stream.codec_type === "video");
    assert(Math.abs(Number(format.duration) - seconds) < 0.15, `duration ${format.duration}, expected ${seconds}`);
    assert(Math.abs(video.width / video.height - payload.outputAspectRatio) < 0.01,
      `${video.width}x${video.height}, expected aspect ${payload.outputAspectRatio}`);
    assert.equal(streams.filter(stream => stream.codec_type === "audio").length, audioCount);
    return { file, video };
  }

  await t.test("top of A and bottom of B survive the same export", async () => {
    const { file } = await render(request([{ ...a, offsetY: 0, audioTrack: 0, trimEndSec: 1 }, b]), 3, 1);
    frame(file, 0.5)(0.5, 0.5, "FFFF00");
    frame(file, 1.5)(0.5, 0.1, "FF00FF");
    checkTone(file, 0.25, 440);
    checkTone(file, 1.5, 0);
  });

  await t.test("uncut portrait preserves all rows and only the selected audio track", async () => {
    const { file } = await render(request([a], { outputAspectRatio: 9 / 16 }), 3, 1);
    const pixel = frame(file, 0.4);
    stripes.forEach((rgb, i) => pixel(0.5, (i + 0.5) / 9, rgb));
    checkTone(file, 0.4, 880);
  });

  await t.test("flip, clockwise rotation, zoom and 2:1 template in a square output", async () => {
    const clip = { ...a, trimEndSec: 1, flipH: true, rotateDeg: 90, offsetX: 1, offsetY: 1, zoom: 1.5 };
    const { file } = await render(request([clip], { outputAspectRatio: 1, overlayTemplateRelativePath: overlay, muteAudio: true }), 1, 0);
    const pixel = frame(file, 0.4);
    pixel(0.2, 0.12, "FF00FF");
    pixel(0.84, 0.12, "FF0000");
    pixel(0.5, 0.5, "0000FF");
    pixel(0.2, 0.9, "FFFFFF");
  });

  await t.test("two cuts at 2x, then silent video at 0.5x", async () => {
    const segments = [{ startSec: 0, endSec: 1 }, { startSec: 2, endSec: 3 }];
    const { file } = await render(request([{ ...a, segments, offsetY: 0, speed: 2 }, { ...b, trimEndSec: 1.5, speed: 0.5 }]), 4, 1);
    frame(file, 0.25)(0.5, 0.5, "FFFF00");
    frame(file, 0.75)(0.5, 0.5, "00FFFF");
    frame(file, 1.4)(0.5, 0.1, "FF00FF");
    checkTone(file, 0.1, 880);
    checkTone(file, 0.6, 880);
    checkTone(file, 3.2, 0);
  });

  await t.test("Vidcov mutes the selected track and matches its plan", async () => {
    const payload = request([a], { encodingMode: "VIDCOV", outputWidth: 720, targetSizeMb: 1.5 });
    const { video } = await render(payload, 3, 0);
    const { width, height, fps } = await plan(payload);
    assert.deepEqual([video.width, video.height], [width, height]);
    assert.equal(Math.max(width, height), 720);
    const [n, d] = video.avg_frame_rate.split("/").map(Number);
    assert.equal(n / d, fps);
  });

  await t.test("per-clip mute removes audio and missing tracks are reported", async () => {
    await render(request([{ ...a, audioTrack: -1, trimEndSec: 1 }]), 1, 0);
    const info = await plan(request([{ ...a, audioTrack: 2 }]));
    assert.equal(info.canExport, false);
    assert.equal(info.error, "video_audio_track_unavailable");
  });

  await t.test("impossible budget is rejected before queueing", async () => {
    const payload = request([{ ...a, speed: 0.25 }], { targetSizeMb: 0.1 });
    const info = await plan(payload);
    assert.equal(info.canExport, false);
    assert.equal(info.error, "video_size_limit_too_small");
    const response = await post("video-process", payload);
    assert.equal(response.status, 422);
    assert.equal((await response.json()).code, info.error);
  });

  await t.test("invalid aspect ratio cannot be queued", async () => {
    assert.equal((await post("video-process", request([a], { outputAspectRatio: 0.01 }))).status, 400);
  });
}));
