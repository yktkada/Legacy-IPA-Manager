import { getControlField, parseControlFile } from './controlParser.ts';
import { parseMinIos } from './minIos.ts';
import { type CompactPackageTuple, type CompactRepoFile, type PackageRow, type RepoMeta } from './types.ts';

export function buildSearchText(pkg: PackageRow): string {
  return `${pkg.name}\n${pkg.packageId}\n${pkg.section}\n${pkg.description}\n${pkg.repo}`.toLowerCase();
}

export function decodeCompactRepo(data: CompactRepoFile): { meta: RepoMeta; packages: PackageRow[] } {
  if (!data || typeof data !== 'object' || !Array.isArray(data.packages)) {
    throw new Error('Invalid compact JSON index: missing packages array');
  }
  if (typeof data.repo !== 'string' || !data.repo.trim()) {
    throw new Error('Invalid compact JSON index: missing repo name');
  }
  if (typeof data.baseUrl !== 'string' || !data.baseUrl.trim()) {
    throw new Error('Invalid compact JSON index: missing baseUrl');
  }

  const packages: PackageRow[] = [];
  const archDefault = typeof data.architecture === 'string' && data.architecture ? data.architecture : 'iphoneos-arm';
  for (let i = 0; i < data.packages.length; i++) {
    const t = data.packages[i];
    if (!Array.isArray(t) || t.length < 11) continue;
    const pkgId = typeof t[0] === 'string' ? t[0] : '';
    const ver = typeof t[2] === 'string' ? t[2] : '';
    if (!pkgId || !ver) continue;
    const rawSize = typeof t[9] === 'number' && Number.isFinite(t[9]) && t[9] > 0 ? t[9] : 0;
    const row: PackageRow = {
      packageId: pkgId,
      name: typeof t[1] === 'string' && t[1] ? t[1] : pkgId,
      version: ver,
      section: typeof t[3] === 'string' ? t[3] : '',
      description: typeof t[4] === 'string' ? t[4] : '',
      depends: typeof t[5] === 'string' ? t[5] : '',
      preDepends: typeof t[6] === 'string' ? t[6] : '',
      provides: typeof t[7] === 'string' ? t[7] : '',
      filename: typeof t[8] === 'string' ? t[8] : '',
      size: rawSize,
      sha256: typeof t[10] === 'string' ? t[10] : '',
      repo: data.repo,
      minIos: typeof t[11] === 'string' ? t[11] : '',
      architecture: typeof t[12] === 'string' && t[12] ? t[12] : archDefault,
    };
    row.searchText = buildSearchText(row);
    packages.push(row);
  }

  return {
    meta: {
      name: data.repo,
      baseUrl: data.baseUrl,
      layout: data.layout === 'dists' ? 'dists' : 'flat',
      suite: data.suite,
      component: data.component,
      architecture: archDefault,
      priority: typeof data.priority === 'number' && Number.isFinite(data.priority) ? data.priority : 100,
      pkgCount: packages.length,
      fetchedAt: data.fetchedAt,
      enabled: true,
    },
    packages,
  };
}

export function encodeCompactRepo(meta: RepoMeta, packages: readonly PackageRow[]): CompactRepoFile {
  const tuples: CompactPackageTuple[] = packages.map((p) => [
    p.packageId,
    p.name,
    p.version,
    p.section,
    p.description,
    p.depends,
    p.preDepends,
    p.provides,
    p.filename,
    p.size,
    p.sha256,
    p.minIos,
    p.architecture || meta.architecture || 'iphoneos-arm',
  ]);
  return {
    repo: meta.name,
    baseUrl: meta.baseUrl,
    layout: meta.layout,
    suite: meta.suite,
    component: meta.component,
    architecture: meta.architecture || 'iphoneos-arm',
    priority: meta.priority,
    fetchedAt: meta.fetchedAt ?? new Date().toISOString(),
    packages: tuples,
  };
}

export function parsePackagesTextToRows(text: string, repoName: string, defaultArch = 'iphoneos-arm'): PackageRow[] {
  const stanzas = parseControlFile(text);
  const rows: PackageRow[] = [];
  for (const s of stanzas) {
    const packageId = getControlField(s, 'package');
    const version = getControlField(s, 'version');
    if (!packageId || !version) continue;

    const depends = getControlField(s, 'depends');
    const preDepends = getControlField(s, 'pre-depends');
    const sizeStr = getControlField(s, 'size');
    const sizeNum = sizeStr ? Number.parseInt(sizeStr, 10) : 0;

    const row: PackageRow = {
      packageId,
      name: getControlField(s, 'name') || packageId,
      version,
      section: getControlField(s, 'section'),
      description: getControlField(s, 'description'),
      depends,
      preDepends,
      provides: getControlField(s, 'provides'),
      filename: getControlField(s, 'filename'),
      size: Number.isFinite(sizeNum) && sizeNum > 0 ? sizeNum : 0,
      sha256: getControlField(s, 'sha256'),
      repo: repoName,
      minIos: parseMinIos(preDepends ? `${preDepends}, ${depends}` : depends),
      architecture: getControlField(s, 'architecture') || defaultArch,
    };
    row.searchText = buildSearchText(row);
    rows.push(row);
  }
  return rows;
}

export function serializePackagesControl(packages: readonly PackageRow[]): string {
  const blocks: string[] = [];
  for (const p of packages) {
    const lines: string[] = [];
    lines.push(`Package: ${p.packageId}`);
    if (p.name && p.name !== p.packageId) lines.push(`Name: ${p.name}`);
    lines.push(`Version: ${p.version}`);
    lines.push(`Architecture: ${p.architecture || 'iphoneos-arm'}`);
    if (p.section) lines.push(`Section: ${p.section}`);
    if (p.preDepends) lines.push(`Pre-Depends: ${p.preDepends}`);
    if (p.depends) lines.push(`Depends: ${p.depends}`);
    if (p.provides) lines.push(`Provides: ${p.provides}`);
    if (p.filename) lines.push(`Filename: ${p.filename}`);
    if (p.size > 0) lines.push(`Size: ${p.size}`);
    if (p.sha256) lines.push(`SHA256: ${p.sha256}`);
    if (p.description) {
      const dLines = p.description.replace(/\r\n/g, '\n').split('\n');
      lines.push(`Description: ${dLines[0]}`);
      for (let i = 1; i < dLines.length; i++) {
        lines.push(dLines[i].length === 0 ? ' .' : ` ${dLines[i]}`);
      }
    }
    blocks.push(lines.join('\n'));
  }
  return blocks.join('\n\n') + (blocks.length > 0 ? '\n' : '');
}

export function parseDpkgStatusText(text: string): Record<string, string> {
  const out: Record<string, string> = {};
  for (const s of parseControlFile(text)) {
    const pkg = getControlField(s, 'package');
    const ver = getControlField(s, 'version');
    const status = getControlField(s, 'status');
    if (!pkg || !ver) continue;
    if (status && !status.toLowerCase().includes('installed')) continue;
    out[pkg] = ver;
  }
  return out;
}
