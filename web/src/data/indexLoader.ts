import { decodeCompactRepo } from '../core/compactIndex.ts';
import { type CompactRepoFile, type IndexManifest, type ManifestRepoEntry, type PackageRow, type RepoMeta } from '../core/types.ts';

const CACHE_NAME = 'cydl-index-v1';

export interface LoadedRepoChunk {
  readonly meta: RepoMeta;
  readonly packages: PackageRow[];
  readonly fromCache: boolean;
}

async function sha256Hex(buffer: ArrayBuffer): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', buffer);
  const bytes = new Uint8Array(digest);
  let hex = '';
  for (let i = 0; i < bytes.length; i++) {
    hex += bytes[i].toString(16).padStart(2, '0');
  }
  return hex;
}

async function verifySha256IfAvailable(buffer: ArrayBuffer, expected?: string): Promise<boolean> {
  if (!expected || !/^[a-f0-9]{64}$/i.test(expected)) return true;
  if (typeof crypto === 'undefined' || !crypto.subtle?.digest) return true;
  const actual = await sha256Hex(buffer);
  return actual.toLowerCase() === expected.toLowerCase();
}

async function pruneOldCacheEntries(cache: Cache, url: string, keepKey: string): Promise<void> {
  try {
    const baseHref = new URL(url, window.location.href);
    const keepHref = new URL(keepKey, window.location.href).href;
    const keys = await cache.keys();
    for (const req of keys) {
      const reqUrl = new URL(req.url);
      if (reqUrl.origin === baseHref.origin && reqUrl.pathname === baseHref.pathname && req.url !== keepHref) {
        await cache.delete(req);
      }
    }
  } catch {
    // ignore cleanup failures
  }
}

async function fetchJsonWithCache<T>(
  url: string,
  cacheKey?: string,
  expectedSha256?: string,
): Promise<{ data: T; fromCache: boolean }> {
  let cache: Cache | null = null;
  if (typeof caches !== 'undefined' && cacheKey) {
    try {
      cache = await caches.open(CACHE_NAME);
    } catch {
      cache = null;
    }
    if (cache) {
      try {
        const cached = await cache.match(cacheKey);
        if (cached) {
          const buf = await cached.arrayBuffer();
          if (await verifySha256IfAvailable(buf, expectedSha256)) {
            const text = new TextDecoder('utf-8').decode(buf);
            return { data: JSON.parse(text) as T, fromCache: true };
          }
          await cache.delete(cacheKey);
        }
      } catch {
        // Delete corrupt entry but keep the cache handle so the fresh network response is stored back
        try {
          await cache.delete(cacheKey);
        } catch {
          // ignore
        }
      }
    }
  }

  const resp = await fetch(url, { cache: cacheKey ? 'force-cache' : 'no-cache' });
  if (!resp.ok) {
    throw new Error(`HTTP ${resp.status} for ${url}`);
  }
  const buf = await resp.arrayBuffer();
  if (!(await verifySha256IfAvailable(buf, expectedSha256))) {
    throw new Error(`SHA-256 mismatch for ${url}`);
  }

  const text = new TextDecoder('utf-8').decode(buf);
  const data = JSON.parse(text) as T;

  if (cache && cacheKey) {
    try {
      await cache.put(
        cacheKey,
        new Response(buf, { headers: { 'Content-Type': 'application/json; charset=utf-8' } }),
      );
      await pruneOldCacheEntries(cache, url, cacheKey);
    } catch {
      // ignore quota/security errors
    }
  }
  return { data, fromCache: false };
}

export async function loadManifest(basePath = './data'): Promise<IndexManifest> {
  const resp = await fetch(`${basePath}/manifest.json`, { cache: 'no-cache' });
  if (!resp.ok) throw new Error(`HTTP ${resp.status} loading manifest.json`);
  return (await resp.json()) as IndexManifest;
}

export async function loadRepoChunk(entry: ManifestRepoEntry, basePath = './data'): Promise<LoadedRepoChunk> {
  const url = `${basePath}/${entry.file}`;
  const key = entry.sha256 ? `${url}?sha=${entry.sha256.slice(0, 12)}` : url;
  const { data, fromCache } = await fetchJsonWithCache<CompactRepoFile>(url, key, entry.sha256);
  const decoded = decodeCompactRepo(data);
  return {
    meta: decoded.meta,
    packages: decoded.packages,
    fromCache,
  };
}

export async function clearIndexCache(): Promise<void> {
  if (typeof caches === 'undefined') return;
  try {
    await caches.delete(CACHE_NAME);
  } catch {
    // ignore
  }
}
