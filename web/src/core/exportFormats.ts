import { buildDebUrl, stripControlChars } from './sourceUrl.ts';
import { type PackageRow, type RepoMeta } from './types.ts';

export type ExportFormat = 'urls' | 'aria2c' | 'curl' | 'powershell';

const CYDIA_UA = 'Telesphoreo APT-HTTP/1.0.592';

function sanitizeUrlForScript(rawUrl: string): string {
  return stripControlChars(rawUrl).trim().replace(/\s/g, (ch) => encodeURIComponent(ch));
}

export function buildDownloadItems(
  ordered: readonly PackageRow[],
  repoMap: ReadonlyMap<string, RepoMeta>,
): Array<{ pkg: PackageRow; url: string; fileName: string }> {
  return ordered.map((pkg, idx) => {
    const repo = repoMap.get(pkg.repo);
    const rawUrl = repo ? buildDebUrl(repo.baseUrl, pkg.filename) : stripControlChars(pkg.filename).trim();
    const url = sanitizeUrlForScript(rawUrl);
    const prefix = String(idx + 1).padStart(2, '0');
    const safeId = stripControlChars(pkg.packageId).replace(/[^A-Za-z0-9._+-]/g, '_');
    const safeVer = stripControlChars(pkg.version).replace(/[^A-Za-z0-9._+~-]/g, '_');
    const fileName = `${prefix}_${safeId}_${safeVer}.deb`;
    return { pkg, url, fileName };
  });
}

function escapeShellSingle(value: string): string {
  return value.replace(/'/g, `'\\''`);
}

function escapePsSingle(value: string): string {
  return value.replace(/'/g, `''`);
}

export function formatExportText(
  format: ExportFormat,
  ordered: readonly PackageRow[],
  repoMap: ReadonlyMap<string, RepoMeta>,
): string {
  const items = buildDownloadItems(ordered, repoMap).filter((i) => i.url.length > 0);
  if (items.length === 0) return '';

  switch (format) {
    case 'urls':
      return items.map((i) => i.url).join('\n');

    case 'aria2c': {
      // Compatible with `aria2c -i urls.txt`
      const lines: string[] = [];
      for (const item of items) {
        lines.push(item.url);
        lines.push(`  out=${item.fileName}`);
        lines.push(`  user-agent=${CYDIA_UA}`);
        if (item.pkg.sha256 && /^[a-f0-9]{64}$/i.test(item.pkg.sha256)) {
          lines.push(`  checksum=sha-256=${item.pkg.sha256.toLowerCase()}`);
        }
      }
      return lines.join('\n');
    }

    case 'curl': {
      const lines = ['#!/usr/bin/env sh', 'set -eu', 'mkdir -p debs'];
      for (const item of items) {
        lines.push(
          `curl -fL -A '${CYDIA_UA}' -o 'debs/${escapeShellSingle(item.fileName)}' '${escapeShellSingle(item.url)}'`,
        );
      }
      return lines.join('\n');
    }

    case 'powershell': {
      const lines = [
        '$ErrorActionPreference = "Stop"',
        'New-Item -ItemType Directory -Force -Path "debs" | Out-Null',
      ];
      for (const item of items) {
        lines.push(
          `Invoke-WebRequest -Uri '${escapePsSingle(item.url)}' -UserAgent '${CYDIA_UA}' -OutFile 'debs\\${escapePsSingle(item.fileName)}'`,
        );
      }
      return lines.join('\n');
    }
  }
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  let val = bytes;
  let idx = 0;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return idx === 0 ? `${Math.round(val)} B` : `${val.toFixed(val >= 10 ? 1 : 2)} ${units[idx]}`;
}
