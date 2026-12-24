/**
 * Decompress raw bytes for `.gz` (native DecompressionStream, 0 KB bundle cost)
 * and `.bz2` (lazy-loaded pure JS decoder ONLY when user imports/fetches .bz2).
 */
export async function decodeIndexBytes(bytes: Uint8Array, hintName = ''): Promise<string> {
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
    raw = new Uint8Array(await new Response(stream).arrayBuffer());
  } else if (isBz2) {
    const mod = await import('./bzip2.ts');
    raw = mod.decompressBzip2(bytes);
  } else {
    raw = bytes;
  }

  return new TextDecoder('utf-8', { fatal: false }).decode(raw);
}
