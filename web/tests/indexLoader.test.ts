import { createHash } from 'node:crypto';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CompactRepoFile, ManifestRepoEntry } from '../src/core/types.ts';
import { clearIndexCache, loadRepoChunk } from '../src/data/indexLoader.ts';

const ORIGIN = 'https://example.test';
const PAGE = `${ORIGIN}/index.html`;
const DATA = `${ORIGIN}/data`;

class FakeCache {
  private store = new Map<string, { url: string; body: Uint8Array }>();
  private readonly base: string;

  constructor(base: string) {
    this.base = base;
  }

  private abs(key: string | { url: string }): string {
    return typeof key === 'string' ? new URL(key, this.base).href : key.url;
  }

  async match(key: string | { url: string }): Promise<{ arrayBuffer: () => Promise<ArrayBuffer> } | undefined> {
    const entry = this.store.get(this.abs(key));
    if (!entry) return undefined;
    const copy = entry.body.slice();
    return { arrayBuffer: async () => copy.buffer as ArrayBuffer };
  }

  async put(key: string | { url: string }, response: Response): Promise<void> {
    const abs = this.abs(key);
    const body = new Uint8Array(await response.arrayBuffer());
    this.store.set(abs, { url: abs, body });
  }

  async delete(key: string | { url: string }): Promise<boolean> {
    return this.store.delete(this.abs(key));
  }

  async keys(): Promise<Array<{ url: string }>> {
    return [...this.store.values()].map((entry) => ({ url: entry.url }));
  }

  preload(relKey: string, bytes: Uint8Array): void {
    const abs = this.abs(relKey);
    this.store.set(abs, { url: abs, body: bytes });
  }

  has(relKey: string): boolean {
    return this.store.has(this.abs(relKey));
  }
}

let fakeCache: FakeCache;
let fetchMock: ReturnType<typeof vi.fn>;

function bytesOfText(text: string): Uint8Array {
  return new TextEncoder().encode(text);
}

function bytesOfCompact(doc: unknown): Uint8Array {
  return bytesOfText(JSON.stringify(doc));
}

function sha256Hex(bytes: Uint8Array): string {
  return createHash('sha256').update(bytes).digest('hex');
}

function compactDoc(): CompactRepoFile {
  return {
    repo: 'saurik',
    baseUrl: 'http://apt.saurik.com',
    layout: 'dists',
    architecture: 'iphoneos-arm',
    priority: 1,
    packages: [['com.saurik.test', 'Test', '1.0', 'Tweaks', '', '', '', '', 'debs/test.deb', 10, '', '', 'iphoneos-arm']],
  };
}

function makeEntry(sha256?: string, file = 'saurik.json'): ManifestRepoEntry {
  const base: ManifestRepoEntry = {
    name: 'saurik',
    baseUrl: 'http://apt.saurik.com',
    layout: 'dists',
    architecture: 'iphoneos-arm',
    priority: 1,
    pkgCount: 1,
    file,
  };
  return sha256 ? { ...base, sha256 } : base;
}

function responseOf(bytes: Uint8Array, status = 200): Response {
  return new Response(bytes.slice().buffer as ArrayBuffer, { status });
}

beforeEach(() => {
  fakeCache = new FakeCache(PAGE);
  vi.stubGlobal('window', { location: { href: PAGE } });
  vi.stubGlobal('caches', {
    open: vi.fn(async () => fakeCache),
    delete: vi.fn(async () => true),
  });
  fetchMock = vi.fn();
  vi.stubGlobal('fetch', fetchMock);
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('indexLoader cache paths (W-3 + 增补-24)', () => {
  it('returns valid cached chunk without fetching (sha verified)', async () => {
    const bytes = bytesOfCompact(compactDoc());
    const sha = sha256Hex(bytes);
    fakeCache.preload(`./data/saurik.json?sha=${sha.slice(0, 12)}`, bytes);

    const chunk = await loadRepoChunk(makeEntry(sha));

    expect(chunk.fromCache).toBe(true);
    expect(chunk.packages).toHaveLength(1);
    expect(chunk.packages[0].packageId).toBe('com.saurik.test');
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('deletes corrupt cached JSON (parse failure), keeps cache handle and stores fresh response', async () => {
    const validBytes = bytesOfCompact(compactDoc());
    const key = './data/saurik.json';
    fakeCache.preload(key, bytesOfText('{not-json'));
    const entry = makeEntry();

    fetchMock.mockResolvedValueOnce(responseOf(validBytes));

    const chunk = await loadRepoChunk(entry);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(chunk.fromCache).toBe(false);
    expect(chunk.packages).toHaveLength(1);
    expect(fakeCache.has(key)).toBe(true);
    const stored = await (await fakeCache.match(key))?.arrayBuffer();
    expect(stored ? sha256Hex(new Uint8Array(stored)) : '').toBe(sha256Hex(validBytes));
  });

  it('deletes cached entry whose sha256 no longer matches manifest and refetches', async () => {
    const validBytes = bytesOfCompact(compactDoc());
    const sha = sha256Hex(validBytes);
    const key = `./data/saurik.json?sha=${sha.slice(0, 12)}`;
    fakeCache.preload(key, bytesOfText('{"stale":true}'));
    fetchMock.mockResolvedValueOnce(responseOf(validBytes));

    const chunk = await loadRepoChunk(makeEntry(sha));

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(chunk.fromCache).toBe(false);
    expect(chunk.packages).toHaveLength(1);
  });

  it('rejects chunk whose sha256 mismatches manifest and does not cache it', async () => {
    const bytes = bytesOfCompact(compactDoc());
    const wrongSha = '0'.repeat(64);
    fetchMock.mockResolvedValueOnce(responseOf(bytes));

    await expect(loadRepoChunk(makeEntry(wrongSha))).rejects.toThrow(/SHA-256 mismatch/);
    expect(fakeCache.has(`./data/saurik.json?sha=${wrongSha.slice(0, 12)}`)).toBe(false);
  });

  it('prunes stale sha cache keys for the same file after put', async () => {
    const bytes = bytesOfCompact(compactDoc());
    const newSha = sha256Hex(bytes);
    const oldKey = './data/saurik.json?sha=oldoldoldold';
    const newKey = `./data/saurik.json?sha=${newSha.slice(0, 12)}`;
    fakeCache.preload(oldKey, bytesOfText('{}'));
    fetchMock.mockResolvedValueOnce(responseOf(bytes));

    const chunk = await loadRepoChunk(makeEntry(newSha));

    expect(chunk.fromCache).toBe(false);
    expect(fakeCache.has(newKey)).toBe(true);
    expect(fakeCache.has(oldKey)).toBe(false);
  });

  it('throws on non-2xx HTTP responses', async () => {
    fetchMock.mockResolvedValueOnce(responseOf(bytesOfText('nope'), 404));
    await expect(loadRepoChunk(makeEntry('a'.repeat(64)))).rejects.toThrow(/HTTP 404/);
  });

  it('clearIndexCache is a no-op when Cache Storage is unavailable', async () => {
    vi.stubGlobal('caches', undefined);
    await expect(clearIndexCache()).resolves.toBeUndefined();
  });
});