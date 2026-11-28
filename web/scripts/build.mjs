// Bundles the web client (esbuild, nothing else) into src/DataSynx.Web/wwwroot, and the test entry points into dist/.
// Then (F-7.4) every page gets Subresource Integrity for its script and stylesheet, and asset-hashes.json lists the
// SHA-256 of every file served, which a release publishes and the web host checks at startup.
import { build } from "esbuild";
import { createHash } from "node:crypto";
import { copyFile, mkdir, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { join, relative } from "node:path";

const out = new URL("../../src/DataSynx.Web/wwwroot/", import.meta.url).pathname;
const common = { bundle: true, format: "esm", target: "es2022", logLevel: "warning" };
await build({ ...common, sourcemap: true, entryPoints: { "test/golden-node": "test/golden-node.ts", "test/unit-node": "test/unit-node.ts", "test/viewer-e2e": "test/viewer-e2e.ts", "test/admin-e2e": "test/admin-e2e.ts", "test/verify-e2e": "test/verify-e2e.ts" }, external: ["playwright"], outdir: "dist", platform: "node", outExtension: { ".js": ".mjs" } });
await build({ ...common, sourcemap: true, minify: true, entryPoints: { "test/golden-browser": "test/golden-browser.ts", "test/bench-browser": "test/bench-browser.ts" }, outdir: "dist", platform: "browser" });
await rm(out, { recursive: true, force: true });
await build({ ...common, minify: true, entryPoints: { "app/viewer": "src/viewer/main.ts", "app/admin": "src/admin/main.ts", "app/verify": "src/verify/main.ts" }, outdir: out, platform: "browser" });
await build({ ...common, minify: true, format: "iife", entryPoints: { sw: "src/viewer/sw.ts" }, outdir: out, platform: "browser" });
await mkdir(`${out}app`, { recursive: true });
await copyFile("static/viewer.css", `${out}app/viewer.css`);
await copyFile("static/admin.css", `${out}app/admin.css`);
await copyFile("static/verify.css", `${out}app/verify.css`);

/** A page with an integrity attribute on each of its /app/ scripts and stylesheets. */
async function withIntegrity(page) {
  const html = await readFile(`static/${page}`, "utf8");
  const tagged = await Promise.all([...html.matchAll(/(src|href)="(\/app\/[^"]+)"/g)].map(async (m) => [m[0], m[1], m[2], createHash("sha384").update(await readFile(join(out, m[2]))).digest("base64")]));
  let result = html;
  for (const [whole, attr, path, digest] of tagged) {
    result = result.replace(whole, `${attr}="${path}" integrity="sha384-${digest}"`);
  }
  if (tagged.length === 0) {
    throw new Error(`${page} loads nothing from /app/`);
  }
  await writeFile(join(out, page), result);
}
await withIntegrity("link.html");
await withIntegrity("admin.html");
await withIntegrity("verify.html");

async function files(dir) {
  const all = [];
  for (const e of await readdir(dir, { withFileTypes: true })) {
    const p = join(dir, e.name);
    all.push(...(e.isDirectory() ? await files(p) : [p]));
  }
  return all;
}
const hashes = {};
for (const f of (await files(out)).sort()) {
  hashes[relative(out, f).split("\\").join("/")] = createHash("sha256").update(await readFile(f)).digest("hex");
}
await writeFile(join(out, "asset-hashes.json"), JSON.stringify({ algorithm: "sha256", files: hashes }, null, 2) + "\n");
