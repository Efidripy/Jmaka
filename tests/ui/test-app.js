const { spawn } = require("node:child_process");
const { once } = require("node:events");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { chromium } = require("playwright");
const { PNG } = require("pngjs");

function quadrantImage(width, height, index) {
  const png = new PNG({ width, height });
  const colors = [0xe04040ff, 0x26b875ff, 0x336ee0ff, 0xffc040ff];
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      const corner = (x >= width / 2 ? 1 : 0) + (y >= height / 2 ? 2 : 0);
      png.data.writeUInt32BE(colors[(corner + index) % 4], (y * width + x) * 4);
    }
  }
  return PNG.sync.write(png);
}

async function seedImages(url) {
  const form = new FormData();
  const sizes = [[360, 540], [480, 480], [800, 360], [640, 400]];
  sizes.forEach(([w, h], i) => {
    const bytes = quadrantImage(w, h, sizes.length - i - 1);
    form.append("files", new Blob([bytes], { type: "image/png" }), `image-${w}x${h}.png`);
  });
  const response = await fetch(url + "/upload", { method: "POST", body: form });
  if (!response.ok) throw new Error(`Fixture upload failed: ${response.status} ${await response.text()}`);
  return response.json();
}

// Никогда не загружаем тестовые фото в работающий пользовательский экземпляр.
async function withTestApp(run, basePath = "") {
  const storage = fs.mkdtempSync(path.join(os.tmpdir(), "jmaka-ui-"));
  const app = spawn("dotnet", ["bin/Release/net10.0/Jmaka.Api.dll", "--urls", "http://127.0.0.1:0"], {
    cwd: path.resolve(__dirname, "../../src/Jmaka.Api"),
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: "Development", JMAKA_STORAGE_ROOT: storage, JMAKA_BASE_PATH: basePath || "/" },
    windowsHide: true,
  });
  let browser;
  let timeout;
  try {
    const url = await new Promise((resolve, reject) => {
      let output = "";
      timeout = setTimeout(() => reject(new Error("Timed out starting Jmaka")), 45000);
      app.on("error", reject);
      app.on("exit", code => reject(new Error(`Jmaka exited (${code}). Run dotnet build -c Release.\n${output}`)));
      const read = chunk => {
        output = (output + chunk).slice(-4096);
        const address = output.match(/http:\/\/127\.0\.0\.1:\d+(?=\s)/);
        if (address) resolve(address[0] + basePath);
      };
      app.stdout.on("data", read);
      app.stderr.on("data", read);
    });
    clearTimeout(timeout);
    const images = await seedImages(url);
    const channel = fs.existsSync(chromium.executablePath()) ? undefined : "chrome";
    browser = await chromium.launch({ channel });
    await run({ browser, url, images, storage });
  } finally {
    clearTimeout(timeout);
    await browser?.close();
    if (app.pid && app.exitCode === null && app.signalCode === null) {
      const stopped = once(app, "exit");
      app.kill();
      await stopped;
    }
    fs.rmSync(storage, { recursive: true, force: true, maxRetries: 3 });
  }
}

module.exports = { withTestApp };
