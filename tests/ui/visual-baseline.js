const fs = require("fs");
const path = require("path");

const root = process.env.JMAKA_UI_ARTIFACTS || path.join(__dirname, "artifacts");
const SRC_DIR = path.resolve(root, "ui-matrix");
const BASELINE_DIR = path.resolve(root, "baseline");

function ensureDir(dir) {
  fs.mkdirSync(dir, { recursive: true });
}

function main() {
  ensureDir(BASELINE_DIR);
  const files = fs.readdirSync(SRC_DIR).filter((name) => name.endsWith(".png"));
  if (!files.length) throw new Error("Run npm run matrix before creating a baseline.");
  for (const file of files) {
    const src = path.join(SRC_DIR, file);
    const dst = path.join(BASELINE_DIR, file);
    fs.copyFileSync(src, dst);
  }
  console.log(`Baseline updated: ${files.length} files -> ${BASELINE_DIR}`);
}

main();

