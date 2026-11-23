// A minimal protocol buffers codec: just what the link viewer and admin console send and read. Unknown fields are
// skipped, as protobuf requires, so a newer server stays readable.
import { type Bytes, FormatError, utf8 } from "../formats/bytes.js";

export type Value = bigint | Bytes;

/** A decoded message: each field number's values, in order (repeated fields have several). */
export class Message {
  constructor(private readonly fields: Map<number, Value[]>) {}

  static decode(buf: Uint8Array): Message {
    const fields = new Map<number, Value[]>();
    let at = 0;
    const varint = (): bigint => {
      let result = 0n;
      for (let shift = 0n; shift < 70n; shift += 7n) {
        if (at >= buf.length) {
          throw new FormatError("Truncated varint.");
        }
        const b = buf[at++]!;
        result |= BigInt(b & 0x7f) << shift;
        if ((b & 0x80) === 0) {
          return result;
        }
      }
      throw new FormatError("Varint too long.");
    };
    while (at < buf.length) {
      const key = varint();
      const field = Number(key >> 3n);
      const wire = Number(key & 7n);
      let value: Value | undefined;
      switch (wire) {
        case 0:
          value = varint();
          break;
        case 1:
          at += 8;
          break;
        case 2: {
          const n = Number(varint());
          if (at + n > buf.length) {
            throw new FormatError("Truncated field.");
          }
          value = buf.slice(at, at + n);
          at += n;
          break;
        }
        case 5:
          at += 4;
          break;
        default:
          throw new FormatError("Unsupported wire type.");
      }
      if (at > buf.length) {
        throw new FormatError("Truncated field.");
      }
      if (value !== undefined && field > 0) {
        const list = fields.get(field) ?? [];
        list.push(value);
        fields.set(field, list);
      }
    }
    return new Message(fields);
  }

  private last(field: number): Value | undefined {
    const list = this.fields.get(field);
    return list?.[list.length - 1];
  }

  bytes(field: number): Bytes {
    const v = this.last(field);
    return v instanceof Uint8Array ? v : new Uint8Array(0);
  }

  string(field: number): string {
    return new TextDecoder().decode(this.bytes(field));
  }

  /** An unsigned integer field (must fit a safe integer). */
  uint(field: number): number {
    const v = this.last(field);
    if (typeof v !== "bigint") {
      return 0;
    }
    if (v > BigInt(Number.MAX_SAFE_INTEGER)) {
      throw new FormatError("Integer out of range.");
    }
    return Number(v);
  }

  /** An int64 field (two's complement in 64 bits). */
  int(field: number): number {
    const v = this.last(field);
    return typeof v === "bigint" ? Number(BigInt.asIntN(64, v)) : 0;
  }

  bool(field: number): boolean {
    return this.uint(field) !== 0;
  }

  has(field: number): boolean {
    return this.fields.has(field);
  }

  message(field: number): Message | null {
    const v = this.last(field);
    return v instanceof Uint8Array ? Message.decode(v) : null;
  }

  messages(field: number): Message[] {
    return (this.fields.get(field) ?? []).filter((v): v is Bytes => v instanceof Uint8Array).map((v) => Message.decode(v));
  }

  repeatedBytes(field: number): Bytes[] {
    return (this.fields.get(field) ?? []).filter((v): v is Bytes => v instanceof Uint8Array);
  }
}

/** Builds a message field by field. Zero values are left out, as proto3 does. */
export class Writer {
  private readonly parts: number[] = [];

  private varint(v: bigint): void {
    let x = BigInt.asUintN(64, v);
    do {
      let b = Number(x & 0x7fn);
      x >>= 7n;
      if (x !== 0n) {
        b |= 0x80;
      }
      this.parts.push(b);
    } while (x !== 0n);
  }

  private key(field: number, wire: number): void {
    this.varint(BigInt((field << 3) | wire));
  }

  bytes(field: number, v: Uint8Array | null | undefined): this {
    if (v && v.length > 0) {
      this.key(field, 2);
      this.varint(BigInt(v.length));
      for (const b of v) {
        this.parts.push(b);
      }
    }
    return this;
  }

  string(field: number, v: string): this {
    return this.bytes(field, utf8.encode(v));
  }

  uint(field: number, v: number | bigint): this {
    if (BigInt(v) !== 0n) {
      this.key(field, 0);
      this.varint(BigInt(v));
    }
    return this;
  }

  bool(field: number, v: boolean): this {
    return this.uint(field, v ? 1 : 0);
  }

  /** A field with presence (proto3 <c>optional</c>): written even when it holds a zero value. */
  present(field: number, v: number | bigint | boolean | string): this {
    if (typeof v === "string") {
      const b = utf8.encode(v);
      this.key(field, 2);
      this.varint(BigInt(b.length));
      for (const x of b) {
        this.parts.push(x);
      }
    } else {
      this.key(field, 0);
      this.varint(BigInt(typeof v === "boolean" ? (v ? 1 : 0) : v));
    }
    return this;
  }

  message(field: number, w: Writer | null): this {
    if (w) {
      const inner = w.finish();
      this.key(field, 2);
      this.varint(BigInt(inner.length));
      for (const b of inner) {
        this.parts.push(b);
      }
    }
    return this;
  }

  finish(): Bytes {
    const out = new Uint8Array(new ArrayBuffer(this.parts.length));
    out.set(this.parts);
    return out;
  }
}
