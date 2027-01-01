/** Default max uncompressed size for imported/fetched index files (64 MB). */
export const MAX_DECOMPRESSED_BYTES = 64 * 1024 * 1024;

/**
 * Decompress raw bytes for `.gz` (native DecompressionStream, 0 KB bundle cost)
 * and `.bz2` (lazy-loaded pure JS decoder ONLY when user imports/fetches .bz2).
 * Enforces `maxBytes` to protect against decompression bombs.
 */
export async function decodeIndexBytes(
  bytes: Uint8Array,
  hintName = '',
  maxBytes = MAX_DECOMPRESSED_BYTES,
): Promise<string> {
  const isGz = (bytes.length >= 2 && bytes[0] === 0x1f && bytes[1] === 0x8b) || hintName.toLowerCase().endsWith('.gz');
  const isBz2 =
    (bytes.length >= 3 && bytes[0] === 0x42 && bytes[1] === 0x5a && bytes[2] === 0x68) ||
    hintName.toLowerCase().endsWith('.bz2');

  let raw: Uint8Array;
  if (isGz) {
    if (typeof DecompressionStream === 'undefined') {
      throw new Error('Browser does not support DecompressionStream("gzip").');
    }
    const stream = new Blob([bytes.slice().buffer]).stream().pipeThrough(new DecompressionStream('gzip'));
    const reader = stream.getReader();
    const chunks: Uint8Array[] = [];
    let total = 0;
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel();
        throw new Error(`Decompressed gzip exceeds limit (${maxBytes} bytes)`);
      }
      chunks.push(value);
    }
    raw = new Uint8Array(total);
    let offset = 0;
    for (const c of chunks) {
      raw.set(c, offset);
      offset += c.byteLength;
    }
  } else if (isBz2) {
    const mod = await import('./bzip2.ts');
    raw = mod.decompressBzip2(bytes, maxBytes);
  } else {
    if (bytes.byteLength > maxBytes) {
      throw new Error(`Index file exceeds limit (${maxBytes} bytes)`);
    }
    raw = bytes;
  }

  return new TextDecoder('utf-8', { fatal: false }).decode(raw);
}
