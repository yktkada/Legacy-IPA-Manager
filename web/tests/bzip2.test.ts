import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { decompressBzip2 } from '../src/data/bzip2.ts';
import { parsePackagesTextToRows } from '../src/core/compactIndex.ts';

describe('bzip2 decoder', () => {
  it('decompresses real sample-utf8.bz2 byte-for-byte', () => {
    const base = resolve(process.cwd(), '../tests/IdeviceGui.Tests/CyDownload/Fixtures');
    const compressed = new Uint8Array(readFileSync(resolve(base, 'sample-utf8.bz2')));
    const expected = readFileSync(resolve(base, 'sample-utf8.txt'), 'utf-8').replace(/\r\n/g, '\n');
    const actual = new TextDecoder('utf-8').decode(decompressBzip2(compressed));
    expect(actual).toBe(expected);
  });

  it('decompresses real saurik-Packages.bz2 and parses packages cleanly', () => {
    const bzPath = resolve(process.cwd(), '../tests/IdeviceGui.Tests/CyDownload/Fixtures/saurik-Packages.bz2');
    const compressed = new Uint8Array(readFileSync(bzPath));
    const text = new TextDecoder('utf-8').decode(decompressBzip2(compressed));
    const rows = parsePackagesTextToRows(text, 'saurik');
    expect(rows.length).toBeGreaterThan(200);
    expect(rows.some((r) => r.packageId === 'cydia' || r.packageId === 'mobilesubstrate')).toBe(true);
  });
});
