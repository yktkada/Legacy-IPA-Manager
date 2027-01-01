export type RepoLayout = 'dists' | 'flat';

export interface RepoMeta {
  readonly name: string;
  readonly baseUrl: string;
  readonly layout: RepoLayout;
  readonly suite?: string;
  readonly component?: string;
  readonly architecture: string;
  readonly priority: number;
  readonly pkgCount: number;
  readonly fetchedAt?: string;
  readonly custom?: boolean;
  readonly enabled?: boolean;
}

export interface PackageRow {
  readonly packageId: string;
  readonly name: string;
  readonly version: string;
  readonly section: string;
  readonly description: string;
  readonly depends: string;
  readonly preDepends: string;
  readonly provides: string;
  readonly filename: string;
  readonly size: number;
  readonly sha256: string;
  readonly repo: string;
  readonly minIos: string;
  readonly architecture: string;
  /** Precomputed lowercase search text for fast client filtering. */
  searchText?: string;
}

export interface TargetProfile {
  readonly id: string;
  readonly name: string;
  readonly productType: string;
  readonly iosVersion: string;
  readonly buildVersion: string;
  readonly cfVersion: string;
  readonly kernelVersion: string;
  readonly arches: readonly string[];
  readonly usePreset31: boolean;
  /** Extra installed packages (`packageId -> version`) configured by user or imported status. */
  readonly extraInstalled: Record<string, string>;
  readonly builtIn?: boolean;
}

export interface IndexManifest {
  readonly schemaVersion: number;
  readonly generatedAt: string;
  readonly totalPackages: number;
  readonly partial?: boolean;
  readonly missingRepos?: readonly string[];
  readonly repos: readonly ManifestRepoEntry[];
}

export interface ManifestRepoEntry {
  readonly name: string;
  readonly baseUrl: string;
  readonly layout: RepoLayout;
  readonly suite?: string;
  readonly component?: string;
  readonly architecture: string;
  readonly priority: number;
  readonly pkgCount: number;
  readonly fetchedAt?: string;
  readonly file: string;
  readonly sha256?: string;
  readonly bytes?: number;
}

/**
 * Compact tuple encoding per package row (matches `scripts/build_index.py`):
 * [packageId, name, version, section, description, depends, preDepends, provides, filename, size, sha256, minIos, architecture]
 */
export type CompactPackageTuple = readonly [
  string, // 0: packageId
  string, // 1: name
  string, // 2: version
  string, // 3: section
  string, // 4: description
  string, // 5: depends
  string, // 6: preDepends
  string, // 7: provides
  string, // 8: filename
  number, // 9: size
  string, // 10: sha256
  string, // 11: minIos
  string, // 12: architecture
];

export interface CompactRepoFile {
  readonly repo: string;
  readonly baseUrl: string;
  readonly layout: RepoLayout;
  readonly suite?: string;
  readonly component?: string;
  readonly architecture: string;
  readonly priority: number;
  readonly fetchedAt?: string;
  readonly packages: readonly CompactPackageTuple[];
}
