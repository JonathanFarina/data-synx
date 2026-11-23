// gRPC-Web over fetch (binary protobuf framing), with no generated code: a call sends one framed message and reads one
// back, then the trailers. Errors keep the server's status code and message, never the request.
import { type Bytes } from "../formats/bytes.js";
import { Message } from "./proto.js";

export enum Code {
  OK = 0,
  Cancelled = 1,
  InvalidArgument = 3,
  NotFound = 5,
  PermissionDenied = 7,
  ResourceExhausted = 8,
  FailedPrecondition = 9,
  Unavailable = 14,
  Unauthenticated = 16,
}

export class RpcError extends Error {
  override name = "RpcError";
  constructor(readonly code: number, message: string) {
    super(message);
  }
}

/** Splits a gRPC-Web response body into its message and its trailers. */
export function parseFrames(body: Uint8Array): { message: Bytes | null; trailers: Map<string, string> } {
  let at = 0;
  let message: Bytes | null = null;
  const trailers = new Map<string, string>();
  while (at + 5 <= body.length) {
    const flag = body[at]!;
    const n = new DataView(body.buffer, body.byteOffset + at + 1, 4).getUint32(0);
    if (at + 5 + n > body.length) {
      throw new RpcError(Code.Unavailable, "The server's reply was cut off.");
    }
    const data = body.slice(at + 5, at + 5 + n);
    at += 5 + n;
    if (flag & 0x80) {
      for (const line of new TextDecoder().decode(data).split("\r\n")) {
        const colon = line.indexOf(":");
        if (colon > 0) {
          trailers.set(line.slice(0, colon).trim().toLowerCase(), line.slice(colon + 1).trim());
        }
      }
    } else if (message === null) {
      message = data;
    }
  }
  return { message, trailers };
}

export function frame(message: Uint8Array): Bytes {
  const out = new Uint8Array(new ArrayBuffer(5 + message.length));
  new DataView(out.buffer).setUint32(1, message.length);
  out.set(message, 5);
  return out;
}

/** Splits a server-streaming reply into its messages (each data frame) and trailers. */
export function parseStream(body: Uint8Array): { messages: Bytes[]; trailers: Map<string, string> } {
  const messages: Bytes[] = [];
  let at = 0;
  let trailers = new Map<string, string>();
  while (at + 5 <= body.length) {
    const flag = body[at]!;
    const n = new DataView(body.buffer, body.byteOffset + at + 1, 4).getUint32(0);
    if (at + 5 + n > body.length) {
      throw new RpcError(Code.Unavailable, "The server's reply was cut off.");
    }
    if (flag & 0x80) {
      trailers = parseFrames(body.slice(at, at + 5 + n)).trailers;
    } else {
      messages.push(body.slice(at + 5, at + 5 + n));
    }
    at += 5 + n;
  }
  return { messages, trailers };
}

/** Calls <c>/{service}/{method}</c> on <paramref name="base"/>. */
export async function call(base: string, service: string, method: string, request: Uint8Array, signal?: AbortSignal, headers: Record<string, string> = {}): Promise<Message> {
  let response: Response;
  try {
    response = await fetch(`${base.replace(/\/$/, "")}/${service}/${method}`, {
      method: "POST",
      headers: { "content-type": "application/grpc-web+proto", "x-grpc-web": "1", accept: "application/grpc-web+proto", ...headers },
      body: frame(request),
      credentials: "omit",
      cache: "no-store",
      referrerPolicy: "no-referrer",
      ...(signal ? { signal } : {}),
    });
  } catch (e) {
    if (signal?.aborted) {
      throw new RpcError(Code.Cancelled, "Cancelled.");
    }
    throw new RpcError(Code.Unavailable, "Can't reach the server. Check your connection and try again.");
  }
  const body = new Uint8Array(await response.arrayBuffer());
  const { messages, trailers } = parseStream(body);
  check(response, trailers);
  return Message.decode(messages[0] ?? new Uint8Array(0));
}

/** A server-streaming call, read whole: every message the server sent. */
export async function callStream(base: string, service: string, method: string, request: Uint8Array, headers: Record<string, string> = {}): Promise<Message[]> {
  let response: Response;
  try {
    response = await fetch(`${base.replace(/\/$/, "")}/${service}/${method}`, {
      method: "POST",
      headers: { "content-type": "application/grpc-web+proto", "x-grpc-web": "1", accept: "application/grpc-web+proto", ...headers },
      body: frame(request),
      credentials: "omit",
      cache: "no-store",
      referrerPolicy: "no-referrer",
    });
  } catch {
    throw new RpcError(Code.Unavailable, "Can't reach the server. Check your connection and try again.");
  }
  const { messages, trailers } = parseStream(new Uint8Array(await response.arrayBuffer()));
  check(response, trailers);
  return messages.map((m) => Message.decode(m));
}

function check(response: Response, trailers: Map<string, string>): void {
  const status = Number(response.headers.get("grpc-status") ?? trailers.get("grpc-status") ?? (response.ok ? "0" : "14"));
  if (status !== 0) {
    const text = response.headers.get("grpc-message") ?? trailers.get("grpc-message") ?? "";
    throw new RpcError(status, decodeURIComponent(text) || `The server refused the request (${status}).`);
  }
}
