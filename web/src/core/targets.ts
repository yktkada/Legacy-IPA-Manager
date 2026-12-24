import { tryParseDebianVersion } from './debianVersion.ts';
import { type VersionConstraint, isConstraintSatisfied } from './versionConstraint.ts';
import { type TargetProfile } from './types.ts';

/** 5.x–6.x jailbreak bootstrap baseline (31 packages), ported from `BasePackageProvider.Preset31`. */
export const PRESET_31: Readonly<Record<string, string>> = {
  'apt7-key': '0.7.25.3-3',
  'apt7-lib': '0.7.25.3-14',
  base: '1-4',
  bash: '4.0.44-16',
  bzip2: '1.0.5-8',
  'coreutils-bin': '8.12-9',
  'cydia-lproj': '1.1.12',
  darwintools: '1-5',
  debianutils: '3.3.3ubuntu1-1p',
  diffutils: '2.8.1-6',
  dpkg: '1.18.10-12',
  findutils: '4.2.33-7',
  'firmware-sbin': '0-1',
  gnupg: '1.4.8-4',
  grep: '2.5.4-3',
  gzip: '1.6-7',
  lzma: '4.32.7-5',
  ncurses: '5.7-15',
  'org.thebigboss.repo.icons': '1.0',
  pam: '32.1-4',
  'pam-modules': '36.1-5',
  'profile.d': '0-2',
  readline: '6.0-8',
  sed: '4.1.5-8',
  'shell-cmds': '118-7',
  'system-cmds': '433.8-14',
  tar: '1.29-10',
  'com.saurik.patcyh': '1.2.0',
  uikittools: '1.1.12',
  ldid: '1:1.2.1',
  cydia: '1.1.30',
};

/** Built-in device presets (hardware-verified parameters from `BuiltInTargets.cs`). */
export const BUILT_IN_TARGETS: readonly TargetProfile[] = [
  {
    id: 'iphone4s-613',
    name: 'iPhone 4S / 6.1.3',
    productType: 'iPhone4,1',
    iosVersion: '6.1.3',
    buildVersion: '10B329',
    cfVersion: '793.00',
    kernelVersion: '13.0.0',
    arches: ['iphoneos-arm'],
    usePreset31: true,
    extraInstalled: {},
    builtIn: true,
  },
  {
    id: 'iphone5-812',
    name: 'iPhone 5 / 8.1.2',
    productType: 'iPhone5,2',
    iosVersion: '8.1.2',
    buildVersion: '12B440',
    cfVersion: '1141.16',
    kernelVersion: '14.0.0',
    arches: ['iphoneos-arm'],
    usePreset31: true,
    extraInstalled: {},
    builtIn: true,
  },
  {
    id: 'iphone4-41',
    name: 'iPhone 4 / 4.1',
    productType: 'iPhone3,1',
    iosVersion: '4.1',
    buildVersion: '8B117',
    cfVersion: '550.38',
    kernelVersion: '10.3.1',
    arches: ['iphoneos-arm'],
    usePreset31: true,
    extraInstalled: {},
    builtIn: true,
  },
  {
    id: 'iphone5-932',
    name: 'iPhone 5 / 9.3.2',
    productType: 'iPhone5,1',
    iosVersion: '9.3.2',
    buildVersion: '13F69',
    cfVersion: '1290.11',
    kernelVersion: '15.5.0',
    arches: ['iphoneos-arm'],
    usePreset31: true,
    extraInstalled: {},
    builtIn: true,
  },
];

export function cloneBuiltInTargets(): TargetProfile[] {
  return BUILT_IN_TARGETS.map((t) => ({
    ...t,
    arches: [...t.arches],
    extraInstalled: { ...t.extraInstalled },
  }));
}

export function parseProductType(productType: string): { name: string; version: string } {
  const trimmed = productType.trim();
  if (!trimmed) return { name: 'iPhone', version: '0' };
  const idx = trimmed.search(/[0-9]/);
  if (idx <= 0) return { name: trimmed, version: '0' };
  return {
    name: trimmed.slice(0, idx),
    version: trimmed.slice(idx).replace(/,/g, '.'),
  };
}

export function getCpuName(arches: readonly string[]): string {
  return arches.some((a) => a.toLowerCase().includes('arm64')) ? 'arm64' : 'arm';
}

export function buildPseudoPackages(target: TargetProfile): Map<string, string> {
  const map = new Map<string, string>();
  const { name: modelName, version: modelVersion } = parseProductType(target.productType);
  map.set('firmware', target.iosVersion.trim());
  map.set('cy+os.ios', target.iosVersion.trim());
  map.set(`cy+cpu.${getCpuName(target.arches)}`, '0');
  map.set(`cy+model.${modelName.toLowerCase()}`, modelVersion);
  if (target.kernelVersion.trim()) map.set('cy+kernel.darwin', target.kernelVersion.trim());
  if (target.cfVersion.trim()) map.set('cy+lib.corefoundation', target.cfVersion.trim());
  return map;
}

export class BasePackageProvider {
  readonly target: TargetProfile;
  private readonly pseudo: Map<string, string>;
  private readonly installed: Map<string, string>;

  constructor(target: TargetProfile) {
    this.target = target;
    this.pseudo = buildPseudoPackages(target);
    this.installed = new Map();

    // User extraInstalled takes priority over Preset31
    for (const [k, v] of Object.entries(target.extraInstalled ?? {})) {
      const key = k.trim().toLowerCase();
      if (key) this.installed.set(key, v.trim());
    }
    if (target.usePreset31) {
      for (const [k, v] of Object.entries(PRESET_31)) {
        const key = k.toLowerCase();
        if (!this.installed.has(key)) this.installed.set(key, v);
      }
    }
  }

  get pseudoPackages(): ReadonlyMap<string, string> {
    return this.pseudo;
  }

  get installedCount(): number {
    return this.installed.size;
  }

  isSatisfied(name: string, constraint: VersionConstraint | null): { satisfied: boolean; source: string; version: string | null } {
    const lower = name.toLowerCase();
    if (lower.startsWith('gsc.')) {
      return { satisfied: true, source: 'capability', version: null };
    }

    const pseudoVer = this.pseudo.get(lower);
    if (pseudoVer !== undefined) {
      return { satisfied: matchesConstraint(pseudoVer, constraint), source: 'pseudo', version: pseudoVer };
    }

    const installedVer = this.installed.get(lower);
    if (installedVer !== undefined) {
      return { satisfied: matchesConstraint(installedVer, constraint), source: 'base', version: installedVer };
    }

    return { satisfied: false, source: '', version: null };
  }
}

export function matchesConstraint(actualVersion: string, constraint: VersionConstraint | null): boolean {
  if (!constraint) return true;
  const parsed = tryParseDebianVersion(actualVersion);
  return parsed !== null && isConstraintSatisfied(constraint, parsed);
}
