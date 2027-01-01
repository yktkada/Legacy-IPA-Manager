import { describe, expect, it } from 'vitest';
import { decodeCompactRepo } from '../src/core/compactIndex.ts';
import { formatExportText } from '../src/core/exportFormats.ts';
import { PackageIndex, resolveDependencies } from '../src/core/resolver.ts';
import { buildDebUrl } from '../src/core/sourceUrl.ts';
import { BasePackageProvider, BUILT_IN_TARGETS } from '../src/core/targets.ts';
import { topologicalSort } from '../src/core/topoSort.ts';
import { type CompactRepoFile, type PackageRow, type RepoMeta } from '../src/core/types.ts';
import { decodeIndexBytes } from '../src/data/decompress.ts';
import { normalizeTarget } from '../src/data/storage.ts';

function mkPkg(overrides: Partial<PackageRow> & Pick<PackageRow, 'packageId' | 'version'>): PackageRow {
  return {
    name: overrides.packageId,
    section: 'Tweaks',
    description: '',
    depends: '',
    preDepends: '',
    provides: '',
    filename: `debs/${overrides.packageId}.deb`,
    size: 100,
    sha256: '',
    repo: 'bigboss',
    minIos: '',
    architecture: 'iphoneos-arm',
    ...overrides,
  };
}

describe('Hardening & edge cases (W-2/W-5/W-6/W-7)', () => {
  it('validates compact JSON repo shape and drops malformed tuples', () => {
    expect(() => decodeCompactRepo({} as CompactRepoFile)).toThrow();
    expect(() => decodeCompactRepo({ packages: [] } as unknown as CompactRepoFile)).toThrow();
    const res = decodeCompactRepo({
      repo: 'test',
      baseUrl: 'http://example.com',
      layout: 'flat',
      architecture: 'iphoneos-arm',
      priority: 10,
      packages: [
        ['bad'] as unknown as CompactRepoFile['packages'][number],
        ['ok.pkg', 'OK', '1.0', '', '', '', '', '', 'ok.deb', -5, '', '', 'iphoneos-arm'],
      ],
    });
    expect(res.packages).toHaveLength(1);
    expect(res.packages[0].size).toBe(0);
  });

  it('normalizes corrupted localStorage TargetProfile safely', () => {
    expect(normalizeTarget(null)).toBeNull();
    expect(normalizeTarget({ id: 'x' })).toBeNull();
    const fixed = normalizeTarget({
      id: 'custom-1',
      iosVersion: '7.1.2',
      arches: 'not-an-array',
      extraInstalled: ['bad'],
      usePreset31: 'yes',
    });
    expect(fixed).not.toBeNull();
    expect(fixed!.arches).toEqual(['iphoneos-arm']);
    expect(fixed!.extraInstalled).toEqual({});
    expect(fixed!.usePreset31).toBe(true);
  });

  it('blocks path traversal and strips control chars/whitespace in URLs and exports', () => {
    expect(buildDebUrl('http://example.com/repo', '../../etc/passwd')).toBe('');
    expect(buildDebUrl('http://example.com/repo', 'debs/a\r\nb.deb')).toBe('http://example.com/repo/debs/ab.deb');
    const repos = new Map<string, RepoMeta>([
      [
        'bigboss',
        {
          name: 'bigboss',
          baseUrl: 'http://example.com/repo',
          layout: 'flat',
          architecture: 'iphoneos-arm',
          priority: 2,
          pkgCount: 1,
        },
      ],
    ]);
    const pkg = mkPkg({
      packageId: 'com.evil\r\nid',
      version: '1.0\n2',
      filename: 'debs/my app.deb\r\n  out=hijack',
    });
    const urls = formatExportText('urls', [pkg], repos);
    expect(urls).not.toMatch(/[\r\n]/);
    expect(urls).toContain('my%20app.deb');
    const aria = formatExportText('aria2c', [pkg], repos);
    expect(aria).toContain('my%20app.deb');
    expect(aria).not.toContain('\n  out=hijack\n  user-agent=');
  });

  it('enforces maxBytes cap during decompression', async () => {
    const big = new Uint8Array(1024);
    await expect(decodeIndexBytes(big, 'Packages', 100)).rejects.toThrow(/limit/i);
  });

  it('handles topoSort empty input and self-loop deterministically', () => {
    const emptyIdx = new PackageIndex([], new Map());
    expect(topologicalSort([], emptyIdx)).toEqual({ ordered: [], cycles: [] });

    const selfPkg = mkPkg({ packageId: 'self', version: '1.0', depends: 'self' });
    const idx = new PackageIndex([selfPkg], new Map([['bigboss', 2]]));
    const res = topologicalSort([selfPkg], idx);
    expect(res.ordered).toHaveLength(1);
    expect(res.cycles).toEqual([]);
  });

  it('fails cleanly when solver node limit or deadlineMs is exceeded', () => {
    const pkgs = [
      mkPkg({ packageId: 'a', version: '1.0', depends: 'b' }),
      mkPkg({ packageId: 'b', version: '1.0', depends: 'c' }),
      mkPkg({ packageId: 'c', version: '1.0' }),
    ];
    const idx = new PackageIndex(pkgs, new Map([['bigboss', 2]]));
    const base = new BasePackageProvider(BUILT_IN_TARGETS[0]);

    const okRes = resolveDependencies(idx, base, ['a'], { deadlineMs: 5000 });
    expect(okRes.ok).toBe(true);

    const limitRes = resolveDependencies(idx, base, ['a'], { maxNodes: 1 });
    expect(limitRes.ok).toBe(false);
    expect(limitRes.failureReason).toMatch(/Node limit exceeded/);

    // Force immediate timeout using a 65-node chain with deadlineMs: -1
    const chain: PackageRow[] = [];
    for (let i = 0; i < 70; i++) {
      chain.push(mkPkg({ packageId: `n${i}`, version: '1.0', depends: i < 69 ? `n${i + 1}` : '' }));
    }
    const chainIdx = new PackageIndex(chain, new Map([['bigboss', 2]]));
    const timeoutRes = resolveDependencies(chainIdx, base, ['n0'], { deadlineMs: -1 });
    expect(timeoutRes.ok).toBe(false);
    expect(timeoutRes.failureReason).toMatch(/timed out/i);
    expect(timeoutRes.unresolved).toEqual([]);
  });
});
