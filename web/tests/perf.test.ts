import { existsSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { decodeCompactRepo } from '../src/core/compactIndex.ts';
import { PackageIndex, resolveDependencies } from '../src/core/resolver.ts';
import { BasePackageProvider, BUILT_IN_TARGETS } from '../src/core/targets.ts';
import { topologicalSort } from '../src/core/topoSort.ts';
import { type CompactRepoFile, type IndexManifest, type PackageRow } from '../src/core/types.ts';

describe('Real-data performance budgets', () => {
  it('meets search (11k/33k) and solve budgets on generated snapshot', () => {
    const dataDir = resolve(process.cwd(), 'public/data');
    const manifestPath = resolve(dataDir, 'manifest.json');
    if (!existsSync(manifestPath)) {
      console.warn('Skipping perf test: public/data/manifest.json not generated.');
      return;
    }

    const manifest = JSON.parse(readFileSync(manifestPath, 'utf-8')) as IndexManifest;
    const all: PackageRow[] = [];
    const priorities = new Map<string, number>();
    for (const entry of manifest.repos) {
      const doc = JSON.parse(readFileSync(resolve(dataDir, entry.file), 'utf-8')) as CompactRepoFile;
      const decoded = decodeCompactRepo(doc);
      priorities.set(decoded.meta.name, decoded.meta.priority);
      all.push(...decoded.packages);
    }
    expect(all.length).toBeGreaterThan(10000);

    // Search 11k
    const tSearch1 = performance.now();
    let hits1 = 0;
    for (let i = 0; i < all.length; i++) {
      if (all[i].searchText!.includes('substrate')) hits1++;
    }
    const search11kMs = performance.now() - tSearch1;

    // Search ~33k (3x)
    const big = [...all, ...all, ...all];
    const tSearch3 = performance.now();
    let hits3 = 0;
    for (let i = 0; i < big.length; i++) {
      if (big[i].searchText!.includes('activator')) hits3++;
    }
    const search33kMs = performance.now() - tSearch3;

    // Solve real dependency closure
    const idx = new PackageIndex(all, priorities);
    const base = new BasePackageProvider(BUILT_IN_TARGETS[0]);
    const targetPkg = all.find((p) => p.repo === 'bigboss' && p.depends.includes('mobilesubstrate'))?.packageId ?? 'mobilesubstrate';
    const res = resolveDependencies(idx, base, [targetPkg]);
    const sorted = res.ok
      ? topologicalSort(
          res.toDownload.map((d) => d.pkg),
          idx,
        )
      : { ordered: [], cycles: [] };

    console.log(
      `[PERF] pkgs=${all.length} search11k=${search11kMs.toFixed(2)}ms (hits=${hits1}) ` +
        `search33k=${search33kMs.toFixed(2)}ms (hits=${hits3}) ` +
        `solve(${targetPkg})=${res.elapsedMs.toFixed(2)}ms ok=${res.ok} dl=${sorted.ordered.length} cycles=${sorted.cycles.length}`,
    );

    expect(search11kMs).toBeLessThan(30);
    expect(search33kMs).toBeLessThan(30);
    expect(res.elapsedMs).toBeLessThan(20);
  });
});
