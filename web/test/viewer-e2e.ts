// End-to-end test of the link viewer page (F-7.2) in real browsers: the built page, its service worker and a fake
// LinkService (gRPC-Web) serving an encrypted tree sealed by test/fixture.ts. It opens links with and without a
// password, browses, previews text and an image, downloads a file and a folder (.zip), checks every byte, and checks
// that a wrong password and a tampered chunk are refused. With --large it also downloads a 5 GB file and checks the
// page's memory stays bounded.
// Usage: node dist/test/viewer-e2e.mjs [--large] [chromium] [firefox] [webkit] [msedge]
import { createHash } from "node:crypto";
import { execFileSync } from "node:child_process";
import { readFile } from "node:fs/promises";
import { mkdtempSync, writeFileSync } from "node:fs";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { extname, join } from "node:path";
import { createBLAKE3 } from "hash-wasm";
import { type Bytes, guidText, own, toBase64Url } from "../src/formats/bytes.js";
import { frame } from "../src/rpc/grpcweb.js";
import { Message, Writer } from "../src/rpc/proto.js";
import { childRecord, envelopeFor, type FakeFile, fakeFile, type FakeFolder, fakeFolder, makeLink, random } from "./fixture.js";

const require = createRequire(import.meta.url);
// eslint-disable-next-line @typescript-eslint/no-explicit-any
const playwright: any = require(process.env.DSX_PLAYWRIGHT ?? "playwright");
const args = process.argv.slice(2);
const large = args.includes("--large");
const browsers = args.filter((a) => !a.startsWith("--"));
const wwwroot = new URL("../../../src/DataSynx.Web/wwwroot/", import.meta.url).pathname;

// ---- The encrypted tree ----

const MiB = 1024 * 1024;
const text = new TextEncoder().encode("Hello from an end-to-end encrypted link.\nSecond line: été 日本\n");
const png = own(Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==", "base64"));
const bigPlain = random(5 * MiB + 123);
const hello = await fakeFile("hello.txt", text.length, 4 * MiB, () => text);
const pixel = await fakeFile("pixel.png", png.length, 4 * MiB, () => png);
const big = await fakeFile("big.bin", bigPlain.length, MiB, (i) => bigPlain.subarray(i * MiB, Math.min(bigPlain.length, (i + 1) * MiB)));
const docs = fakeFolder("docs", [big]);
const empty = fakeFolder("empty", []);
const photos = fakeFolder("Holiday", [hello, pixel, docs, empty]);

// A deterministic 5 GB file: chunk i is a pattern seeded by i, made on demand; its hash is computed once, streaming.
const HugeChunk = 8 * MiB;
const hugeSize = 5 * 1024 * MiB;
function hugeChunk(i: number): Bytes {
  const n = Math.min(HugeChunk, hugeSize - i * HugeChunk);
  const b = new Uint8Array(new ArrayBuffer(n));
  const v = new DataView(b.buffer);
  let x = (i + 1) * 0x9e3779b1;
  for (let o = 0; o + 4 <= n; o += 4) {
    x ^= x << 13;
    x ^= x >>> 17;
    x ^= x << 5;
    v.setUint32(o, x >>> 0, true);
  }
  return b;
}
let huge: FakeFile | null = null;
if (large) {
  const h = await createBLAKE3();
  h.init();
  for (let i = 0; i < hugeSize / HugeChunk; i++) {
    h.update(hugeChunk(i));
  }
  huge = await fakeFile("huge.bin", hugeSize, HugeChunk, hugeChunk, own(h.digest("binary")));
}

// ---- The fake server ----

type Node = FakeFile | FakeFolder;
const parents = new Map<string, FakeFolder>();
const nodes = new Map<string, Node>();
function index(f: FakeFolder): void {
  nodes.set(guidText(f.id), f);
  for (const c of f.children) {
    parents.set(guidText(c.id), f);
    nodes.set(guidText(c.id), c);
    if (c.kind === "folder") {
      index(c);
    }
  }
}
index(photos);
if (huge) {
  nodes.set(guidText(huge.id), huge);
}

interface ServerLink { link: Awaited<ReturnType<typeof makeLink>>; target: Node; sessions: Set<string> }
const links = new Map<string, ServerLink>();
async function addLink(target: Node, password?: string): Promise<ServerLink> {
  const l: ServerLink = { link: await makeLink(target, password), target, sessions: new Set() };
  links.set(guidText(l.link.linkId), l);
  return l;
}
const folderLink = await addLink(photos);
const passwordLink = await addLink(hello, "open sesame");
const hugeLink = huge ? await addLink(huge) : null;
let tamper = false;

function under(node: Node, root: Node): boolean {
  for (let at: Node | undefined = node; at; at = parents.get(guidText(at.id))) {
    if (at === root) {
      return true;
    }
  }
  return false;
}

async function nodeMessage(n: Node, root: Node): Promise<Writer> {
  const w = new Writer().bytes(1, n.id).uint(3, n.kind === "folder" ? 1 : 2);
  const parent = parents.get(guidText(n.id));
  if (n !== root && parent) {
    const rec = await childRecord(parent, n);
    w.bytes(2, parent.id).bytes(4, rec.encName).bytes(5, random(32)).bytes(6, rec.wrappedKey);
  }
  if (n.kind === "file") {
    w.message(9, new Writer().bytes(1, n.versionId).bytes(2, n.id).uint(4, n.size).bytes(6, n.manifestHash).bytes(7, n.sealedRoot));
  }
  return w;
}

function grpcReply(res: ServerResponse, body: Writer | null, status = 0, message = ""): void {
  const trailer = new TextEncoder().encode(`grpc-status: ${status}\r\ngrpc-message: ${encodeURIComponent(message)}\r\n`);
  const t = new Uint8Array(5 + trailer.length);
  t[0] = 0x80;
  new DataView(t.buffer).setUint32(1, trailer.length);
  t.set(trailer, 5);
  const parts = body ? [frame(body.finish()), t] : [t];
  res.writeHead(200, { "content-type": "application/grpc-web+proto" }).end(Buffer.concat(parts.map((p) => Buffer.from(p))));
}

const reports: { linkId: string; reason: number; details: string }[] = [];

async function rpc(method: string, req: Message, res: ServerResponse, origin: string): Promise<void> {
  if (method === "ReportLink") {
    reports.push({ linkId: guidText(req.bytes(1)), reason: req.uint(2), details: req.string(3) });
    grpcReply(res, new Writer());
    return;
  }
  if (method === "GetLinkInfo" || method === "OpenLink") {
    const l = links.get(guidText(req.bytes(1)));
    if (!l) {
      grpcReply(res, null, 5, "This link doesn't exist or has ended.");
      return;
    }
    if (method === "GetLinkInfo") {
      const p = l.link.params;
      grpcReply(res, new Writer().message(1, p ? new Writer().bytes(1, p.salt).uint(2, p.memoryKiB).uint(3, p.iterations).uint(4, 1) : null));
      return;
    }
    const auth = createHash("sha256").update(req.bytes(2)).digest();
    if (!Buffer.from(l.link.authHash).equals(auth)) {
      grpcReply(res, null, 5, "This link doesn't exist or has ended.");
      return;
    }
    const session = toBase64Url(random(32));
    l.sessions.add(session);
    grpcReply(res, new Writer().string(1, session).uint(2, Math.floor(Date.now() / 1000) + 3600).bytes(3, l.link.wrappedNodeKey).bytes(4, l.link.sealedMetadata)
      .message(6, await nodeMessage(l.target, l.target)));
    return;
  }
  const session = req.string(1);
  const l = [...links.values()].find((x) => x.sessions.has(session));
  if (!l) {
    grpcReply(res, null, 16, "The link session has ended: open the link again.");
    return;
  }
  if (method === "ListLinkFolder") {
    const f = nodes.get(guidText(req.bytes(2)));
    if (!f || f.kind !== "folder" || !under(f, l.target)) {
      grpcReply(res, null, 5, "No such folder.");
      return;
    }
    const w = new Writer();
    for (const c of f.children) {
      w.message(1, await nodeMessage(c, l.target));
    }
    grpcReply(res, w);
    return;
  }
  if (method === "GetLinkDownloadTickets") {
    const file = [...nodes.values()].find((n): n is FakeFile => n.kind === "file" && Buffer.from(n.versionId).equals(Buffer.from(req.bytes(2))));
    if (!file || !under(file, l.target)) {
      grpcReply(res, null, 5, "No such version.");
      return;
    }
    const w = new Writer().bytes(3, file.sealedRoot);
    for (const id of req.repeatedBytes(3)) {
      const i = file.chunkIds.findIndex((c) => Buffer.from(c).equals(Buffer.from(id)));
      if (i < 0) {
        grpcReply(res, null, 5, "No such chunk.");
        return;
      }
      const length = file.chunkLengths[i]! + 36;
      const ticket = new Writer().string(1, "GET").string(2, `${origin}/blob/${guidText(file.id)}/${i}`);
      w.message(1, new Writer().bytes(1, file.versionId).message(2, ticket).uint(3, length).message(4, new Writer().bytes(1, id).uint(2, 0).uint(3, length)));
    }
    grpcReply(res, w);
    return;
  }
  grpcReply(res, null, 12, "Unimplemented.");
}

const types: Record<string, string> = { ".js": "text/javascript", ".css": "text/css", ".html": "text/html", ".map": "application/json" };
const server = createServer(async (req: IncomingMessage, res: ServerResponse) => {
  const url = new URL(req.url ?? "/", "http://x");
  const origin = `http://${req.headers.host}`;
  try {
    if (req.method === "POST" && url.pathname.startsWith("/datasynx.sharing.v1.LinkService/")) {
      const chunks: Buffer[] = [];
      for await (const c of req) {
        chunks.push(c as Buffer);
      }
      const body = Buffer.concat(chunks);
      await rpc(url.pathname.split("/")[2]!, Message.decode(body.subarray(5)), res, origin);
      return;
    }
    const blob = /^\/blob\/([0-9a-f-]{36})\/(\d+)$/.exec(url.pathname);
    if (blob) {
      const f = nodes.get(blob[1]!) as FakeFile;
      const env = await envelopeFor(f, Number(blob[2]));
      if (tamper && f === big && blob[2] === "2") {
        env[40] = env[40]! ^ 1;
      }
      res.writeHead(200, { "content-type": "application/octet-stream", "content-length": env.length }).end(Buffer.from(env));
      return;
    }
    if (url.pathname === "/config.json") {
      res.writeHead(200, { "content-type": "application/json" }).end(JSON.stringify({ api: origin }));
      return;
    }
    const file = /^\/l\/[0-9a-f-]{36}$/.test(url.pathname) ? "link.html" : url.pathname.slice(1);
    if (!/^[a-z0-9/._-]+$/i.test(file) || file.includes("..")) {
      throw new Error("bad path");
    }
    res.writeHead(200, { "content-type": types[extname(file)] ?? "application/octet-stream", "cache-control": "no-store", "content-security-policy": "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self'; img-src 'self' blob:; media-src blob:; frame-src 'self' blob:; connect-src 'self'; worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'" })
      .end(await readFile(join(wwwroot, file)));
  } catch {
    if (!res.headersSent) {
      res.writeHead(404).end();
    }
  }
});
await new Promise<void>((ok) => server.listen(0, "127.0.0.1", ok));
const base = `http://127.0.0.1:${(server.address() as { port: number }).port}`;
const linkUrl = (l: ServerLink) => `${base}/l/${guidText(l.link.linkId)}#${toBase64Url(l.link.secret)}`;

// ---- The browser side ----

let failures = 0;
function check(ok: boolean, what: string): void {
  if (!ok) {
    failures++;
    console.log(`FAIL  ${what}`);
  }
}

// eslint-disable-next-line @typescript-eslint/no-explicit-any
async function downloadOf(page: any, click: () => Promise<void>): Promise<{ bytes: Buffer; name: string }> {
  const [download] = await Promise.all([page.waitForEvent("download", { timeout: 120_000 }), click()]);
  const stream = await download.createReadStream();
  const parts: Buffer[] = [];
  for await (const c of stream) {
    parts.push(c as Buffer);
  }
  return { bytes: Buffer.concat(parts), name: download.suggestedFilename() };
}

const engines: Record<string, [string, object]> = { chromium: ["chromium", {}], firefox: ["firefox", {}], webkit: ["webkit", {}], msedge: ["chromium", { channel: "msedge" }] };
for (const name of browsers.length ? browsers : ["chromium"]) {
  // A hung browser must fail the run, not stall it (CI has no other way to tell).
  const watchdog = setTimeout(() => {
    console.log(`${name}: FAIL timed out`);
    process.exit(1);
  }, (large ? 40 : 8) * 60_000);
  const [type, options] = engines[name]!;
  const browser = await playwright[type].launch(options);
  try {
    const context = await browser.newContext({ acceptDownloads: true });
    context.on("serviceworker", (w: { url(): string; on(e: string, f: (x: unknown) => void): void }) => console.log(`${name}: service worker ${w.url()}`));
    const page = await context.newPage();
    page.on("pageerror", (e: Error) => console.log(`${name}: page error: ${e.message}`));
    page.on("console", (m: { type(): string; text(): string }) => {
      if (m.type() === "error") {
        console.log(`${name}: console: ${m.text()}`);
      }
    });

    // A folder link: browse, preview, download a file and the whole folder.
    await page.goto(linkUrl(folderLink));
    await page.getByRole("button", { name: /hello\.txt/ }).waitFor({ timeout: 30_000 });
    check((await page.locator(".entry .name").allTextContents()).join("|") === "docs|empty|hello.txt|pixel.png", `${name}: folder listing, folders first`);
    await page.getByRole("button", { name: /hello\.txt/ }).click();
    await page.locator("pre.text").waitFor({ timeout: 30_000 }).catch(async (e: Error) => {
      throw new Error(`${e.message}; status: ${await page.locator("#status").textContent()}`);
    });
    check((await page.locator("pre.text").textContent()) === new TextDecoder().decode(text), `${name}: text preview`);
    await page.getByRole("button", { name: "Holiday" }).click();
    await page.getByRole("button", { name: /pixel\.png/ }).click();
    const img = page.locator(".preview img");
    await img.waitFor();
    check(await img.evaluate((i: HTMLImageElement) => i.decode().then(() => i.naturalWidth === 1, () => false)), `${name}: image preview decodes`);
    await page.getByRole("button", { name: "Holiday" }).click();
    await page.getByRole("button", { name: /^docs/ }).click();
    await page.getByRole("button", { name: /big\.bin/ }).click();
    console.log(`${name}: step: controller ${await page.evaluate(() => !!navigator.serviceWorker?.controller)}`);
    const file = await downloadOf(page, () => page.getByRole("button", { name: /^Download \(/ }).click());
    check(file.name === "big.bin" && file.bytes.equals(Buffer.from(bigPlain)), `${name}: file download is byte-for-byte`);
    console.log(`${name}: step: file downloaded`);
    await page.getByRole("button", { name: "Holiday" }).click();
    const zip = await downloadOf(page, () => page.getByRole("button", { name: /Download all/ }).click());
    const dir = mkdtempSync(join(tmpdir(), "dsx-e2e-"));
    writeFileSync(join(dir, "f.zip"), zip.bytes);
    const listing = execFileSync("python3", ["-I", "-c", "import zipfile,sys,hashlib;z=zipfile.ZipFile(sys.argv[1]);assert z.testzip() is None;print('|'.join(f'{i.filename}:{hashlib.sha256(z.read(i)).hexdigest()[:12]}' for i in z.infolist()))", join(dir, "f.zip")]).toString().trim();
    const sha = (b: Uint8Array) => createHash("sha256").update(b).digest("hex").slice(0, 12);
    check(zip.name === "Holiday.zip" && listing === `Holiday/docs/big.bin:${sha(bigPlain)}|Holiday/empty/:${sha(new Uint8Array(0))}|Holiday/hello.txt:${sha(text)}|Holiday/pixel.png:${sha(png)}`, `${name}: folder zip has every file intact (${listing})`);

    console.log(`${name}: step: zip checked`);
    // A tampered chunk is refused, not saved as if it were the file.
    tamper = true;
    await page.getByRole("button", { name: /^docs/ }).click();
    await page.getByRole("button", { name: /big\.bin/ }).click();
    const [broken] = await Promise.all([page.waitForEvent("download", { timeout: 60_000 }), page.getByRole("button", { name: /^Download \(/ }).click()]);
    // Chromium and WebKit fail the download; Firefox can leave it hanging open after the service worker errors, so the
    // page's error (and never a completed file) is what counts there.
    const outcome = await Promise.race([
      broken.failure().then((f: string | null) => (f === null ? "completed" : "failed")),
      page.locator(".status.error").waitFor().then(() => "page error"),
    ]);
    check(outcome !== "completed", `${name}: a tampered download fails (${outcome})`);
    await page.locator(".status.error").waitFor();
    await broken.cancel().catch(() => undefined);
    tamper = false;

    // A password link: a wrong password is refused, the right one opens it.
    const page2 = await context.newPage();
    await page2.goto(linkUrl(passwordLink));
    await page2.getByLabel("Password").fill("wrong");
    await page2.getByRole("button", { name: "Open" }).click();
    await page2.getByText("That password didn't open the link.").waitFor({ timeout: 60_000 });
    await page2.getByLabel("Password").fill("open sesame");
    await page2.getByRole("button", { name: "Open" }).click();
    await page2.locator("pre.text").waitFor({ timeout: 60_000 });
    check((await page2.locator("h1").textContent()) === "hello.txt", `${name}: password link opens the file`);

    // A link with its secret cut short says so.
    const page3 = await context.newPage();
    await page3.goto(linkUrl(folderLink).slice(0, -3));
    await page3.locator(".status.error").waitFor();
    check(((await page3.locator(".status").textContent()) ?? "").includes("incomplete"), `${name}: a cut-short link is explained`);

    // Reporting the link sends its ID, the reason and the words, and nothing of its secret.
    reports.length = 0;
    await page2.getByRole("button", { name: "Report this link" }).click();
    await page2.getByLabel("What's wrong with it?").selectOption("2");
    await page2.getByLabel(/^Details/).fill("asks for my bank password");
    await page2.getByRole("button", { name: "Send report" }).click();
    await page2.getByText("Thank you. The report was sent").waitFor();
    const sent = JSON.stringify(reports);
    check(reports.length === 1 && reports[0]!.linkId === guidText(passwordLink.link.linkId) && reports[0]!.reason === 2 && reports[0]!.details === "asks for my bank password"
      && !sent.includes(toBase64Url(passwordLink.link.secret)), `${name}: a report carries the link's ID only (${sent})`);

    // 5 GB through the service worker, with the page's memory bounded.
    if (hugeLink && huge) {
      const page4 = await context.newPage();
      await page4.goto(linkUrl(hugeLink));
      const button = page4.getByRole("button", { name: /^Download \(/ });
      await button.waitFor({ timeout: 30_000 });
      let peak = 0;
      const sampler = setInterval(() => {
        page4.evaluate(() => (performance as unknown as { memory?: { usedJSHeapSize: number } }).memory?.usedJSHeapSize ?? 0).then((n: number) => {
          peak = Math.max(peak, n);
        }, () => undefined);
      }, 500);
      const started = Date.now();
      const [download] = await Promise.all([page4.waitForEvent("download", { timeout: 120_000 }), button.click()]);
      const h = await createBLAKE3();
      h.init();
      let total = 0;
      for await (const c of await download.createReadStream()) {
        h.update(c as Buffer);
        total += (c as Buffer).length;
      }
      clearInterval(sampler);
      const seconds = (Date.now() - started) / 1000;
      const expected = Buffer.from(await (async () => {
        const g = await createBLAKE3();
        g.init();
        for (let i = 0; i < hugeSize / HugeChunk; i++) {
          g.update(hugeChunk(i));
        }
        return g.digest("binary");
      })());
      check(total === hugeSize && Buffer.from(h.digest("binary")).equals(expected), `${name}: 5 GB download is byte-for-byte`);
      check(peak > 0 ? peak < 400 * MiB : true, `${name}: page heap stayed bounded (peak ${Math.round(peak / MiB)} MiB)`);
      console.log(`${name}: 5 GB in ${seconds.toFixed(0)} s (${Math.round(hugeSize / MiB / seconds)} MiB/s), peak page heap ${Math.round(peak / MiB)} MiB`);
    }
    console.log(`${name} ${browser.version()}: viewer end-to-end ${failures === 0 ? "passed" : "FAILED"}`);
  } catch (e) {
    failures++;
    for (const p of browser.contexts().flatMap((c: { pages(): unknown[] }) => c.pages())) {
      // eslint-disable-next-line @typescript-eslint/no-explicit-any
      const pg = p as any;
      console.log(`${name}: page ${pg.url()}: status "${await pg.locator("#status").textContent().catch(() => "")}", main "${(await pg.locator("main").innerText().catch(() => "")).slice(0, 300).replaceAll("\n", " | ")}"`);
    }
    console.log(`${name}: FAIL ${e instanceof Error ? e.message.split("\n")[0] : e}`);
  } finally {
    clearTimeout(watchdog);
    await browser.close();
  }
}
server.close();
process.exitCode = failures === 0 ? 0 : 1;
