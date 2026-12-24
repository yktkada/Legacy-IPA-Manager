import { type DebianVersion, compareDebianVersion, formatDebianVersion, tryParseDebianVersion } from './debianVersion.ts';

export type ConstraintOp = '<<' | '<=' | '=' | '>=' | '>>';

export interface VersionConstraint {
  readonly op: ConstraintOp;
  readonly version: DebianVersion;
}

export function isConstraintSatisfied(constraint: VersionConstraint, actual: DebianVersion): boolean {
  const cmp = compareDebianVersion(actual, constraint.version);
  switch (constraint.op) {
    case '<<': return cmp < 0;
    case '<=': return cmp <= 0;
    case '=': return cmp === 0;
    case '>=': return cmp >= 0;
    case '>>': return cmp > 0;
  }
}

export function tryParseConstraint(opRaw: string | null | undefined, versionRaw: string | null | undefined): VersionConstraint | null {
  if (!opRaw || !versionRaw) return null;
  const opTrim = opRaw.trim();
  let op: ConstraintOp;
  switch (opTrim) {
    case '<<': op = '<<'; break;
    case '<=':
    case '<': op = '<='; break;
    case '=': op = '='; break;
    case '>=':
    case '>': op = '>='; break;
    case '>>': op = '>>'; break;
    default: return null;
  }

  const version = tryParseDebianVersion(versionRaw);
  if (!version) return null;
  return { op, version };
}

export function formatConstraint(c: VersionConstraint): string {
  return `${c.op} ${formatDebianVersion(c.version)}`;
}
