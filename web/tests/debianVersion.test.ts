import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { compareDebianVersion, formatDebianVersion, tryParseDebianVersion } from '../src/core/debianVersion.ts';

describe('DebianVersion', () => {
  it('matches real dpkg --compare-versions golden vectors', () => {
    const fixturePath = resolve(
      process.cwd(),
      '../tests/IdeviceGui.Tests/CyDownload/Fixtures/dpkg-version-vectors.tsv',
    );
    const lines = readFileSync(fixturePath, 'utf-8').split(/\r?\n/);
    let checked = 0;
    for (const raw of lines) {
      const line = raw.trim();
      if (!line || line.startsWith('#')) continue;
      const [leftStr, rightStr, op] = line.split('\t');
      const left = tryParseDebianVersion(leftStr);
      const right = tryParseDebianVersion(rightStr);
      expect(left, `parse left ${leftStr}`).not.toBeNull();
      expect(right, `parse right ${rightStr}`).not.toBeNull();
      const cmp = compareDebianVersion(left!, right!);
      if (op === 'lt') expect(cmp, `${leftStr} < ${rightStr}`).toBeLessThan(0);
      else if (op === 'eq') expect(cmp, `${leftStr} == ${rightStr}`).toBe(0);
      else if (op === 'gt') expect(cmp, `${leftStr} > ${rightStr}`).toBeGreaterThan(0);
      else throw new Error(`Unknown op: ${op} in line: ${line}`);
      checked++;
    }
    expect(checked).toBeGreaterThan(20);
  });

  it('rejects invalid versions and formats canonical strings', () => {
    expect(tryParseDebianVersion('')).toBeNull();
    expect(tryParseDebianVersion(':1.0')).toBeNull();
    expect(tryParseDebianVersion('1.0_build1008')).toBeNull();
    expect(tryParseDebianVersion('1:')).toBeNull();
    expect(formatDebianVersion(tryParseDebianVersion('0:1.0')!)).toBe('1.0');
    expect(formatDebianVersion(tryParseDebianVersion('2:1.0-3')!)).toBe('2:1.0-3');
  });
});
