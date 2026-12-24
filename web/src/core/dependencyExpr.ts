import { type DebianVersion } from './debianVersion.ts';
import { type VersionConstraint, formatConstraint, tryParseConstraint } from './versionConstraint.ts';

export interface Dependency {
  readonly name: string;
  readonly constraint: VersionConstraint | null;
}

export interface DependencyClause {
  readonly alternatives: readonly Dependency[];
}

export interface DependencyExpr {
  readonly clauses: readonly DependencyClause[];
  readonly unparsed: readonly string[];
}

export interface ProvidedName {
  readonly name: string;
  readonly version: DebianVersion | null;
}

export const EMPTY_DEPENDENCY_EXPR: DependencyExpr = { clauses: [], unparsed: [] };

const OPS_LONGEST_FIRST = ['<<', '<=', '>>', '>=', '=', '<', '>'] as const;

export function parseSingleDependency(text: string): Dependency | null {
  let value = text.trim();
  if (value.length === 0) return null;

  let op: string | null = null;
  let version: string | null = null;

  const open = value.indexOf('(');
  if (open >= 0) {
    const close = value.lastIndexOf(')');
    if (close <= open) return null;

    const inner = value.slice(open + 1, close).trim();
    value = value.slice(0, open).trim();

    for (const candidate of OPS_LONGEST_FIRST) {
      if (!inner.startsWith(candidate)) continue;
      op = candidate;
      version = inner.slice(candidate.length).trim();
      break;
    }

    if (op === null || !version || version.length === 0) return null;
  }

  const colon = value.indexOf(':');
  if (colon > 0) value = value.slice(0, colon);

  value = value.trim();
  if (value.length === 0) return null;

  let constraint: VersionConstraint | null = null;
  if (op !== null) {
    constraint = tryParseConstraint(op, version);
    if (!constraint) return null;
  }

  return { name: value, constraint };
}

export function parseDependencyExpr(text: string | null | undefined): DependencyExpr {
  if (!text || text.trim().length === 0) return EMPTY_DEPENDENCY_EXPR;

  const clauses: DependencyClause[] = [];
  const unparsed: string[] = [];

  for (const clauseText of text.split(',')) {
    const alternatives: Dependency[] = [];
    for (const altText of clauseText.split('|')) {
      const dep = parseSingleDependency(altText);
      if (dep) alternatives.push(dep);
    }

    if (alternatives.length > 0) {
      clauses.push({ alternatives });
    } else if (clauseText.trim().length > 0) {
      unparsed.push(clauseText.trim());
    }
  }

  if (clauses.length === 0 && unparsed.length === 0) return EMPTY_DEPENDENCY_EXPR;
  return { clauses, unparsed };
}

export function parseProvidedField(text: string | null | undefined): readonly ProvidedName[] {
  if (!text || text.trim().length === 0) return [];

  const result: ProvidedName[] = [];
  for (const item of text.split(',')) {
    const dep = parseSingleDependency(item);
    if (!dep) continue;
    const version = dep.constraint && dep.constraint.op === '=' ? dep.constraint.version : null;
    result.push({ name: dep.name, version });
  }
  return result;
}

export function formatDependency(dep: Dependency): string {
  return dep.constraint ? `${dep.name} (${formatConstraint(dep.constraint)})` : dep.name;
}

export function formatClause(clause: DependencyClause): string {
  return clause.alternatives.map(formatDependency).join(' | ');
}
