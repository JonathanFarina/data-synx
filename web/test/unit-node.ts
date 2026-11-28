// Unit tests for the web client's own code (Node): the protobuf codec, gRPC-Web framing and the streaming ZIP writer,
// which is checked by Python's zipfile (an independent reader).
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { readdirSync, readFileSync } from "node:fs";
import { mkdtempSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { frame, parseFrames } from "../src/rpc/grpcweb.js";
import { Message, Writer } from "../src/rpc/proto.js";
import { formatBytes, linkIdOf, parseBytes } from "../src/admin/main.js";
import { guidText } from "../src/formats/bytes.js";
import { formatSize, previewKind } from "../src/viewer/main.js";
import { crc32, zipStream } from "../src/viewer/zip.js";
import { messages, outcomeOf, retryable, tokenFrom, verify } from "../src/verify/main.js";

let failed = 0;
let passed = 0;
async function test(name: string, f: () => Promise<void> | void): Promise<void> {
  try {
    await f();
    passed++;
    console.log(`pass  ${name}`);
  } catch (e) {
    failed++;
    console.log(`FAIL  ${name}: ${e instanceof Error ? e.stack : e}`);
  }
}

function eq(a: unknown, b: unknown, what: string): void {
  if (JSON.stringify(a) !== JSON.stringify(b)) {
    throw new Error(`${what}: ${JSON.stringify(a)} != ${JSON.stringify(b)}`);
  }
}

async function collect(s: ReadableStream<Uint8Array>): Promise<Uint8Array> {
  const parts: Uint8Array[] = [];
  const r = s.getReader();
  for (let x = await r.read(); !x.done; x = await r.read()) {
    parts.push(x.value);
  }
  const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
  let at = 0;
  for (const p of parts) {
    out.set(p, at);
    at += p.length;
  }
  return out;
}

function streamOf(...parts: Uint8Array[]): ReadableStream<Uint8Array> {
  return new ReadableStream({
    pull(c) {
      const p = parts.shift();
      if (p) {
        c.enqueue(p);
      } else {
        c.close();
      }
    },
  });
}

await test("protobuf: fields round-trip, zero values are left out, unknown fields are skipped", () => {
  const inner = new Writer().string(1, "héllo").uint(2, 300);
  const bytes = new Writer().bytes(1, new Uint8Array([1, 2, 3])).uint(2, 2n ** 53n - 1n).bool(3, true).message(4, inner).message(4, new Writer().uint(2, 7)).uint(5, 0).bytes(6, new Uint8Array(0)).finish();
  const m = Message.decode(bytes);
  eq([...m.bytes(1)], [1, 2, 3], "bytes");
  eq(m.uint(2), Number.MAX_SAFE_INTEGER, "uint");
  eq(m.bool(3), true, "bool");
  eq(m.messages(4).map((x) => x.uint(2)), [300, 7], "repeated messages");
  eq(m.message(4)?.uint(2), 7, "last wins for a singular field");
  eq(m.has(5) || m.has(6), false, "zero values omitted");
  eq(Message.decode(new Writer().uint(1, -5n).finish()).int(1), -5, "negative int64");
  // A fixed64 (wire 1) and fixed32 (wire 5) field are skipped.
  const withUnknown = new Uint8Array([0x09, 1, 2, 3, 4, 5, 6, 7, 8, 0x15, 1, 2, 3, 4, 0x18, 42]);
  eq(Message.decode(withUnknown).uint(3), 42, "after unknown fields");
  let threw = false;
  try {
    Message.decode(new Uint8Array([0x0a, 5, 1]));
  } catch {
    threw = true;
  }
  eq(threw, true, "truncated length-delimited field");
});

await test("gRPC-Web: a message frame then trailers", () => {
  const body = new Writer().string(1, "x").finish();
  const trailer = new TextEncoder().encode("grpc-status: 5\r\ngrpc-message: No%20such%20link\r\n");
  const t = new Uint8Array(5 + trailer.length);
  t[0] = 0x80;
  new DataView(t.buffer).setUint32(1, trailer.length);
  t.set(trailer, 5);
  const f = frame(body);
  const all = new Uint8Array([...f, ...t]);
  const { message, trailers } = parseFrames(all);
  eq(Message.decode(message!).string(1), "x", "message");
  eq([trailers.get("grpc-status"), trailers.get("grpc-message")], ["5", "No%20such%20link"], "trailers");
});

await test("CRC-32 matches the standard check value", () => {
  eq(crc32(new TextEncoder().encode("123456789")).toString(16), "cbf43926", "crc");
});

await test("streaming ZIP: Python's zipfile reads every entry back, with UTF-8 names and an empty folder", async () => {
  const big = new Uint8Array(3 * 1024 * 1024 + 17);
  for (let i = 0; i < big.length; i++) {
    big[i] = (i * 31) & 0xff;
  }
  const zip = await collect(zipStream([
    { path: "Photos/été.txt", open: async () => streamOf(new TextEncoder().encode("bonjour"), new TextEncoder().encode(" été")) },
    { path: "Photos/big.bin", open: async () => streamOf(big.subarray(0, 1000), big.subarray(1000)) },
    { path: "Photos/empty/" },
    { path: "Photos/zero.txt", open: async () => streamOf() },
  ]));
  const dir = mkdtempSync(join(tmpdir(), "dsx-zip-"));
  writeFileSync(join(dir, "a.zip"), zip);
  const out = execFileSync("python3", ["-I", "-c", `
import zipfile, sys, hashlib, json
z = zipfile.ZipFile(sys.argv[1])
assert z.testzip() is None
print(json.dumps([[i.filename, i.file_size, hashlib.sha256(z.read(i)).hexdigest()[:16]] for i in z.infolist()]))
`, join(dir, "a.zip")]).toString();
  const listed = JSON.parse(out) as [string, number, string][];
  eq(listed.map((x) => [x[0], x[1]]), [["Photos/été.txt", 13], ["Photos/big.bin", big.length], ["Photos/empty/", 0], ["Photos/zero.txt", 0]], "entries");
});

await test("previews are chosen by extension, sizes read like a person would say them", () => {
  eq(previewKind("Holiday.JPG")?.[1], "image", "jpg");
  eq(previewKind("talk.mp4")?.[1], "video", "mp4");
  eq(previewKind("report.pdf")?.[1], "pdf", "pdf");
  eq(previewKind("notes"), null, "no extension");
  eq(previewKind("tool.exe"), null, "unknown");
  eq([formatSize(1), formatSize(999), formatSize(1500), formatSize(5_000_000_000)], ["1 byte", "999 bytes", "1.5 KB", "5.0 GB"], "sizes");
});

await test("admin: sizes typed by people, and a link's ID from its URL without its secret", () => {
  eq([parseBytes("50 GB"), parseBytes("1.5tb"), parseBytes("123"), parseBytes(" "), parseBytes("2 KB")], [50e9, 1.5e12, 123, null, 2000], "parse");
  for (const bad of ["ten GB", "5 XB", "-1 GB"]) {
    let threw = false;
    try {
      parseBytes(bad);
    } catch {
      threw = true;
    }
    eq(threw, true, `refuses ${bad}`);
  }
  eq([formatBytes(null), formatBytes(999), formatBytes(200e9), formatBytes(parseBytes("1 TB"))], ["unlimited", "999 B", "200 GB", "1.0 TB"], "format");
  const id = "018f2c1e-0000-7000-8000-000000000001";
  eq(guidText(linkIdOf(`https://web.example.com/l/${id}#secret-part`)), id, "from a URL");
  eq(guidText(linkIdOf(id.replaceAll("-", ""))), id, "bare");
  let threw = false;
  try {
    linkIdOf("https://web.example.com/l/nothing#018f2c1e-0000-7000-8000-000000000001");
  } catch {
    threw = true;
  }
  eq(threw, true, "an ID only in the fragment is not read");
});

await test("the built pages carry integrity for everything they load, and asset-hashes.json lists every file exactly", () => {
  const root = fileURLToPath(new URL("../../../src/DataSynx.Web/wwwroot/", import.meta.url));
  const listed = (JSON.parse(readFileSync(join(root, "asset-hashes.json"), "utf8")) as { algorithm: string; files: Record<string, string> });
  eq(listed.algorithm, "sha256", "algorithm");
  const walk = (d: string): string[] => readdirSync(join(root, d), { withFileTypes: true }).flatMap((e) => (e.isDirectory() ? walk(join(d, e.name)) : [join(d, e.name).split("\\").join("/")]));
  const files = walk("").filter((f) => f !== "asset-hashes.json").sort();
  eq(Object.keys(listed.files).sort(), files, "every file listed");
  for (const f of files) {
    eq(listed.files[f], createHash("sha256").update(readFileSync(join(root, f))).digest("hex"), `hash of ${f}`);
  }
  for (const page of ["link.html", "admin.html", "verify.html"]) {
    const html = readFileSync(join(root, page), "utf8");
    const loads = [...html.matchAll(/<(?:script|link)\b[^>]*>/g)].map((m) => m[0]);
    eq(loads.length >= 2, true, `${page} loads its script and stylesheet`);
    for (const tag of loads) {
      const src = /(?:src|href)="([^"]+)"/.exec(tag)![1]!;
      eq(src.startsWith("/app/"), true, `${page} loads only its own files (${src})`);
      const want = `sha384-${createHash("sha384").update(readFileSync(join(root, src))).digest("base64")}`;
      eq(/integrity="([^"]+)"/.exec(tag)?.[1], want, `integrity of ${src} in ${page}`);
    }
  }
});

await test("verify-email: the token comes only from the fragment, and only if it could be one", () => {
  const token = "Ab-_".repeat(10) + "xyz"; // 43 base64url characters, the length the API issues (a dummy, not a secret)
  eq(tokenFrom(`#${token}`), token, "a real token");
  eq(tokenFrom(token), token, "without the #");
  eq(tokenFrom(""), null, "no fragment");
  eq(tokenFrom("#"), null, "an empty fragment");
  eq(tokenFrom("#abc"), null, "too short to be a token");
  eq(tokenFrom("#<script>alert(1)</script>"), null, "not base64url");
  eq(tokenFrom(`#${token}&utm_source=mail`), null, "anything extra");
});

await test("verify-email: the API's answers, worded for the person", () => {
  eq(outcomeOf(204), "verified", "confirmed");
  eq(outcomeOf(400), "invalid", "expired, used or unknown: the API doesn't say which");
  eq(outcomeOf(429), "busy", "rate-limited");
  eq(outcomeOf(500), "offline", "a server error");
  eq(outcomeOf(0), "offline", "no answer");
  eq(retryable("busy") && retryable("offline"), true, "worth another go");
  eq(retryable("invalid") || retryable("verified") || retryable("incomplete"), false, "not worth another go");
  for (const text of Object.values(messages)) eq(/token|HTTP|[0-9]{3}/.test(text), false, `no jargon: ${text}`);
});

await test("verify-email: the token is posted as JSON to the API, without cookies or referrer", async () => {
  const sent: { url: string; init: RequestInit }[] = [];
  const answer = (status: number) => (async (url: string | URL | Request, init?: RequestInit) => {
    sent.push({ url: String(url), init: init! });
    return new Response(null, { status: status === 204 ? 204 : status });
  }) as typeof fetch;
  eq(await verify("https://api.example.com/", "tok", answer(204)), "verified", "confirmed");
  eq(sent[0]!.url, "https://api.example.com/api/verify-email", "the API's endpoint, one slash");
  eq(sent[0]!.init.method, "POST", "posted");
  eq(sent[0]!.init.body, JSON.stringify({ token: "tok" }), "the token in the body, never the URL");
  eq(sent[0]!.init.credentials, "omit", "no cookies");
  eq(sent[0]!.init.referrerPolicy, "no-referrer", "no referrer");
  eq(await verify("https://api.example.com", "tok", answer(400)), "invalid", "a bad token");
  eq(await verify("https://api.example.com", "tok", (async () => { throw new TypeError("network"); }) as typeof fetch), "offline", "unreachable");
});

console.log(`unit: ${passed} passed, ${failed} failed`);
process.exitCode = failed === 0 ? 0 : 1;
