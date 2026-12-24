import { describe, expect, it } from 'vitest';
import { BasePackageProvider, BUILT_IN_TARGETS } from '../src/core/targets.ts';
import { PackageIndex, resolveDependencies } from '../src/core/resolver.ts';
import { topologicalSort } from '../src/core/topoSort.ts';
import { formatExportText } from '../src/core/exportFormats.ts';
import { type PackageRow, type RepoMeta } from '../src/core/types.ts';

function makePkg(overrides: Partial<PackageRow> & Pick<PackageRow, 'packageId' | 'version'>): PackageRow {
  return {
    name: overrides.packageId,
    section: 'Tweaks',
    description: '',
    depends: '',
    preDepends: '',
    provides: '',
    filename: `debs/${overrides.packageId}_${overrides.version}.deb`,
    size: 1000,
    sha256: '',
    repo: 'bigboss',
    minIos: '',
    architecture: 'iphoneos-arm',
    ...overrides,
  };
}

const priorities = new Map([
  ['saurik', 1],
  ['bigboss', 2],
]);

describe('DependencyResolver & TopologicalSorter', () => {
  it('backtracks from higher version when lower version satisfies downstream constraint', () => {
    const pkgs = [
      makePkg({ packageId: 'app', version: '2.0', depends: 'libfoo (>= 2.0), libbar' }),
      makePkg({ packageId: 'app', version: '1.0', depends: 'libfoo (>= 1.0), libbar' }),
      makePkg({ packageId: 'libfoo', version: '2.0' }),
      makePkg({ packageId: 'libfoo', version: '1.0' }),
      makePkg({ packageId: 'libbar', version: '1.0', depends: 'libfoo (<< 2.0)' }),
    ];
    const index = new PackageIndex(pkgs, priorities);
    const base = new BasePackageProvider(BUILT_IN_TARGETS[0]);
    const res = resolveDependencies(index, base, ['app']);
    expect(res.ok).toBe(true);
    const versions = new Map(res.toDownload.map((r) => [r.pkg.packageId, r.pkg.version]));
    expect(versions.get('app')).toBe('1.0');
    expect(versions.get('libfoo')).toBe('1.0');
    expect(versions.get('libbar')).toBe('1.0');

    const sorted = topologicalSort(
      res.toDownload.map((d) => d.pkg),
      index,
    );
    expect(sorted.cycles).toEqual([]);
    const order = sorted.ordered.map((p) => p.packageId);
    expect(order.indexOf('libfoo')).toBeLessThan(order.indexOf('libbar'));
    expect(order.indexOf('libbar')).toBeLessThan(order.indexOf('app'));
  });

  it('handles Provides deduplication, repo priority tie-break, and firmware pseudo-package', () => {
    const pkgs = [
      makePkg({ packageId: 'target', version: '1.0', depends: 'v1, v2, gsc.telephony, firmware (>= 6.0)' }),
      makePkg({ packageId: 'provider', version: '1.0', provides: 'v1, v2', repo: 'bigboss' }),
      makePkg({ packageId: 'provider', version: '1.0', provides: 'v1, v2', repo: 'saurik' }),
      makePkg({ packageId: 'firmware', version: '99.0', repo: 'saurik' }),
    ];
    const index = new PackageIndex(pkgs, priorities);
    const base41 = new BasePackageProvider(BUILT_IN_TARGETS.find((t) => t.id === 'iphone4-41')!);
    expect(resolveDependencies(index, base41, ['target']).ok).toBe(false);

    const base613 = new BasePackageProvider(BUILT_IN_TARGETS.find((t) => t.id === 'iphone4s-613')!);
    const okRes = resolveDependencies(index, base613, ['target']);
    expect(okRes.ok).toBe(true);
    expect(okRes.toDownload).toHaveLength(2);
    const prov = okRes.toDownload.find((d) => d.pkg.packageId === 'provider')!;
    expect(prov.pkg.repo).toBe('saurik');
  });

  it('handles real cyclic dependency without hanging and reports only true SCC cycle nodes', () => {
    const pkgs = [
      makePkg({ packageId: 'mobilesubstrate', version: '0.9.6301', depends: 'com.saurik.substrate.safemode' }),
      makePkg({ packageId: 'com.saurik.substrate.safemode', version: '0.9.6001', depends: 'mobilesubstrate' }),
      makePkg({ packageId: 'tweak', version: '1.0', depends: 'mobilesubstrate' }),
    ];
    const index = new PackageIndex(pkgs, priorities);
    const base = new BasePackageProvider(BUILT_IN_TARGETS[0]);
    const res = resolveDependencies(index, base, ['tweak']);
    expect(res.ok).toBe(true);
    expect(res.cycles).toEqual(['com.saurik.substrate.safemode ↔ mobilesubstrate']);

    const sorted = topologicalSort(
      res.toDownload.map((d) => d.pkg),
      index,
    );
    expect(sorted.ordered).toHaveLength(3);
    expect(sorted.cycles).toEqual(['com.saurik.substrate.safemode 0.9.6001', 'mobilesubstrate 0.9.6301']);
  });

  it('prefers saurik/bigboss for dependencies while keeping fallback and latest target behavior', () => {
    const prios = new Map([
      ['saurik', 1],
      ['bigboss', 2],
      ['aptgs', 3],
      ['cokepokes', 5],
    ]);
    const pkgs = [
      makePkg({ packageId: 'tweak-any', version: '1.0', depends: 'com.saurik.substrate.safemode', repo: 'bigboss' }),
      makePkg({
        packageId: 'tweak-strict',
        version: '1.0',
        depends: 'com.saurik.substrate.safemode (>= 0.9.6005)',
        repo: 'bigboss',
      }),
      makePkg({ packageId: 'com.saurik.substrate.safemode', version: '0.9.6001', repo: 'saurik' }),
      makePkg({ packageId: 'com.saurik.substrate.safemode', version: '0.9.6005', repo: 'aptgs' }),
      makePkg({ packageId: 'com.cokepokes.phantom', version: '5.3.8-6', repo: 'bigboss' }),
      makePkg({ packageId: 'com.cokepokes.phantom', version: '6.1.2-5', repo: 'cokepokes' }),
    ];
    const index = new PackageIndex(pkgs, prios);
    const base = new BasePackageProvider(BUILT_IN_TARGETS[0]);

    const resAny = resolveDependencies(index, base, ['tweak-any']);
    expect(resAny.ok).toBe(true);
    const smAny = resAny.toDownload.find((d) => d.pkg.packageId === 'com.saurik.substrate.safemode')!;
    expect(smAny.pkg.repo).toBe('saurik');
    expect(smAny.pkg.version).toBe('0.9.6001');

    const resStrict = resolveDependencies(index, base, ['tweak-strict']);
    expect(resStrict.ok).toBe(true);
    const smStrict = resStrict.toDownload.find((d) => d.pkg.packageId === 'com.saurik.substrate.safemode')!;
    expect(smStrict.pkg.repo).toBe('aptgs');
    expect(smStrict.pkg.version).toBe('0.9.6005');

    const resTarget = resolveDependencies(index, base, ['com.cokepokes.phantom']);
    expect(resTarget.ok).toBe(true);
    expect(resTarget.toDownload[0].pkg.repo).toBe('cokepokes');
    expect(resTarget.toDownload[0].pkg.version).toBe('6.1.2-5');
  });

  it('formats urls, aria2c, curl, and powershell export outputs cleanly', () => {
    const repos = new Map<string, RepoMeta>([
      [
        'bigboss',
        {
          name: 'bigboss',
          baseUrl: 'http://apt.thebigboss.org/repofiles/cydia',
          layout: 'dists',
          suite: 'stable',
          component: 'main',
          architecture: 'iphoneos-arm',
          priority: 2,
          pkgCount: 1,
        },
      ],
    ]);
    const pkg = makePkg({
      packageId: 'com.test.app',
      version: '1.0',
      sha256: 'a'.repeat(64),
      filename: 'debs2.0/test.deb',
    });
    expect(formatExportText('urls', [pkg], repos)).toBe('http://apt.thebigboss.org/repofiles/cydia/debs2.0/test.deb');
    expect(formatExportText('aria2c', [pkg], repos)).toContain('checksum=sha-256=' + 'a'.repeat(64));
    expect(formatExportText('curl', [pkg], repos)).toContain('Telesphoreo APT-HTTP/1.0.592');
    expect(formatExportText('powershell', [pkg], repos)).toContain('Invoke-WebRequest');
  });
});
