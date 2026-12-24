import { type RepoLayout } from './types.ts';

export interface NormalizedSourceResult {
  readonly ok: boolean;
  readonly normalized: string;
  readonly error?: string;
}

export function normalizeSourceUrl(input: string | null | undefined): NormalizedSourceResult {
  let text = (input ?? '').trim();
  if (!text) return { ok: false, normalized: '', error: 'Address is empty' };

  if (text.startsWith('//')) text = `http:${text}`;
  if (!text.includes('://')) text = `http://${text}`;

  let url: URL;
  try {
    url = new URL(text);
  } catch {
    return { ok: false, normalized: '', error: 'Invalid URL' };
  }

  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    return { ok: false, normalized: '', error: `Unsupported scheme: ${url.protocol}` };
  }
  if (!url.hostname) {
    return { ok: false, normalized: '', error: 'Missing host' };
  }
  if (url.search || url.hash) {
    return { ok: false, normalized: '', error: 'Source URL must not contain query or fragment' };
  }

  const pathname = url.pathname.replace(/\/+$/, '');
  const normalized = `${url.protocol}//${url.host.toLowerCase()}${pathname}`;
  return { ok: true, normalized };
}

export function deriveRepoName(normalizedUrl: string): string {
  try {
    const url = new URL(normalizedUrl);
    const host = url.hostname.replace(/^www\./i, '');
    return host || 'custom-repo';
  } catch {
    return 'custom-repo';
  }
}

export function sanitizeRepoName(name: string): string {
  return name.trim().replace(/\s+/g, '-');
}

export function makeUniqueRepoName(baseName: string, existing: ReadonlySet<string>): string {
  const clean = sanitizeRepoName(baseName) || 'custom-repo';
  if (!existing.has(clean)) return clean;
  for (let i = 2; i < 10_000; i++) {
    const candidate = `${clean}-${i}`;
    if (!existing.has(candidate)) return candidate;
  }
  return `${clean}-${Date.now().toString(36)}`;
}

export function buildIndexCandidateUrls(
  baseUrl: string,
  layout: RepoLayout,
  suite?: string,
  component?: string,
  architecture = 'iphoneos-arm',
): string[] {
  const root = baseUrl.replace(/\/+$/, '');
  const stem =
    layout === 'dists' && suite && component
      ? `${root}/dists/${suite}/` + `${component}/binary-${architecture}`
      : root;
  return [`${stem}/Packages.gz`, `${stem}/Packages.bz2`, `${stem}/Packages`];
}

export function buildDebUrl(baseUrl: string, filename: string): string {
  if (!filename) return '';
  if (/^https?:\/\//i.test(filename)) return filename;
  const root = baseUrl.replace(/\/+$/, '');
  const rel = filename.replace(/^\.\//, '').replace(/^\/+/, '');
  return `${root}/${rel}`;
}
