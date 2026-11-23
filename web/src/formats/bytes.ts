// Byte helpers shared by the formats. Every format is little-endian; IDs are RFC 4122 GUIDs as 16 big-endian bytes.

/** A format the reader refuses: wrong shape, wrong key, or tampered with. */
export class FormatError extends Error {
  override name = "FormatError";
}

export type Bytes = Uint8Array<ArrayBuffer>;

export const utf8 = new TextEncoder();
export const strictUtf8 = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true });

/** A copy backed by its own ArrayBuffer (what WebCrypto wants). */
export function own(b: Uint8Array): Bytes {
  const c = new Uint8Array(new ArrayBuffer(b.length));
  c.set(b);
  return c;
}

export function concat(...parts: Uint8Array[]): Bytes {
  const out = new Uint8Array(new ArrayBuffer(parts.reduce((n, p) => n + p.length, 0)));
  let at = 0;
  for (const p of parts) {
    out.set(p, at);
    at += p.length;
  }
  return out;
}

export function fromHex(hex: string): Bytes {
  if (hex.length % 2 !== 0 || !/^[0-9a-f]*$/i.test(hex)) {
    throw new FormatError("Not hex.");
  }
  const out = new Uint8Array(new ArrayBuffer(hex.length / 2));
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

export function toHex(b: Uint8Array): string {
  return Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
}

/** A GUID's canonical text form to its 16 big-endian bytes. */
export function guidBytes(id: string): Bytes {
  const hex = id.replaceAll("-", "");
  if (!/^[0-9a-f]{32}$/i.test(hex) || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(id)) {
    throw new FormatError("Not a GUID.");
  }
  return fromHex(hex.toLowerCase());
}

export function guidText(b: Uint8Array): string {
  if (b.length !== 16) {
    throw new FormatError("A GUID is 16 bytes.");
  }
  const h = toHex(b);
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

/** Canonical unpadded base64url only (one encoding per value). */
export function fromBase64Url(s: string): Bytes {
  if (!/^[A-Za-z0-9_-]*$/.test(s) || s.length % 4 === 1) {
    throw new FormatError("Not base64url.");
  }
  const bin = atob(s.replaceAll("-", "+").replaceAll("_", "/") + "=".repeat((4 - (s.length % 4)) % 4));
  const out = new Uint8Array(new ArrayBuffer(bin.length));
  for (let i = 0; i < bin.length; i++) {
    out[i] = bin.charCodeAt(i);
  }
  if (toBase64Url(out) !== s) {
    throw new FormatError("Not canonical base64url.");
  }
  return out;
}

export function toBase64Url(b: Uint8Array): string {
  let bin = "";
  for (const x of b) {
    bin += String.fromCharCode(x);
  }
  return btoa(bin).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

/** Constant-time comparison (for values an attacker might probe). */
export function equal(a: Uint8Array, b: Uint8Array): boolean {
  if (a.length !== b.length) {
    return false;
  }
  let d = 0;
  for (let i = 0; i < a.length; i++) {
    d |= a[i]! ^ b[i]!;
  }
  return d === 0;
}

/** A bounds-checked little-endian reader. */
export class Reader {
  private at = 0;
  private readonly view: DataView;

  constructor(private readonly bytes: Uint8Array) {
    this.view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  }

  get remaining(): number {
    return this.bytes.length - this.at;
  }

  take(n: number): Bytes {
    this.need(n);
    const out = own(this.bytes.subarray(this.at, this.at + n));
    this.at += n;
    return out;
  }

  u8(): number {
    this.need(1);
    return this.bytes[this.at++]!;
  }

  u16(): number {
    this.need(2);
    const v = this.view.getUint16(this.at, true);
    this.at += 2;
    return v;
  }

  u32(): number {
    this.need(4);
    const v = this.view.getUint32(this.at, true);
    this.at += 4;
    return v;
  }

  /** An unsigned 64-bit value, which must fit a safe integer (2^53, far beyond any file). */
  u64(): number {
    this.need(8);
    const v = this.view.getBigUint64(this.at, true);
    this.at += 8;
    if (v > BigInt(Number.MAX_SAFE_INTEGER)) {
      throw new FormatError("A 64-bit value is out of range.");
    }
    return Number(v);
  }

  i64(): number {
    this.need(8);
    const v = this.view.getBigInt64(this.at, true);
    this.at += 8;
    if (v > BigInt(Number.MAX_SAFE_INTEGER) || v < BigInt(Number.MIN_SAFE_INTEGER)) {
      throw new FormatError("A 64-bit value is out of range.");
    }
    return Number(v);
  }

  end(): void {
    if (this.remaining !== 0) {
      throw new FormatError("Trailing bytes.");
    }
  }

  private need(n: number): void {
    if (n < 0 || this.at + n > this.bytes.length) {
      throw new FormatError("Truncated.");
    }
  }
}

export function u32le(v: number): Bytes {
  const b = new Uint8Array(new ArrayBuffer(4));
  new DataView(b.buffer).setUint32(0, v, true);
  return b;
}
