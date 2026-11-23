// Saving a stream as a download with bounded memory (F-7.2): through the service worker when one is running (every
// current browser), else by collecting it into a Blob (small files only).
export const BlobLimit = 256 * 1024 * 1024;

function randomId(): string {
  return Array.from(globalThis.crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, "0")).join("");
}

/** Saves <paramref name="stream"/> as <paramref name="name"/>; resolves when the last byte has been handed over. */
export async function save(stream: ReadableStream<Uint8Array>, name: string, size: number | null, onProgress?: (bytes: number) => void): Promise<void> {
  const worker = navigator.serviceWorker?.controller;
  const reader = stream.getReader();
  let sent = 0;
  if (!worker) {
    if (size === null || size > BlobLimit) {
      await reader.cancel();
      throw new Error("Your browser can't save files this large here. Try another browser, or reload the page and try again.");
    }
    const parts: Uint8Array[] = [];
    for (let r = await reader.read(); !r.done; r = await reader.read()) {
      parts.push(r.value);
      sent += r.value.length;
      onProgress?.(sent);
    }
    const url = URL.createObjectURL(new Blob(parts as BlobPart[], { type: "application/octet-stream" }));
    click(url, name);
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
    return;
  }

  const id = randomId();
  const channel = new MessageChannel();
  const registered = new Promise<void>((ok) => {
    channel.port1.onmessage = (e: MessageEvent) => {
      if ((e.data as { type: string }).type === "registered") {
        ok();
      }
    };
  });
  worker.postMessage({ type: "download", id, name, size }, [channel.port2]);
  await registered;
  const finished = new Promise<void>((ok, fail) => {
    channel.port1.onmessage = async (e: MessageEvent) => {
      const type = (e.data as { type: string }).type;
      if (type === "cancel") {
        await reader.cancel();
        fail(new Error("The download was cancelled."));
        return;
      }
      if (type !== "pull") {
        return;
      }
      try {
        const r = await reader.read();
        if (r.done) {
          channel.port1.postMessage({ type: "end" });
          ok();
        } else {
          sent += r.value.length;
          onProgress?.(sent);
          channel.port1.postMessage({ type: "chunk", chunk: r.value }, [r.value.buffer as ArrayBuffer]);
        }
      } catch (err) {
        channel.port1.postMessage({ type: "error", message: err instanceof Error ? err.message : String(err) });
        fail(err);
      }
    };
  });
  // A navigation, not <a download>: browsers hand download links straight to their download manager, past the worker.
  const frame = document.createElement("iframe");
  frame.hidden = true;
  frame.src = `/dl/${id}`;
  document.body.append(frame);
  try {
    await finished;
  } finally {
    setTimeout(() => frame.remove(), 60_000);
  }
}

function click(href: string, name: string): void {
  const a = document.createElement("a");
  a.href = href;
  a.download = name;
  a.rel = "noopener";
  a.style.display = "none";
  document.body.append(a);
  a.click();
  a.remove();
}
