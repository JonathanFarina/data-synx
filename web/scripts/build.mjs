// Bundles the web client and its test entry points with esbuild (no other build tooling).
import { build } from "esbuild";

const common = { bundle: true, format: "esm", target: "es2022", sourcemap: true, logLevel: "warning" };
await build({ ...common, entryPoints: { "test/golden-node": "test/golden-node.ts", "test/unit-node": "test/unit-node.ts" }, outdir: "dist", platform: "node", outExtension: { ".js": ".mjs" } });
await build({ ...common, entryPoints: { "test/golden-browser": "test/golden-browser.ts", "test/bench-browser": "test/bench-browser.ts" }, outdir: "dist", platform: "browser", minify: true });
