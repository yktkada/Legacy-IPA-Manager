import { decodeCompactRepo } from '../core/compactIndex.ts';
import { type CompactRepoFile, type IndexManifest, type ManifestRepoEntry, type PackageRow, type RepoMeta } from '../core/types.ts';

const CACHE_NAME = 'cydl-index-v1';

export interface LoadedRepoChunk {
  readonly meta: RepoMeta;
  readonly packages: PackageRow[];
  readonly fromCache: boolean;
}

async function fetchJsonWithCache<T>(url: string, cacheKey?: string): Promise<{ data: T; fromCache: boolean }> {
  const hasCache = typeof caches !== 'undefined' && Boolean(cacheKey);
  if (hasCache) {
    try {
      const cache = await caches.open(CACHE_NAME);
      const cached = await cache.match(cacheKey!);
      if (cached) {
        return { data: (await cached.json()) as T, fromCache: true };
      }
    } catch {
      // Cache Storage may be blocked in private/file contexts
    }
  }

  const resp = await fetch(url, { cache: cacheKey ? 'force-cache' : 'no-cache' });
  if (!resp.ok) {
    throw new Error(`HTTP ${resp.status} for ${url}`);
  }
  const cloned = hasCache ? resp.clone() : null;
  const data = (await resp.json()) as T;
  if (cloned && cacheKey) {
    try {
      const cache = await caches.open(CACHE_NAME);
      await cache.put(cacheKey, cloned);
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
  const { data, fromCache } = await fetchJsonWithCache<CompactRepoFile>(url, key);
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
