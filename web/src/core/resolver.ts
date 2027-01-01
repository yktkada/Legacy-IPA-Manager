import { type DebianVersion, compareDebianVersion, tryParseDebianVersion } from './debianVersion.ts';
import {
  type Dependency,
  type DependencyClause,
  type DependencyExpr,
  type ProvidedName,
  formatClause,
  formatDependency,
  parseDependencyExpr,
  parseProvidedField,
} from './dependencyExpr.ts';
import { type VersionConstraint, isConstraintSatisfied } from './versionConstraint.ts';
import { type BasePackageProvider } from './targets.ts';
import { type PackageRow } from './types.ts';

export interface PackageCandidate {
  readonly pkg: PackageRow;
  readonly repoPriority: number;
  readonly parsedVersion: DebianVersion;
}

export interface ResolvedPackage {
  readonly pkg: PackageRow;
  readonly repoPriority: number;
  readonly isTarget: boolean;
}

export interface SatisfiedDep {
  readonly parent: string;
  readonly name: string;
  readonly source: string;
  readonly version: string | null;
}

export interface UnresolvedDep {
  readonly parent: string | null;
  readonly dependency: string;
  readonly reason: string;
}

export interface ResolutionResult {
  readonly ok: boolean;
  readonly toDownload: readonly ResolvedPackage[];
  readonly satisfied: readonly SatisfiedDep[];
  readonly unresolved: readonly UnresolvedDep[];
  readonly cycles: readonly string[];
  readonly failureReason: string | null;
  readonly nodesVisited: number;
  readonly totalBytes: number;
  readonly elapsedMs: number;
}

export interface ResolveOptions {
  readonly maxNodes?: number;
  readonly maxCandidatesPerName?: number;
  readonly deadlineMs?: number;
  readonly pinnedTargets?: Readonly<Record<string, string>>;
}

export class PackageIndex {
  private readonly byName = new Map<string, PackageCandidate[]>();
  private readonly providesCache = new Map<string, readonly ProvidedName[]>();
  private readonly exprCache = new Map<string, DependencyExpr>();
  private readonly versionCache = new Map<string, DebianVersion | null>();
  readonly repoPriority = new Map<string, number>();

  constructor(packages: readonly PackageRow[], priorities: ReadonlyMap<string, number>) {
    for (const [k, v] of priorities) this.repoPriority.set(k, v);

    for (const pkg of packages) {
      const parsed = this.getVersion(pkg.version);
      if (!parsed) continue;
      const candidate: PackageCandidate = {
        pkg,
        repoPriority: priorities.get(pkg.repo) ?? 100,
        parsedVersion: parsed,
      };
      this.addEntry(pkg.packageId, candidate);

      if (pkg.provides) {
        const provided = this.getProvided(pkg.provides);
        for (const item of provided) {
          if (item.name !== pkg.packageId) {
            this.addEntry(item.name, candidate);
          }
        }
      }
    }
  }

  private addEntry(name: string, candidate: PackageCandidate): void {
    let list = this.byName.get(name);
    if (!list) {
      list = [];
      this.byName.set(name, list);
    }
    list.push(candidate);
  }

  find(name: string): readonly PackageCandidate[] {
    return this.byName.get(name) ?? [];
  }

  getVersion(raw: string): DebianVersion | null {
    let cached = this.versionCache.get(raw);
    if (cached === undefined) {
      cached = tryParseDebianVersion(raw);
      this.versionCache.set(raw, cached);
    }
    return cached;
  }

  getProvided(raw: string): readonly ProvidedName[] {
    if (!raw) return [];
    let cached = this.providesCache.get(raw);
    if (!cached) {
      cached = parseProvidedField(raw);
      this.providesCache.set(raw, cached);
    }
    return cached;
  }

  getExpr(raw: string): DependencyExpr {
    if (!raw) return { clauses: [], unparsed: [] };
    let cached = this.exprCache.get(raw);
    if (!cached) {
      cached = parseDependencyExpr(raw);
      this.exprCache.set(raw, cached);
    }
    return cached;
  }

  getDependencies(pkg: PackageRow): DependencyExpr {
    const dep = this.getExpr(pkg.depends);
    const pre = this.getExpr(pkg.preDepends);
    if (pre.clauses.length === 0 && pre.unparsed.length === 0) return dep;
    if (dep.clauses.length === 0 && dep.unparsed.length === 0) return pre;
    return {
      clauses: [...pre.clauses, ...dep.clauses],
      unparsed: [...pre.unparsed, ...dep.unparsed],
    };
  }

  satisfies(pkg: PackageRow, name: string, constraint: VersionConstraint | null): boolean {
    if (pkg.packageId === name) {
      if (!constraint) return true;
      const own = this.getVersion(pkg.version);
      return own !== null && isConstraintSatisfied(constraint, own);
    }
    if (!pkg.provides) return false;
    for (const item of this.getProvided(pkg.provides)) {
      if (item.name !== name) continue;
      if (!constraint) return true;
      return item.version !== null && isConstraintSatisfied(constraint, item.version);
    }
    return false;
  }
}

export function packageRowKey(pkg: PackageRow): string {
  return `${pkg.packageId}\0${pkg.version}\0${pkg.architecture}\0${pkg.repo}`;
}

function isOfficialRepo(repo: string): boolean {
  const lower = repo.toLowerCase();
  return lower === 'saurik' || lower === 'bigboss';
}

export function resolveDependencies(
  index: PackageIndex,
  base: BasePackageProvider,
  targets: readonly string[],
  options: ResolveOptions = {},
): ResolutionResult {
  const t0 = performance.now();
  const maxNodes = options.maxNodes ?? 5000;
  const maxCandidatesPerName = options.maxCandidatesPerName ?? 8;
  const deadlineMs = options.deadlineMs ?? 400;
  const deadlineAt = t0 + deadlineMs;
  const pinned = options.pinnedTargets;

  const targetNames: string[] = [];
  const seen = new Set<string>();
  for (const t of targets) {
    const trimmed = t.trim();
    if (trimmed && !seen.has(trimmed)) {
      seen.add(trimmed);
      targetNames.push(trimmed);
    }
  }

  if (targetNames.length === 0) {
    return {
      ok: false,
      toDownload: [],
      satisfied: [],
      unresolved: [],
      cycles: [],
      failureReason: 'no targets',
      nodesVisited: 0,
      totalBytes: 0,
      elapsedMs: performance.now() - t0,
    };
  }

  const selected = new Map<string, PackageCandidate>();
  // W-5: O(1) lookup index for already-selected packages and their Provides virtual names
  const selectedProviders = new Map<string, PackageCandidate[]>();
  const pending: DependencyClause[] = targetNames.map((name) => ({
    alternatives: [{ name, constraint: null }],
  }));
  const depsCache = new Map<PackageRow, DependencyExpr>();
  let nodes = 0;
  let limitExceeded = false;
  let timedOut = false;

  const trackSelected = (key: string, cand: PackageCandidate): void => {
    selected.set(key, cand);
    const register = (name: string) => {
      let list = selectedProviders.get(name);
      if (!list) {
        list = [];
        selectedProviders.set(name, list);
      }
      list.push(cand);
    };
    register(cand.pkg.packageId);
    if (cand.pkg.provides) {
      for (const item of index.getProvided(cand.pkg.provides)) {
        if (item.name !== cand.pkg.packageId) register(item.name);
      }
    }
  };

  const untrackSelected = (key: string, cand: PackageCandidate): void => {
    selected.delete(key);
    const unregister = (name: string) => {
      const list = selectedProviders.get(name);
      if (!list) return;
      const idx = list.lastIndexOf(cand);
      if (idx >= 0) list.splice(idx, 1);
      if (list.length === 0) selectedProviders.delete(name);
    };
    unregister(cand.pkg.packageId);
    if (cand.pkg.provides) {
      for (const item of index.getProvided(cand.pkg.provides)) {
        if (item.name !== cand.pkg.packageId) unregister(item.name);
      }
    }
  };

  const getDeps = (pkg: PackageRow): DependencyExpr => {
    let cached = depsCache.get(pkg);
    if (!cached) {
      cached = index.getDependencies(pkg);
      depsCache.set(pkg, cached);
    }
    return cached;
  };

  const clauseSatisfied = (clause: DependencyClause): boolean => {
    for (const alt of clause.alternatives) {
      if (base.isSatisfied(alt.name, alt.constraint).satisfied) return true;
      const providers = selectedProviders.get(alt.name);
      if (providers) {
        for (let i = 0; i < providers.length; i++) {
          if (index.satisfies(providers[i].pkg, alt.name, alt.constraint)) return true;
        }
      }
    }
    return false;
  };

  const targetSet = new Set(targetNames);

  const enumerateCandidates = (dep: Dependency): PackageCandidate[] => {
    // firmware is a pseudo-package ONLY resolved by BasePackageProvider
    if (dep.name.toLowerCase() === 'firmware') return [];

    const matches: PackageCandidate[] = [];
    for (const cand of index.find(dep.name)) {
      if (!index.satisfies(cand.pkg, dep.name, dep.constraint)) continue;
      if (getDeps(cand.pkg).unparsed.length > 0) continue;
      if (pinned && Object.prototype.hasOwnProperty.call(pinned, dep.name) && cand.pkg.version !== pinned[dep.name]) {
        continue;
      }
      matches.push(cand);
    }

    const preferOfficial = !targetSet.has(dep.name);
    matches.sort((a, b) => {
      if (preferOfficial) {
        const ao = isOfficialRepo(a.pkg.repo) ? 0 : 1;
        const bo = isOfficialRepo(b.pkg.repo) ? 0 : 1;
        if (ao !== bo) return ao - bo;
      }
      const vc = compareDebianVersion(b.parsedVersion, a.parsedVersion);
      if (vc !== 0) return vc;
      if (a.repoPriority !== b.repoPriority) return a.repoPriority - b.repoPriority;
      return a.pkg.repo < b.pkg.repo ? -1 : a.pkg.repo > b.pkg.repo ? 1 : 0;
    });

    return matches.slice(0, maxCandidatesPerName);
  };

  const trySolve = (position: number): boolean => {
    while (position < pending.length) {
      const clause = pending[position];
      if (clauseSatisfied(clause)) {
        position++;
        continue;
      }

      for (const alt of clause.alternatives) {
        if (selected.has(alt.name)) continue;

        for (const cand of enumerateCandidates(alt)) {
          if (++nodes > maxNodes) {
            limitExceeded = true;
            return false;
          }
          if ((nodes & 63) === 0 && performance.now() > deadlineAt) {
            timedOut = true;
            limitExceeded = true;
            return false;
          }

          trackSelected(alt.name, cand);
          const deps = getDeps(cand.pkg);
          const added = deps.clauses.length;
          for (const c of deps.clauses) pending.push(c);

          if (trySolve(position + 1)) return true;

          pending.length -= added;
          untrackSelected(alt.name, cand);

          if (limitExceeded) return false;
        }
      }

      return false;
    }

    return true;
  };

  const solved = trySolve(0);
  if (!solved) {
    const diagnosis = timedOut
      ? []
      : diagnose(index, base, targetNames, Math.min(maxNodes, limitExceeded ? 200 : maxNodes), enumerateCandidates, getDeps);
    const reason = timedOut
      ? `Solver timed out (${deadlineMs} ms)`
      : limitExceeded
        ? `Node limit exceeded (${maxNodes})`
        : 'Unresolvable dependencies';
    return {
      ok: false,
      toDownload: [],
      satisfied: [],
      unresolved: diagnosis,
      cycles: [],
      failureReason: reason,
      nodesVisited: nodes,
      totalBytes: 0,
      elapsedMs: performance.now() - t0,
    };
  }

  // Deduplicate by physical row key (same package selected via two virtual Provides names)
  const uniqueRows = new Map<string, PackageCandidate>();
  for (const cand of selected.values()) {
    const key = packageRowKey(cand.pkg);
    if (!uniqueRows.has(key)) uniqueRows.set(key, cand);
  }

  const toDownload: ResolvedPackage[] = [...uniqueRows.values()]
    .map((c) => ({
      pkg: c.pkg,
      repoPriority: c.repoPriority,
      isTarget: targetSet.has(c.pkg.packageId),
    }))
    .sort((a, b) => {
      if (a.pkg.packageId !== b.pkg.packageId) return a.pkg.packageId < b.pkg.packageId ? -1 : 1;
      return a.pkg.version > b.pkg.version ? -1 : a.pkg.version < b.pkg.version ? 1 : 0;
    });

  const satisfied: SatisfiedDep[] = [];
  const unresolved: UnresolvedDep[] = [];

  for (const cand of [...selected.values()].sort((a, b) =>
    a.pkg.packageId < b.pkg.packageId ? -1 : a.pkg.packageId > b.pkg.packageId ? 1 : 0,
  )) {
    const deps = getDeps(cand.pkg);
    for (const raw of deps.unparsed) {
      unresolved.push({ parent: cand.pkg.packageId, dependency: raw, reason: 'unparsed' });
    }
    for (const clause of deps.clauses) {
      let handled = false;
      for (const alt of clause.alternatives) {
        const bRes = base.isSatisfied(alt.name, alt.constraint);
        if (bRes.satisfied) {
          satisfied.push({
            parent: cand.pkg.packageId,
            name: alt.name,
            source: bRes.source,
            version: bRes.version,
          });
          handled = true;
          break;
        }
        for (const sel of selected.values()) {
          if (index.satisfies(sel.pkg, alt.name, alt.constraint)) {
            handled = true;
            break;
          }
        }
        if (handled) break;
      }
      if (!handled) {
        unresolved.push({ parent: cand.pkg.packageId, dependency: formatClause(clause), reason: 'missing' });
      }
    }
  }

  const cycles = findPairCycles(selected, getDeps);
  const totalBytes = toDownload.reduce((acc, item) => acc + (item.pkg.size || 0), 0);

  return {
    ok: true,
    toDownload,
    satisfied,
    unresolved,
    cycles,
    failureReason: null,
    nodesVisited: nodes,
    totalBytes,
    elapsedMs: performance.now() - t0,
  };
}

function findPairCycles(selected: Map<string, PackageCandidate>, getDeps: (p: PackageRow) => DependencyExpr): string[] {
  const edges = new Map<string, Set<string>>();
  for (const [name, cand] of selected) {
    const set = new Set<string>();
    for (const clause of getDeps(cand.pkg).clauses) {
      for (const alt of clause.alternatives) {
        if (selected.has(alt.name)) set.add(alt.name);
      }
    }
    edges.set(name, set);
  }

  const out: string[] = [];
  const seen = new Set<string>();
  const names = [...edges.keys()].sort();
  for (const name of names) {
    const deps = edges.get(name)!;
    for (const other of [...deps].sort()) {
      const back = edges.get(other);
      if (!back || !back.has(name)) continue;
      const label = name < other ? `${name} ↔ ${other}` : `${other} ↔ ${name}`;
      if (!seen.has(label)) {
        seen.add(label);
        out.push(label);
      }
    }
  }
  return out;
}

function diagnose(
  index: PackageIndex,
  base: BasePackageProvider,
  targets: readonly string[],
  maxNodes: number,
  enumerate: (dep: Dependency) => PackageCandidate[],
  getDeps: (p: PackageRow) => DependencyExpr,
): UnresolvedDep[] {
  const problems: UnresolvedDep[] = [];
  const chosen = new Map<string, PackageCandidate>();
  const queue: Array<{ parent: string | null; name: string; constraint: VersionConstraint | null }> = targets.map((name) => ({
    parent: null,
    name,
    constraint: null,
  }));

  let guard = 0;
  let head = 0;
  while (head < queue.length && guard++ < maxNodes) {
    const item = queue[head++];
    const prev = chosen.get(item.name);
    if (prev && index.satisfies(prev.pkg, item.name, item.constraint)) continue;
    if (base.isSatisfied(item.name, item.constraint).satisfied) continue;

    const cand = enumerate({ name: item.name, constraint: item.constraint })[0];
    if (!cand) {
      const reason = explainMissing(index, item.name, item.constraint, getDeps);
      problems.push({
        parent: item.parent,
        dependency: formatDependency({ name: item.name, constraint: item.constraint }),
        reason,
      });
      continue;
    }

    chosen.set(item.name, cand);
    for (const clause of getDeps(cand.pkg).clauses) {
      const first = clause.alternatives[0];
      queue.push({ parent: cand.pkg.packageId, name: first.name, constraint: first.constraint });
    }
  }
  return problems;
}

function explainMissing(
  index: PackageIndex,
  name: string,
  constraint: VersionConstraint | null,
  getDeps: (p: PackageRow) => DependencyExpr,
): string {
  const all = index.find(name);
  if (name.toLowerCase() === 'firmware') return 'firmware';
  if (all.length === 0) return 'missing';
  const matched = all.filter((c) => index.satisfies(c.pkg, name, constraint));
  if (matched.length === 0) return 'version-mismatch';
  if (matched.every((c) => getDeps(c.pkg).unparsed.length > 0)) return 'unparsed-deps';
  return 'unavailable';
}
