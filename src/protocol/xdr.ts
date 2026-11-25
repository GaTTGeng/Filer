import { NfsException } from './models.ts';

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder('utf-8', { fatal: false });

/**
 * Encodes big-endian XDR values (RFC 4506) for ONC RPC messages.
 * Ported from NfsSharp.Protocol.XdrWriter.
 */
export class XdrWriter {
  private readonly chunks: Uint8Array[] = [];
  private totalLength = 0;

  /** Writes a boolean as a 32-bit value of 0 or 1. */
  bool(value: boolean): void {
    this.uint(value ? 1 : 0);
  }

  /** Writes a 32-bit unsigned integer in big-endian order. */
  uint(value: number): void {
    const buf = new Uint8Array(4);
    const view = new DataView(buf.buffer);
    view.setUint32(0, value >>> 0, false);
    this.push(buf);
  }

  /** Writes a 64-bit unsigned integer in big-endian order. */
  ulong(value: bigint): void {
    const buf = new Uint8Array(8);
    const view = new DataView(buf.buffer);
    view.setBigUint64(0, BigInt.asUintN(64, value), false);
    this.push(buf);
  }

  /** Writes raw bytes with no length prefix and no padding. */
  raw(data: Uint8Array): void {
    if (data.length === 0) return;
    this.push(new Uint8Array(data));
  }

  /** Writes fixed-size opaque bytes and pads to a 4-byte boundary. */
  fixedBytes(data: Uint8Array): void {
    this.raw(data);
    this.pad(data.length);
  }

  /** Writes a length-prefixed opaque value padded to a 4-byte boundary. */
  opaque(data: Uint8Array): void {
    this.uint(data.length);
    this.raw(data);
    this.pad(data.length);
  }

  /** Writes a UTF-8 string as a length-prefixed opaque value. */
  str(value: string): void {
    this.opaque(textEncoder.encode(value));
  }

  /** Returns the encoded message bytes. */
  toUint8Array(): Uint8Array {
    const out = new Uint8Array(this.totalLength);
    let offset = 0;
    for (const chunk of this.chunks) {
      out.set(chunk, offset);
      offset += chunk.length;
    }
    return out;
  }

  private push(bytes: Uint8Array): void {
    this.chunks.push(bytes);
    this.totalLength += bytes.length;
  }

  private pad(length: number): void {
    const padLen = (4 - (length & 3)) & 3;
    if (padLen > 0) {
      this.push(new Uint8Array(padLen));
    }
  }
}

/**
 * Decodes big-endian XDR values (RFC 4506) from an RPC message buffer.
 * Ported from NfsSharp.Protocol.XdrReader.
 */
export class XdrReader {
  private static readonly MAX_OPAQUE_LENGTH = 64 * 1024 * 1024;
  private readonly buffer: Uint8Array;
  private readonly view: DataView;
  private position = 0;

  constructor(buffer: Uint8Array) {
    this.buffer = buffer;
    this.view = new DataView(buffer.buffer, buffer.byteOffset, buffer.byteLength);
  }

  /** Bytes not yet consumed from the buffer. */
  get remaining(): number {
    return this.buffer.length - this.position;
  }

  /** Reads a big-endian 32-bit unsigned integer. */
  uint(): number {
    this.ensure(4);
    const value = this.view.getUint32(this.position, false);
    this.position += 4;
    return value;
  }

  /** Reads a big-endian 64-bit unsigned integer. */
  ulong(): bigint {
    this.ensure(8);
    const value = this.view.getBigUint64(this.position, false);
    this.position += 8;
    return value;
  }

  /** Reads a boolean; wire values other than 0 or 1 are rejected. */
  bool(): boolean {
    const value = this.uint();
    if (value === 0) return false;
    if (value === 1) return true;
    throw new NfsException(`Malformed XDR boolean value: ${value}.`);
  }

  /** Reads a length-prefixed opaque value up to maxLength bytes. */
  opaque(maxLength = XdrReader.MAX_OPAQUE_LENGTH): Uint8Array {
    const length = this.checkedLength(this.uint(), maxLength);
    this.ensure(length);
    const data = this.buffer.slice(this.position, this.position + length);
    this.position += length;
    this.skipPad(length);
    return data;
  }

  /** Reads fixed-size opaque bytes and consumes trailing padding. */
  fixedBytes(length: number): Uint8Array {
    if (length < 0) {
      throw new NfsException(`Invalid XDR fixed byte length: ${length}.`);
    }
    this.ensure(length);
    const data = this.buffer.slice(this.position, this.position + length);
    this.position += length;
    this.skipPad(length);
    return data;
  }

  /** Reads a UTF-8 string encoded as a length-prefixed opaque value. */
  str(): string {
    return textDecoder.decode(this.opaque());
  }

  /** Returns all unread bytes and advances to the end of the buffer. */
  readRemainingBytes(): Uint8Array {
    const data = this.buffer.slice(this.position);
    this.position = this.buffer.length;
    return data;
  }

  /** Skips a length-prefixed opaque value up to maxLength bytes. */
  skipOpaque(maxLength = XdrReader.MAX_OPAQUE_LENGTH): void {
    const length = this.checkedLength(this.uint(), maxLength);
    this.ensure(length);
    this.position += length;
    this.skipPad(length);
  }

  private checkedLength(value: number, maxLength: number): number {
    if (maxLength < 0 || maxLength > XdrReader.MAX_OPAQUE_LENGTH) {
      throw new RangeError(`Invalid maxLength: ${maxLength}`);
    }
    if (value > maxLength) {
      throw new NfsException(`XDR opaque length is too large: ${value}.`);
    }
    return value;
  }

  private skipPad(length: number): void {
    const pad = (4 - (length & 3)) & 3;
    this.ensure(pad);
    for (let i = 0; i < pad; i++) {
      if (this.buffer[this.position + i] !== 0) {
        throw new NfsException('Malformed XDR padding. Padding bytes must be zero.');
      }
    }
    this.position += pad;
  }

  private ensure(count: number): void {
    if (count < 0 || count > this.remaining) {
      throw new NfsException(
        `Malformed XDR payload. Need ${count} bytes, only ${this.remaining} left.`
      );
    }
  }
}

export function bytesToHex(bytes: Uint8Array): string {
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join(' ');
}

export function hexToBytes(hex: string): Uint8Array {
  const cleaned = hex.replace(/[^0-9a-fA-F]/g, '');
  if (cleaned.length % 2 !== 0) {
    throw new NfsException('Hex string must have an even number of hex digits.');
  }
  const out = new Uint8Array(cleaned.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(cleaned.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}
