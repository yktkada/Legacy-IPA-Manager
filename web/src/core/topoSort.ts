import { type DependencyExpr } from './dependencyExpr.ts';
import { type PackageIndex, packageRowKey } from './resolver.ts';
import { type PackageRow } from './types.ts';

export interface TopoSortResult {
  readonly ordered: readonly PackageRow[];
  readonly cycles: readonly string[];
}

/**
 * Kahn topological sort + Tarjan SCC cycle detection.
 * Port of `CyDownloadRefresh.Core.Export.TopologicalSorter`:
 * - Dependencies come FIRST (install order)
 * - Ties broken by `packageId`, then `version` (deterministic)
 * - Only nodes actually belonging to a cycle (SCC size > 1 or self-loop) are reported as cycles
 */
export function topologicalSort(packages: readonly PackageRow[], index: PackageIndex): TopoSortResult {
  if (packages.length === 0) return { ordered: [], cycles: [] };

  const unique = new Map<string, PackageRow>();
  for (const pkg of packages) {
    const key = packageRowKey(pkg);
    if (!unique.has(key)) unique.set(key, pkg);
  }

  const rows = [...unique.values()].sort((a, b) =>
    a.packageId < b.packageId ? -1 : a.packageId > b.packageId ? 1 : 0,
  );
  const byKey = new Map<string, PackageRow>();
  const byProviderName = new Map<string, PackageRow[]>();
  const dependencies = new Map<string, Set<string>>();
  const depsCache = new Map<PackageRow, DependencyExpr>();

  const registerProvider = (name: string, pkg: PackageRow): void => {
    let list = byProviderName.get(name);
    if (!list) {
      list = [];
      byProviderName.set(name, list);
    }
    list.push(pkg);
  };

  for (const pkg of rows) {
    const key = packageRowKey(pkg);
    byKey.set(key, pkg);
    dependencies.set(key, new Set());
    depsCache.set(pkg, index.getDependencies(pkg));
    registerProvider(pkg.packageId, pkg);
    if (pkg.provides) {
      for (const item of index.getProvided(pkg.provides)) {
        if (item.name !== pkg.packageId) registerProvider(item.name, pkg);
      }
    }
  }

  for (const pkg of rows) {
    const key = packageRowKey(pkg);
    const depsSet = dependencies.get(key)!;
    for (const clause of depsCache.get(pkg)!.clauses) {
      for (const alt of clause.alternatives) {
        const candidates = byProviderName.get(alt.name);
        if (!candidates) continue;
        let matched: PackageRow | undefined;
        for (let i = 0; i < candidates.length; i++) {
          const cand = candidates[i];
          if (cand !== pkg && index.satisfies(cand, alt.name, alt.constraint)) {
            matched = cand;
            break;
          }
        }
        if (!matched) continue;
        depsSet.add(packageRowKey(matched));
        break;
      }
    }
  }

  const users = new Map<string, string[]>();
  const pending = new Map<string, Set<string>>();
  for (const [key, deps] of dependencies) {
    users.set(key, []);
    pending.set(key, new Set(deps));
  }
  for (const [key, deps] of dependencies) {
    for (const dep of deps) users.get(dep)!.push(key);
  }

  const compareKeys = (a: string, b: string): number => {
    const pa = byKey.get(a)!;
    const pb = byKey.get(b)!;
    if (pa.packageId !== pb.packageId) return pa.packageId < pb.packageId ? -1 : 1;
    return pa.version < pb.version ? -1 : pa.version > pb.version ? 1 : 0;
  };

  const ready = [...pending.entries()]
    .filter(([, deps]) => deps.size === 0)
    .map(([k]) => k)
    .sort(compareKeys);
  const readySet = new Set(ready);
  const done = new Set<string>();
  const ordered: PackageRow[] = [];

  while (ready.length > 0) {
    const key = ready.shift()!;
    readySet.delete(key);
    if (done.has(key)) continue;
    done.add(key);
    ordered.push(byKey.get(key)!);

    let added = false;
    for (const user of users.get(key)!) {
      const rem = pending.get(user);
      if (!rem) continue;
      rem.delete(key);
      if (rem.size === 0 && !done.has(user) && !readySet.has(user)) {
        ready.push(user);
        readySet.add(user);
        added = true;
      }
    }
    if (added) ready.sort(compareKeys);
  }

  const unresolvedNodes = rows.filter((r) => !done.has(packageRowKey(r)));
  const cycleKeys = findNodesInCycles(unresolvedNodes, dependencies);

  const cycles = unresolvedNodes
    .filter((r) => cycleKeys.has(packageRowKey(r)))
    .sort((a, b) => (a.packageId !== b.packageId ? (a.packageId < b.packageId ? -1 : 1) : a.version < b.version ? -1 : a.version > b.version ? 1 : 0))
    .map((r) => `${r.packageId} ${r.version}`);

  const tail = [...unresolvedNodes].sort((a, b) => {
    const ca = cycleKeys.has(packageRowKey(a)) ? 0 : 1;
    const cb = cycleKeys.has(packageRowKey(b)) ? 0 : 1;
    if (ca !== cb) return ca - cb;
    return a.packageId < b.packageId ? -1 : a.packageId > b.packageId ? 1 : 0;
  });
  ordered.push(...tail);

  return { ordered, cycles };
}

function findNodesInCycles(nodes: readonly PackageRow[], edges: ReadonlyMap<string, ReadonlySet<string>>): Set<string> {
  let idx = 0;
  const indexes = new Map<string, number>();
  const lowLinks = new Map<string, number>();
  const onStack = new Set<string>();
  const stack: string[] = [];
  const inCycle = new Set<string>();

  const visit = (node: string): void => {
    indexes.set(node, idx);
    lowLinks.set(node, idx);
    idx++;
    stack.push(node);
    onStack.add(node);

    const targets = edges.get(node);
    if (targets) {
      for (const target of targets) {
        if (!indexes.has(target)) {
          visit(target);
          lowLinks.set(node, Math.min(lowLinks.get(node)!, lowLinks.get(target)!));
        } else if (onStack.has(target)) {
          lowLinks.set(node, Math.min(lowLinks.get(node)!, indexes.get(target)!));
        }
      }
    }

    if (lowLinks.get(node) !== indexes.get(node)) return;

    const component: string[] = [];
    while (true) {
      const member = stack.pop()!;
      onStack.delete(member);
      component.push(member);
      if (member === node) break;
    }

    // Self-dependencies are ignored during edge construction (`cand !== pkg`), matching
    // desktop `TopologicalSorter`; only SCCs with size > 1 can form cycles here.
    if (component.length > 1) {
      for (const m of component) inCycle.add(m);
    }
  };

  for (const node of nodes) {
    const key = packageRowKey(node);
    if (!indexes.has(key)) visit(key);
  }

  return inCycle;
}
