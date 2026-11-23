// Runs the golden suite and the throughput bench in real browsers through Playwright.
// Usage: node scripts/browser-golden.mjs [chromium] [firefox] [webkit] [msedge]   (default: chromium)
// Playwright comes from the environment (preinstalled locally; `npx playwright install` in CI), not package.json.
import { createServer } from "node:http";
import { readFile, stat } from "node:fs/promises";
import { createRequire } from "node:module";
import { extname, join, normalize } from "node:path";

const require = createRequire(import.meta.url);
const { chromium, firefox, webkit } = require(process.env.DSX_PLAYWRIGHT ?? "playwright");
const here = new URL("..", import.meta.url).pathname;
const golden = {
  "keys-v1.json": "../tests/DataSynx.Keys.Tests/golden/keys-v1.json",
  "sharing-v1.json": "../tests/DataSynx.Keys.Tests/golden/sharing-v1.json",
  "names-v1.json": "../tests/DataSynx.Core.Tests/golden/names-v1.json",
  "manifest-v1.json": "../tests/DataSynx.Core.Tests/golden/manifest-v1.json",
  "chunk-envelope-v1.json": "../tests/DataSynx.Core.Tests/golden/chunk-envelope-v1.json",
};
const types = { ".js": "text/javascript", ".json": "application/json", ".html": "text/html", ".map": "application/json" };
const page = (script) => `<!doctype html><meta charset="utf-8"><title>${script}</title><body>running</body><script type="module" src="/dist/test/${script}.js"></script>`;

const server = createServer(async (req, res) => {
  const path = new URL(req.url, "http://x").pathname;
  try {
    let file;
    if (path.startsWith("/golden/") && golden[path.slice(8)]) {
      file = join(here, golden[path.slice(8)]);
    } else if (path === "/golden.html" || path === "/bench.html") {
      res.writeHead(200, { "content-type": "text/html" }).end(page(path === "/golden.html" ? "golden-browser" : "bench-browser"));
      return;
    } else if (path.startsWith("/dist/")) {
      file = join(here, normalize(path).replace(/^(\.\.[/\\])+/, ""));
    }
    if (!file || !(await stat(file)).isFile()) {
      throw new Error("not found");
    }
    res.writeHead(200, { "content-type": types[extname(file)] ?? "application/octet-stream" }).end(await readFile(file));
  } catch {
    res.writeHead(404).end();
  }
});
await new Promise((ok) => server.listen(0, "127.0.0.1", ok));
const base = `http://127.0.0.1:${server.address().port}`;

const engines = { chromium: [chromium, {}], firefox: [firefox, {}], webkit: [webkit, {}], msedge: [chromium, { channel: "msedge" }] };
const wanted = process.argv.slice(2).length ? process.argv.slice(2) : ["chromium"];
let failed = 0;
for (const name of wanted) {
  const [type, options] = engines[name] ?? [];
  if (!type) {
    throw new Error(`Unknown browser ${name}`);
  }
  const browser = await type.launch(options);
  try {
    const tab = await browser.newPage();
    tab.on("pageerror", (e) => console.log(`${name}: page error: ${e.message}`));
    await tab.goto(`${base}/golden.html`);
    const results = await tab.waitForFunction(() => globalThis.goldenResults, null, { timeout: 120_000 }).then((h) => h.jsonValue());
    const bad = results.filter((r) => !r.ok);
    failed += bad.length;
    for (const r of bad) {
      console.log(`${name}: FAIL ${r.name}: ${r.error}`);
    }
    await tab.goto(`${base}/bench.html`);
    const bench = await tab.waitForFunction(() => globalThis.benchResults, null, { timeout: 120_000 }).then((h) => h.jsonValue());
    console.log(`${name} ${browser.version()}: golden ${results.length - bad.length}/${results.length}; ${JSON.stringify(bench)}`);
  } finally {
    await browser.close();
  }
}
server.close();
process.exitCode = failed === 0 ? 0 : 1;
