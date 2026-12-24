const FIRMWARE_RE = /(?:firmware|cy\+os\.ios)\s*\(\s*>=\s*([0-9]+(?:\.[0-9]+){0,2})\s*\)/gi;

function parseNumericVersion(text: string): number[] | null {
  const parts = text.trim().split('.').filter(Boolean);
  if (parts.length < 1 || parts.length > 4) return null;
  const nums: number[] = [];
  for (const p of parts) {
    if (!/^[0-9]+$/.test(p)) return null;
    nums.push(Number.parseInt(p, 10));
  }
  while (nums.length < 4) nums.push(0);
  return nums;
}

function compareNumVersion(a: number[], b: number[]): number {
  for (let i = 0; i < 4; i++) {
    if (a[i] !== b[i]) return a[i] < b[i] ? -1 : 1;
  }
  return 0;
}

export function parseMinIos(dependencyText: string | null | undefined): string {
  if (!dependencyText) return '';
  FIRMWARE_RE.lastIndex = 0;
  let highestText = '';
  let highestVer: number[] | null = null;
  let match: RegExpExecArray | null;
  while ((match = FIRMWARE_RE.exec(dependencyText)) !== null) {
    const raw = match[1];
    const parsed = parseNumericVersion(raw);
    if (!parsed) continue;
    if (!highestVer || compareNumVersion(parsed, highestVer) > 0) {
      highestVer = parsed;
      highestText = raw;
    }
  }
  return highestText;
}

export function isMinIosCompatible(minIos: string | null | undefined, targetIos: string | null | undefined): boolean {
  if (!minIos || !minIos.trim()) return true;
  if (!targetIos || !targetIos.trim()) return true;
  const minV = parseNumericVersion(minIos);
  const tgtV = parseNumericVersion(targetIos);
  if (!minV || !tgtV) return true;
  return compareNumVersion(tgtV, minV) >= 0;
}
