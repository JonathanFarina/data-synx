// The link viewer's service worker (F-7.2): turns a stream the page feeds into a browser download, so a file of any
// size is saved without ever being whole in memory. It serves only /dl/<random id> URLs it was told about, once each,
// and never caches anything.
const sw = globalThis as unknown as ServiceWorkerGlobalScope;

interface Pending {
  name: string;
  size: number | null;
  port: MessagePort;
}

const pending = new Map<string, Pending>();

sw.addEventListener("install", () => void sw.skipWaiting());
sw.addEventListener("activate", (e) => e.waitUntil(sw.clients.claim()));

sw.addEventListener("message", (e: ExtendableMessageEvent) => {
  const d = e.data as { type?: string; id?: string; name?: string; size?: number | null };
  const port = e.ports[0];
  if (d?.type === "download" && typeof d.id === "string" && /^[0-9a-f]{32}$/.test(d.id) && typeof d.name === "string" && port) {
    pending.set(d.id, { name: d.name, size: typeof d.size === "number" ? d.size : null, port });
    port.postMessage({ type: "registered" });
  }
});

sw.addEventListener("fetch", (e: FetchEvent) => {
  const url = new URL(e.request.url);
  const m = /^\/dl\/([0-9a-f]{32})$/.exec(url.pathname);
  if (url.origin !== sw.location.origin || !m) {
    return;
  }
  const p = pending.get(m[1]!);
  if (!p) {
    e.respondWith(new Response("This download has ended.", { status: 404 }));
    return;
  }
  pending.delete(m[1]!);
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      p.port.onmessage = (msg: MessageEvent) => {
        const d = msg.data as { type: string; chunk?: Uint8Array; message?: string };
        if (d.type === "chunk" && d.chunk) {
          controller.enqueue(d.chunk);
        } else if (d.type === "end") {
          controller.close();
        } else if (d.type === "error") {
          controller.error(new Error(d.message ?? "Download failed."));
        }
      };
    },
    pull() {
      p.port.postMessage({ type: "pull" });
    },
    cancel() {
      p.port.postMessage({ type: "cancel" });
    },
  }, { highWaterMark: 1 });
  const headers = new Headers({
    "content-type": "application/octet-stream",
    "content-disposition": `attachment; filename*=UTF-8''${encodeURIComponent(p.name)}`,
    "x-content-type-options": "nosniff",
    "cache-control": "no-store",
  });
  if (p.size !== null) {
    headers.set("content-length", String(p.size));
  }
  e.respondWith(new Response(stream, { headers }));
});
