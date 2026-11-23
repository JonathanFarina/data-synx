// A streaming ZIP writer for folder downloads (F-7.2): entries are stored (the content is usually compressed or
// encrypted-then-decrypted media; deflating in the browser would cost more than it saves), sizes and CRCs follow each
// entry in a data descriptor, and every entry uses ZIP64 fields, so neither the number of files nor their size is
// limited and nothing needs to be known in advance. Names are UTF-8 (flag bit 11).
import { utf8 } from "../formats/bytes.js";

const table = (() => {
  const t = new Uint32Array(256);
  for (let n = 0; n < 256; n++) {
    let c = n;
    for (let k = 0; k < 8; k++) {
      c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    }
    t[n] = c >>> 0;
  }
  return t;
})();

export function crc32(data: Uint8Array, crc = 0): number {
  let c = ~crc >>> 0;
  for (let i = 0; i < data.length; i++) {
    c = table[(c ^ data[i]!) & 0xff]! ^ (c >>> 8);
  }
  return ~c >>> 0;
}

class Bytes {
  private readonly view: DataView;
  readonly array: Uint8Array;
  private at = 0;

  constructor(n: number) {
    this.array = new Uint8Array(n);
    this.view = new DataView(this.array.buffer);
  }

  u16(v: number): this {
    this.view.setUint16(this.at, v, true);
    this.at += 2;
    return this;
  }

  u32(v: number): this {
    this.view.setUint32(this.at, v >>> 0, true);
    this.at += 4;
    return this;
  }

  u64(v: number): this {
    this.view.setBigUint64(this.at, BigInt(v), true);
    this.at += 8;
    return this;
  }

  raw(b: Uint8Array): this {
    this.array.set(b, this.at);
    this.at += b.length;
    return this;
  }
}

/** A DOS date and time (the format ZIP uses), local time, clamped to 1980. */
function dosTime(d: Date): { time: number; date: number } {
  const year = Math.max(1980, d.getFullYear());
  return {
    time: (d.getHours() << 11) | (d.getMinutes() << 5) | Math.floor(d.getSeconds() / 2),
    date: ((year - 1980) << 9) | ((d.getMonth() + 1) << 5) | d.getDate(),
  };
}

export interface ZipEntry {
  /** Path inside the archive, "/"-separated; a trailing "/" makes a folder entry. */
  path: string;
  modified?: Date;
  /** The content (absent for folders). */
  open?: () => Promise<ReadableStream<Uint8Array>>;
}

interface Written {
  name: Uint8Array;
  crc: number;
  size: number;
  offset: number;
  time: number;
  date: number;
}

/** Writes entries one after another into a ZIP stream, reading each entry's content only when it's reached. */
export function zipStream(entries: AsyncIterable<ZipEntry> | Iterable<ZipEntry>): ReadableStream<Uint8Array> {
  const done: Written[] = [];
  let offset = 0;
  const iterator = (Symbol.asyncIterator in entries ? (entries as AsyncIterable<ZipEntry>)[Symbol.asyncIterator]() : (async function* () {
    yield* entries as Iterable<ZipEntry>;
  })());
  let current: { reader: ReadableStreamDefaultReader<Uint8Array>; written: Written } | null = null;
  let finished = false;

  return new ReadableStream<Uint8Array>({
    async pull(controller) {
      const emit = (b: Uint8Array) => {
        controller.enqueue(b);
        offset += b.length;
      };
      if (finished) {
        controller.close();
        return;
      }
      if (current) {
        const { value, done: ended } = await current.reader.read();
        if (!ended) {
          current.written.crc = crc32(value, current.written.crc);
          current.written.size += value.length;
          emit(value);
          return;
        }
        const w = current.written;
        emit(new Bytes(24).u32(0x08074b50).u32(w.crc).u64(w.size).u64(w.size).array);
        done.push(w);
        current = null;
        return;
      }
      const next = await iterator.next();
      if (next.done) {
        const cdStart = offset;
        for (const w of done) {
          emit(new Bytes(46 + w.name.length + 28)
            .u32(0x02014b50).u16(45).u16(45).u16(0x0808).u16(0).u16(w.time).u16(w.date).u32(w.crc)
            .u32(0xffffffff).u32(0xffffffff).u16(w.name.length).u16(28).u16(0).u16(0).u16(0).u32(0).u32(0xffffffff)
            .raw(w.name).u16(0x0001).u16(24).u64(w.size).u64(w.size).u64(w.offset).array);
        }
        const cdSize = offset - cdStart;
        const eocd64 = offset;
        emit(new Bytes(56).u32(0x06064b50).u64(44).u16(45).u16(45).u32(0).u32(0).u64(done.length).u64(done.length).u64(cdSize).u64(cdStart).array);
        emit(new Bytes(20).u32(0x07064b50).u32(0).u64(eocd64).u32(1).array);
        emit(new Bytes(22).u32(0x06054b50).u16(0).u16(0).u16(0xffff).u16(0xffff).u32(0xffffffff).u32(0xffffffff).u16(0).array);
        finished = true;
        controller.close();
        return;
      }
      const e = next.value;
      const name = utf8.encode(e.path.replace(/^\/+/, ""));
      if (name.length === 0 || name.length > 0xffff) {
        throw new Error("Bad entry path.");
      }
      const { time, date } = dosTime(e.modified ?? new Date());
      const written: Written = { name, crc: 0, size: 0, offset, time, date };
      emit(new Bytes(30 + name.length + 20)
        .u32(0x04034b50).u16(45).u16(0x0808).u16(0).u16(time).u16(date).u32(0).u32(0xffffffff).u32(0xffffffff)
        .u16(name.length).u16(20).raw(name).u16(0x0001).u16(16).u64(0).u64(0).array);
      if (e.open && !e.path.endsWith("/")) {
        current = { reader: (await e.open()).getReader(), written };
      } else {
        emit(new Bytes(24).u32(0x08074b50).u32(0).u64(0).u64(0).array);
        done.push(written);
      }
    },
    async cancel(reason) {
      await current?.reader.cancel(reason);
    },
  }, { highWaterMark: 1 });
}
