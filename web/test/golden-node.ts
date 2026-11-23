// Runs the golden suite under Node (WebCrypto is built in).
import { readFileSync } from "node:fs";
import { run } from "./golden.js";

const root = new URL("../../../tests/", import.meta.url);
const load = (path: string) => JSON.parse(readFileSync(new URL(path, root), "utf8"));
const results = await run({
  keys: load("DataSynx.Keys.Tests/golden/keys-v1.json"),
  sharing: load("DataSynx.Keys.Tests/golden/sharing-v1.json"),
  names: load("DataSynx.Core.Tests/golden/names-v1.json"),
  manifest: load("DataSynx.Core.Tests/golden/manifest-v1.json"),
  envelope: load("DataSynx.Core.Tests/golden/chunk-envelope-v1.json"),
});
for (const r of results) {
  console.log(`${r.ok ? "pass" : "FAIL"}  ${r.name}${r.error ? `: ${r.error}` : ""}`);
}
const failed = results.filter((r) => !r.ok).length;
console.log(`golden: ${results.length - failed} passed, ${failed} failed`);
process.exitCode = failed === 0 && results.length > 0 ? 0 : 1;
