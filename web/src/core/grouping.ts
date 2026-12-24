import { compareDebianVersion, tryParseDebianVersion } from './debianVersion.ts';
import { isMinIosCompatible } from './minIos.ts';
import { type PackageRow } from './types.ts';

export interface GroupedPackageEntry {
  readonly pkg: PackageRow;
  readonly versions: readonly PackageRow[];
  readonly totalVersions: number;
}

/**
 * Group packages by `packageId`, sorting each group by:
 * 1. Valid DebianVersion descending (unparseable versions placed last, sorted lexicographically desc)
 * 2. Repo priority ascending
 * 3. Repo name ascending
 */
export function groupPackagesById(
  packages: readonly PackageRow[],
  repoPriorities: ReadonlyMap<string, number>,
): Map<string, PackageRow[]> {
  const map = new Map<string, PackageRow[]>();
  for (let i = 0; i < packages.length; i++) {
    const pkg = packages[i];
    let list = map.get(pkg.packageId);
    if (!list) {
      list = [];
      map.set(pkg.packageId, list);
    }
    list.push(pkg);
  }

  const verCache = new Map<string, ReturnType<typeof tryParseDebianVersion>>();
  const getVer = (raw: string) => {
    let parsed = verCache.get(raw);
    if (parsed === undefined) {
      parsed = tryParseDebianVersion(raw);
      verCache.set(raw, parsed);
    }
    return parsed;
  };

  for (const list of map.values()) {
    if (list.length <= 1) continue;
    list.sort((a, b) => {
      const va = getVer(a.version);
      const vb = getVer(b.version);
      if (va && vb) {
        const cmp = compareDebianVersion(vb, va);
        if (cmp !== 0) return cmp;
      } else if (va && !vb) {
        return -1;
      } else if (!va && vb) {
        return 1;
      } else if (a.version !== b.version) {
        return a.version > b.version ? -1 : 1;
      }

      const pa = repoPriorities.get(a.repo) ?? 100;
      const pb = repoPriorities.get(b.repo) ?? 100;
      if (pa !== pb) return pa - pb;
      return a.repo < b.repo ? -1 : a.repo > b.repo ? 1 : 0;
    });
  }

  return map;
}

/**
 * Pick the preferred representative row from a version-sorted list.
 * When `onlyCompatible` is enabled, returns the highest version compatible with `targetIos` (or null if none).
 */
export function pickPreferredRow(
  versions: readonly PackageRow[],
  onlyCompatible: boolean,
  targetIos: string,
): PackageRow | null {
  if (versions.length === 0) return null;
  if (!onlyCompatible) return versions[0];
  for (let i = 0; i < versions.length; i++) {
    if (isMinIosCompatible(versions[i].minIos, targetIos)) {
      return versions[i];
    }
  }
  return null;
}

export function buildDisplayEntries(
  allPackages: readonly PackageRow[],
  groups: ReadonlyMap<string, readonly PackageRow[]>,
  options: {
    groupDuplicates: boolean;
    onlyCompatible: boolean;
    targetIos: string;
    repoFilter: string;
    terms: readonly string[];
  },
): GroupedPackageEntry[] {
  const { groupDuplicates, onlyCompatible, targetIos, repoFilter, terms } = options;
  const matchesTerms = (pkg: PackageRow): boolean => {
    if (terms.length === 0) return true;
    const hay = pkg.searchText ?? '';
    for (let i = 0; i < terms.length; i++) {
      if (!hay.includes(terms[i])) return false;
    }
    return true;
  };

  const out: GroupedPackageEntry[] = [];
  if (groupDuplicates) {
    for (const versions of groups.values()) {
      const scoped = repoFilter ? versions.filter((v) => v.repo === repoFilter) : versions;
      if (scoped.length === 0) continue;
      const picked = pickPreferredRow(scoped, onlyCompatible, targetIos);
      if (!picked) continue;
      if (!matchesTerms(picked) && !scoped.some(matchesTerms)) continue;
      out.push({ pkg: picked, versions: scoped, totalVersions: scoped.length });
    }
    return out;
  }

  for (let i = 0; i < allPackages.length; i++) {
    const p = allPackages[i];
    if (repoFilter && p.repo !== repoFilter) continue;
    if (onlyCompatible && p.minIos && !isMinIosCompatible(p.minIos, targetIos)) continue;
    if (!matchesTerms(p)) continue;
    const allVers = groups.get(p.packageId) ?? [p];
    out.push({ pkg: p, versions: allVers, totalVersions: allVers.length });
  }
  return out;
}
