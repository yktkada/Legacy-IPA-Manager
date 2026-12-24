/**
 * Debian version parsing & comparison (`[epoch:]upstream[-revision]`).
 * Exact port of `CyDownloadRefresh.Core.Deb.DebianVersion` (dpkg `verrevcmp`).
 *
 * Equality MUST be checked via `compareDebianVersion(a, b) === 0`, NOT field equality
 * (`1.0` and `1.0-0` are equal in dpkg).
 */
export interface DebianVersion {
  readonly epoch: number;
  readonly upstream: string;
  readonly revision: string;
}

const VALID_VERSION_RE = /^[A-Za-z0-9.+\-~:]+$/;
const DIGITS_ONLY_RE = /^[0-9]+$/;

function isAsciiDigit(code: number): boolean {
  return code >= 48 && code <= 57;
}

function dpkgOrder(code: number): number {
  if (code === 0) return 0;
  if (code >= 48 && code <= 57) return 0; // '0'-'9'
  if (code >= 97 && code <= 122) return code; // 'a'-'z'
  if (code >= 65 && code <= 90) return code; // 'A'-'Z'
  if (code === 126) return -1; // '~'
  return code + 256;
}

function compareFragment(left: string, right: string): number {
  let i = 0;
  let j = 0;
  const n = left.length;
  const m = right.length;

  while (i < n || j < m) {
    let firstDiff = 0;

    // Non-digit segment: char-by-char; out-of-bounds is '\0' (order 0)
    while ((i < n && !isAsciiDigit(left.charCodeAt(i))) || (j < m && !isAsciiDigit(right.charCodeAt(j)))) {
      const a = dpkgOrder(i < n ? left.charCodeAt(i) : 0);
      const b = dpkgOrder(j < m ? right.charCodeAt(j) : 0);
      if (a !== b) return a < b ? -1 : 1;
      if (i < n) i++;
      if (j < m) j++;
    }

    // Digit segment: skip leading zeros, compare length then first differing digit
    while (i < n && left.charCodeAt(i) === 48) i++;
    while (j < m && right.charCodeAt(j) === 48) j++;

    while (i < n && isAsciiDigit(left.charCodeAt(i)) && j < m && isAsciiDigit(right.charCodeAt(j))) {
      if (firstDiff === 0) firstDiff = left.charCodeAt(i) - right.charCodeAt(j);
      i++;
      j++;
    }

    if (i < n && isAsciiDigit(left.charCodeAt(i))) return 1;
    if (j < m && isAsciiDigit(right.charCodeAt(j))) return -1;
    if (firstDiff !== 0) return firstDiff < 0 ? -1 : 1;
  }

  return 0;
}

export function tryParseDebianVersion(text: string | null | undefined): DebianVersion | null {
  if (!text) return null;
  const value = text.trim();
  if (value.length === 0 || !VALID_VERSION_RE.test(value)) return null;

  let epoch = 0;
  let rest = value;
  const colon = value.indexOf(':');
  if (colon >= 0) {
    if (colon === 0) return null;
    const epochStr = value.slice(0, colon);
    if (!DIGITS_ONLY_RE.test(epochStr)) return null;
    const parsed = Number.parseInt(epochStr, 10);
    if (!Number.isSafeInteger(parsed) || parsed > 2147483647) return null;
    epoch = parsed;
    rest = value.slice(colon + 1);
  }

  if (rest.length === 0) return null;

  // Match dpkg behavior: revision starts after the LAST '-'
  const dash = rest.lastIndexOf('-');
  const upstream = dash < 0 ? rest : rest.slice(0, dash);
  const revision = dash < 0 ? '' : rest.slice(dash + 1);
  if (upstream.length === 0) return null;

  return { epoch, upstream, revision };
}

export function compareDebianVersion(left: DebianVersion, right: DebianVersion): number {
  if (left.epoch !== right.epoch) return left.epoch < right.epoch ? -1 : 1;
  const up = compareFragment(left.upstream, right.upstream);
  return up !== 0 ? up : compareFragment(left.revision, right.revision);
}

export function formatDebianVersion(v: DebianVersion): string {
  const epoch = v.epoch > 0 ? `${v.epoch}:` : '';
  return v.revision.length === 0 ? epoch + v.upstream : `${epoch}${v.upstream}-${v.revision}`;
}
