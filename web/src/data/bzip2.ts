/**
 * Self-contained pure TypeScript bzip2 decoder (standard BZh1..BZh9 streams).
 * Lazy-loaded via dynamic `import()` ONLY when a user imports/fetches a `.bz2` file,
 * keeping initial bundle size at 0 KB.
 */

const BLOCK_MAGIC_HI = 0x314159;
const BLOCK_MAGIC_LO = 0x265359;
const EOS_MAGIC_HI = 0x177245;
const EOS_MAGIC_LO = 0x385090;

class BitReader {
  private readonly buf: Uint8Array;
  private bytePos = 0;
  private bitBuf = 0;
  private bitCount = 0;

  constructor(buf: Uint8Array) {
    this.buf = buf;
  }

  readBits(n: number): number {
    if (n === 32) {
      return (((this.readBits(16) << 16) | this.readBits(16)) >>> 0);
    }
    while (this.bitCount < n) {
      if (this.bytePos >= this.buf.length) {
        throw new Error('Unexpected end of bzip2 stream');
      }
      this.bitBuf = (this.bitBuf << 8) | this.buf[this.bytePos++];
      this.bitCount += 8;
    }
    this.bitCount -= n;
    return (this.bitBuf >>> this.bitCount) & ((1 << n) - 1);
  }

  readBit(): number {
    if (this.bitCount === 0) {
      if (this.bytePos >= this.buf.length) {
        throw new Error('Unexpected end of bzip2 stream');
      }
      this.bitBuf = this.buf[this.bytePos++];
      this.bitCount = 8;
    }
    this.bitCount--;
    return (this.bitBuf >>> this.bitCount) & 1;
  }
}

interface HuffTable {
  limit: Int32Array;
  base: Int32Array;
  perm: Int32Array;
  minLen: number;
}

function buildHuffTable(lengths: Uint8Array, alphaSize: number): HuffTable {
  let minLen = 20;
  let maxLen = 0;
  for (let i = 0; i < alphaSize; i++) {
    const l = lengths[i];
    if (l < minLen) minLen = l;
    if (l > maxLen) maxLen = l;
  }

  const limit = new Int32Array(21);
  const base = new Int32Array(21);
  const perm = new Int32Array(alphaSize);

  let pp = 0;
  for (let i = minLen; i <= maxLen; i++) {
    for (let j = 0; j < alphaSize; j++) {
      if (lengths[j] === i) perm[pp++] = j;
    }
  }

  for (let i = 0; i < alphaSize; i++) {
    base[lengths[i] + 1]++;
  }
  for (let i = 1; i <= 20; i++) {
    base[i] += base[i - 1];
  }

  let vec = 0;
  for (let i = minLen; i <= maxLen; i++) {
    vec += base[i + 1] - base[i];
    limit[i] = vec - 1;
    vec <<= 1;
  }
  for (let i = minLen + 1; i <= maxLen; i++) {
    base[i] = ((limit[i - 1] + 1) << 1) - base[i];
  }

  return { limit, base, perm, minLen };
}

function readSymbol(br: BitReader, table: HuffTable): number {
  let zn = table.minLen;
  let zvec = br.readBits(zn);
  while (zvec > table.limit[zn]) {
    zn++;
    if (zn > 20) throw new Error('Invalid bzip2 Huffman code');
    zvec = (zvec << 1) | br.readBit();
  }
  const idx = zvec - table.base[zn];
  if (idx < 0 || idx >= table.perm.length) {
    throw new Error('Corrupt bzip2 Huffman index');
  }
  return table.perm[idx];
}

// Standard bzip2 CRC-32 table (polynomial 0x04c11db7, MSB-first)
const CRC_TABLE = (() => {
  const t = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let r = i << 24;
    for (let j = 0; j < 8; j++) {
      r = (r & 0x80000000) !== 0 ? ((r << 1) ^ 0x04c11db7) >>> 0 : (r << 1) >>> 0;
    }
    t[i] = r >>> 0;
  }
  return t;
})();

function crcUpdate(crc: number, byte: number): number {
  return (((crc << 8) >>> 0) ^ CRC_TABLE[((crc >>> 24) ^ byte) & 0xff]) >>> 0;
}

export function decompressBzip2(input: Uint8Array, maxBytes = 64 * 1024 * 1024): Uint8Array {
  if (input.length < 10 || input[0] !== 0x42 || input[1] !== 0x5a || input[2] !== 0x68) {
    throw new Error('Not a valid bzip2 stream (bad header)');
  }
  const level = input[3] - 0x30;
  if (level < 1 || level > 9) {
    throw new Error(`Unsupported bzip2 block size level: ${level}`);
  }

  const maxBlockSize = level * 100_000;
  const br = new BitReader(input.subarray(4));
  const chunks: Uint8Array[] = [];
  let totalOut = 0;
  let combinedCrc = 0;

  while (true) {
    const hi = br.readBits(24);
    const lo = br.readBits(24);

    if (hi === EOS_MAGIC_HI && lo === EOS_MAGIC_LO) {
      const storedCombined = br.readBits(32) >>> 0;
      if (storedCombined !== (combinedCrc >>> 0)) {
        // Warn only if needed; throw for strict integrity
        throw new Error('bzip2 combined CRC mismatch');
      }
      break;
    }

    if (hi !== BLOCK_MAGIC_HI || lo !== BLOCK_MAGIC_LO) {
      throw new Error('Invalid bzip2 block magic');
    }

    const blockCrc = br.readBits(32) >>> 0;
    const randomized = br.readBit();
    if (randomized !== 0) {
      throw new Error('Randomized bzip2 blocks are not supported');
    }
    const origPtr = br.readBits(24);

    // Symbol presence bitmap
    const inUse16 = br.readBits(16);
    const seqToUnseq = new Uint8Array(256);
    let nInUse = 0;
    for (let i = 0; i < 16; i++) {
      if ((inUse16 & (1 << (15 - i))) !== 0) {
        const sub = br.readBits(16);
        for (let j = 0; j < 16; j++) {
          if ((sub & (1 << (15 - j))) !== 0) {
            seqToUnseq[nInUse++] = i * 16 + j;
          }
        }
      }
    }
    if (nInUse === 0) throw new Error('Empty bzip2 symbol table');

    const alphaSize = nInUse + 2;
    const nGroups = br.readBits(3);
    if (nGroups < 2 || nGroups > 6) throw new Error('Invalid bzip2 Huffman group count');
    const nSelectors = br.readBits(15);
    if (nSelectors < 1) throw new Error('Invalid bzip2 selector count');

    const selectorMtf = new Uint8Array(nSelectors);
    for (let i = 0; i < nSelectors; i++) {
      let j = 0;
      while (br.readBit() === 1) {
        j++;
        if (j >= nGroups) throw new Error('Corrupt bzip2 selector MTF');
      }
      selectorMtf[i] = j;
    }

    const pos = new Uint8Array(nGroups);
    for (let i = 0; i < nGroups; i++) pos[i] = i;
    const selector = new Uint8Array(nSelectors);
    for (let i = 0; i < nSelectors; i++) {
      let v = selectorMtf[i];
      const tmp = pos[v];
      while (v > 0) {
        pos[v] = pos[v - 1];
        v--;
      }
      pos[0] = tmp;
      selector[i] = tmp;
    }

    const tables: HuffTable[] = [];
    for (let t = 0; t < nGroups; t++) {
      let curr = br.readBits(5);
      const lens = new Uint8Array(alphaSize);
      for (let i = 0; i < alphaSize; i++) {
        while (br.readBit() === 1) {
          curr += br.readBit() === 0 ? 1 : -1;
        }
        if (curr < 1 || curr > 20) throw new Error('Corrupt bzip2 Huffman code length');
        lens[i] = curr;
      }
      tables.push(buildHuffTable(lens, alphaSize));
    }

    // Decode MTF + RLE2 into BWT buffer
    const yy = new Uint8Array(nInUse);
    for (let i = 0; i < nInUse; i++) yy[i] = i;

    const ll = new Uint8Array(maxBlockSize);
    const unzftab = new Int32Array(256);
    let nblock = 0;
    const eob = nInUse + 1;

    let groupPos = 0;
    let groupNo = -1;
    let curTable = tables[0];

    const nextSym = (): number => {
      if (groupPos === 0) {
        groupNo++;
        if (groupNo >= nSelectors) throw new Error('bzip2 selector overflow');
        curTable = tables[selector[groupNo]];
        groupPos = 50;
      }
      groupPos--;
      return readSymbol(br, curTable);
    };

    let sym = nextSym();
    while (sym !== eob) {
      if (sym === 0 || sym === 1) {
        let es = -1;
        let N = 1;
        while (sym === 0 || sym === 1) {
          es += sym === 0 ? N : N * 2;
          N *= 2;
          sym = nextSym();
        }
        es++;
        const ch = seqToUnseq[yy[0]];
        unzftab[ch] += es;
        if (nblock + es > maxBlockSize) throw new Error('bzip2 block overflow');
        ll.fill(ch, nblock, nblock + es);
        nblock += es;
      } else {
        let nn = sym - 1;
        if (nn >= nInUse) throw new Error('bzip2 MTF index out of bounds');
        const tmp = yy[nn];
        for (let i = nn; i > 0; i--) yy[i] = yy[i - 1];
        yy[0] = tmp;
        const ch = seqToUnseq[tmp];
        unzftab[ch]++;
        if (nblock >= maxBlockSize) throw new Error('bzip2 block overflow');
        ll[nblock++] = ch;
        sym = nextSym();
      }
    }

    if (origPtr >= nblock) throw new Error('bzip2 origPtr out of bounds');

    // Inverse BWT
    const cftab = new Int32Array(257);
    for (let i = 1; i <= 256; i++) cftab[i] = unzftab[i - 1] + cftab[i - 1];

    const tt = new Uint32Array(nblock);
    for (let i = 0; i < nblock; i++) {
      const ch = ll[i];
      tt[cftab[ch]++] = i;
    }

    // RLE1 decode + CRC check
    const out: number[] = [];
    let tPos = tt[origPtr];
    let crc = 0xffffffff;
    let i = 0;
    let stateOutLen = 0;
    let prev = -1;

    while (i < nblock) {
      const b = ll[tPos];
      tPos = tt[tPos];
      i++;
      if (stateOutLen === 4) {
        if (totalOut + out.length + b > maxBytes) {
          throw new Error(`Decompressed bzip2 exceeds limit (${maxBytes} bytes)`);
        }
        for (let r = 0; r < b; r++) {
          out.push(prev);
          crc = crcUpdate(crc, prev);
        }
        stateOutLen = 0;
        prev = -1;
      } else {
        if (totalOut + out.length + 1 > maxBytes) {
          throw new Error(`Decompressed bzip2 exceeds limit (${maxBytes} bytes)`);
        }
        out.push(b);
        crc = crcUpdate(crc, b);
        if (b === prev) {
          stateOutLen++;
        } else {
          prev = b;
          stateOutLen = 1;
        }
      }
    }

    const computedCrc = (~crc) >>> 0;
    if (computedCrc !== blockCrc) {
      throw new Error('bzip2 block CRC mismatch');
    }
    combinedCrc = (((combinedCrc << 1) | (combinedCrc >>> 31)) ^ computedCrc) >>> 0;

    const chunk = Uint8Array.from(out);
    chunks.push(chunk);
    totalOut += chunk.length;
  }

  const result = new Uint8Array(totalOut);
  let offset = 0;
  for (const c of chunks) {
    result.set(c, offset);
    offset += c.length;
  }
  return result;
}
