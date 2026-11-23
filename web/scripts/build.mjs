// Bundles the web client (esbuild, nothing else) into src/DataSynx.Web/wwwroot, and the test entry points into dist/.
import { build } from "esbuild";
import { copyFile, mkdir } from "node:fs/promises";

const out = new URL("../../src/DataSynx.Web/wwwroot/", import.meta.url).pathname;
const common = { bundle: true, format: "esm", target: "es2022", logLevel: "warning" };
await build({ ...common, sourcemap: true, entryPoints: { "test/golden-node": "test/golden-node.ts", "test/unit-node": "test/unit-node.ts", "test/viewer-e2e": "test/viewer-e2e.ts", "test/admin-e2e": "test/admin-e2e.ts" }, external: ["playwright"], outdir: "dist", platform: "node", outExtension: { ".js": ".mjs" } });
await build({ ...common, sourcemap: true, minify: true, entryPoints: { "test/golden-browser": "test/golden-browser.ts", "test/bench-browser": "test/bench-browser.ts" }, outdir: "dist", platform: "browser" });
await build({ ...common, minify: true, entryPoints: { "app/viewer": "src/viewer/main.ts", "app/admin": "src/admin/main.ts" }, outdir: out, platform: "browser" });
await build({ ...common, minify: true, format: "iife", entryPoints: { sw: "src/viewer/sw.ts" }, outdir: out, platform: "browser" });
await mkdir(`${out}app`, { recursive: true });
await copyFile("static/viewer.css", `${out}app/viewer.css`);
await copyFile("static/link.html", `${out}link.html`);
await copyFile("static/admin.css", `${out}app/admin.css`);
await copyFile("static/admin.html", `${out}admin.html`);
