import { describe, expect, it } from 'vitest';
import { buildDisplayEntries, groupPackagesById } from '../src/core/grouping.ts';
import { type PackageRow } from '../src/core/types.ts';

function mk(overrides: Partial<PackageRow> & Pick<PackageRow, 'packageId' | 'version'>): PackageRow {
  const row: PackageRow = {
    name: overrides.packageId,
    section: 'Tweaks',
    description: '',
    depends: '',
    preDepends: '',
    provides: '',
    filename: '',
    size: 0,
    sha256: '',
    repo: 'saurik',
    minIos: '',
    architecture: 'iphoneos-arm',
    ...overrides,
  };
  row.searchText = `${row.name}\n${row.packageId}\n${row.repo}`.toLowerCase();
  return row;
}

describe('grouping', () => {
  const priorities = new Map([
    ['saurik', 1],
    ['bigboss', 2],
    ['aptgs', 3],
  ]);

  it('sorts versions by DebianVersion desc, then repo priority asc, and sinks invalid versions', () => {
    const pkgs = [
      mk({ packageId: 'pkg', version: '1.2' }),
      mk({ packageId: 'pkg', version: '1.10', repo: 'bigboss' }),
      mk({ packageId: 'pkg', version: '1.10', repo: 'saurik' }),
      mk({ packageId: 'pkg', version: '1.0_biuld1008', repo: 'aptgs' }),
      mk({ packageId: 'pkg', version: '2.0~rc1', repo: 'aptgs' }),
    ];
    const groups = groupPackagesById(pkgs, priorities);
    const sorted = groups.get('pkg')!;
    expect(sorted.map((p) => `${p.repo}:${p.version}`)).toEqual([
      'aptgs:2.0~rc1',
      'saurik:1.10',
      'bigboss:1.10',
      'saurik:1.2',
      'aptgs:1.0_biuld1008',
    ]);
  });

  it('picks highest compatible version when onlyCompatible is enabled', () => {
    const pkgs = [
      mk({ packageId: 'tweak', version: '3.0', minIos: '9.0' }),
      mk({ packageId: 'tweak', version: '2.0', minIos: '6.0' }),
      mk({ packageId: 'tweak', version: '1.0', minIos: '4.0' }),
    ];
    const groups = groupPackagesById(pkgs, priorities);
    const mergedCompat = buildDisplayEntries(pkgs, groups, {
      groupDuplicates: true,
      onlyCompatible: true,
      targetIos: '6.1.3',
      repoFilter: '',
      terms: [],
    });
    expect(mergedCompat).toHaveLength(1);
    expect(mergedCompat[0].pkg.version).toBe('2.0');
    expect(mergedCompat[0].totalVersions).toBe(3);

    const expanded = buildDisplayEntries(pkgs, groups, {
      groupDuplicates: false,
      onlyCompatible: false,
      targetIos: '6.1.3',
      repoFilter: '',
      terms: [],
    });
    expect(expanded).toHaveLength(3);
  });
});
