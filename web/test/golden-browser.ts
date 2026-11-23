// Runs the golden suite in a browser page; scripts/browser-golden.mjs serves the vectors and reads the result.
import { run } from "./golden.js";

const get = async (path: string) => (await fetch(`/golden/${path}`)).json();
const results = await run({
  keys: await get("keys-v1.json"),
  sharing: await get("sharing-v1.json"),
  names: await get("names-v1.json"),
  manifest: await get("manifest-v1.json"),
  envelope: await get("chunk-envelope-v1.json"),
});
(globalThis as unknown as { goldenResults: unknown }).goldenResults = results;
document.body.textContent = results.map((r) => `${r.ok ? "pass" : "FAIL"} ${r.name} ${r.error ?? ""}`).join("\n");
