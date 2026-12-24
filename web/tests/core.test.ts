import { describe, expect, it } from 'vitest';
import { parseControlFile, getControlField } from '../src/core/controlParser.ts';
import { parseDependencyExpr, parseProvidedField } from '../src/core/dependencyExpr.ts';
import { isMinIosCompatible, parseMinIos } from '../src/core/minIos.ts';
import { buildDebUrl, buildIndexCandidateUrls, deriveRepoName, makeUniqueRepoName, normalizeSourceUrl } from '../src/core/sourceUrl.ts';
import { tryParseConstraint, isConstraintSatisfied } from '../src/core/versionConstraint.ts';
import { tryParseDebianVersion } from '../src/core/debianVersion.ts';
import { parseDpkgStatusText, serializePackagesControl, parsePackagesTextToRows } from '../src/core/compactIndex.ts';

describe('VersionConstraint', () => {
  it('supports deprecated < and > aliases', () => {
    const le = tryParseConstraint('<', '2.0')!;
    const ge = tryParseConstraint('>', '2.0')!;
    expect(isConstraintSatisfied(le, tryParseDebianVersion('2.0')!)).toBe(true);
    expect(isConstraintSatisfied(ge, tryParseDebianVersion('2.0')!)).toBe(true);
    expect(tryParseConstraint('!=', '1.0')).toBeNull();
  });
});

describe('DependencyExpr', () => {
  it('parses clauses, alternatives, arch qualifiers, and reports unparsed fragments', () => {
    const expr = parseDependencyExpr('mobilesubstrate (>=0.9.5000), a | b (<< 2.0), pkg:any, broken (?? 1.0)');
    expect(expr.clauses).toHaveLength(3);
    expect(expr.clauses[0].alternatives[0].name).toBe('mobilesubstrate');
    expect(expr.clauses[1].alternatives).toHaveLength(2);
    expect(expr.clauses[2].alternatives[0].name).toBe('pkg');
    expect(expr.unparsed).toEqual(['broken (?? 1.0)']);
  });

  it('parses Provides with equality version only', () => {
    const prov = parseProvidedField('virtual-a (= 1.2), virtual-b (>= 2.0), virtual-c');
    expect(prov.map((p) => p.name)).toEqual(['virtual-a', 'virtual-b', 'virtual-c']);
    expect(prov[0].version).not.toBeNull();
    expect(prov[1].version).toBeNull();
    expect(prov[2].version).toBeNull();
  });
});

describe('MinIos', () => {
  it('extracts highest firmware constraint and checks compatibility', () => {
    expect(parseMinIos('firmware (>= 5.0), cy+os.ios (>= 6.1.3), mobilesubstrate')).toBe('6.1.3');
    expect(parseMinIos('mobilesubstrate')).toBe('');
    expect(isMinIosCompatible('7.0', '6.1.3')).toBe(false);
    expect(isMinIosCompatible('7.0', '8.1.2')).toBe(true);
    expect(isMinIosCompatible('', '4.1')).toBe(true);
  });
});

describe('ControlFileParser', () => {
  it('handles continuations, EOF without blank line, and colon without space', () => {
    const raw = [
      'Package:com.example.one',
      'Version: 1.0',
      'Description: Line 1',
      ' Line 2',
      '\tLine 3',
      'Package: duplicate-ignored',
      '',
      'package: com.example.two',
      'version: 2.0',
      'Depends: firmware (>= 6.0)',
    ].join('\r\n');
    const stanzas = parseControlFile(raw);
    expect(stanzas).toHaveLength(2);
    expect(getControlField(stanzas[0], 'Package')).toBe('com.example.one');
    expect(getControlField(stanzas[0], 'Description')).toBe('Line 1\nLine 2\nLine 3');
    expect(getControlField(stanzas[1], 'Package')).toBe('com.example.two');
  });

  it('round-trips Packages control text and parses dpkg/status', () => {
    const rows = parsePackagesTextToRows(
      'Package: a.b\nName: Alpha\nVersion: 1.2\nDepends: firmware (>= 5.0)\nFilename: ./debs/a.deb\nSize: 123\nDescription: line1\n line2\n',
      'test',
    );
    expect(rows).toHaveLength(1);
    expect(rows[0].minIos).toBe('5.0');
    const serialized = serializePackagesControl(rows);
    const parsedBack = parsePackagesTextToRows(serialized, 'test');
    expect(parsedBack[0].description).toBe('line1\nline2');
    expect(parsedBack[0].size).toBe(123);

    const status = parseDpkgStatusText(
      'Package: installed-one\nStatus: install ok installed\nVersion: 1.0\n\nPackage: removed-one\nStatus: deinstall ok config-files\nVersion: 2.0\n',
    );
    expect(status).toEqual({ 'installed-one': '1.0' });
  });
});

describe('SourceUrl', () => {
  it('normalizes URLs, derives names, and builds deb/index URLs', () => {
    expect(normalizeSourceUrl('apt.saurik.com/')).toEqual({ ok: true, normalized: 'http://apt.saurik.com' });
    expect(normalizeSourceUrl('https://Example.COM/repo/?a=1').ok).toBe(false);
    expect(deriveRepoName('https://www.example.com/repo')).toBe('example.com');
    expect(makeUniqueRepoName('bigboss', new Set(['bigboss', 'bigboss-2']))).toBe('bigboss-3');
    expect(buildDebUrl('http://apt.gs/', './debs/621.deb')).toBe('http://apt.gs/debs/621.deb');
    expect(buildIndexCandidateUrls('http://apt.thebigboss.org/repofiles/cydia', 'dists', 'stable', 'main')[0]).toBe(
      'http://apt.thebigboss.org/repofiles/cydia/dists/stable/main/binary-iphoneos-arm/Packages.gz',
    );
  });
});
