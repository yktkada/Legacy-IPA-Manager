/**
 * Debian 822 control / `Packages` parser.
 * Exact port of `CyDownloadRefresh.Core.Deb.ControlFileParser`:
 * - Case-insensitive field names
 * - Line continuations (leading space or tab)
 * - EOF flush without trailing blank line
 * - `Key:value` without space after colon
 * - First occurrence wins on duplicate fields
 */
export type ControlStanza = Map<string, string>;

export function parseControlFile(text: string | null | undefined): ControlStanza[] {
  if (!text) return [];

  const stanzas: ControlStanza[] = [];
  let fields: ControlStanza = new Map();
  let lastKey: string | null = null;

  const flush = (): void => {
    if (fields.size > 0) {
      stanzas.push(fields);
      fields = new Map();
      lastKey = null;
    }
  };

  let start = 0;
  const len = text.length;

  while (start <= len) {
    let end = text.indexOf('\n', start);
    if (end === -1) end = len;

    let rawEnd = end;
    if (rawEnd > start && text.charCodeAt(rawEnd - 1) === 13) rawEnd--;
    const line = text.slice(start, rawEnd);
    start = end + 1;

    if (line.length === 0) {
      flush();
      if (end === len) break;
      continue;
    }

    const first = line.charCodeAt(0);
    if (first === 32 || first === 9) {
      if (lastKey !== null) {
        const current = fields.get(lastKey);
        if (current !== undefined) {
          fields.set(lastKey, `${current}\n${line.trim()}`);
        }
      }
      if (end === len) break;
      continue;
    }

    const colon = line.indexOf(':');
    if (colon <= 0) {
      if (end === len) break;
      continue;
    }

    const key = line.slice(0, colon).trim().toLowerCase();
    if (key.length === 0) {
      if (end === len) break;
      continue;
    }

    lastKey = key;
    if (!fields.has(key)) {
      fields.set(key, line.slice(colon + 1).replace(/^\s+/, ''));
    }

    if (end === len) break;
  }

  flush();
  return stanzas;
}

export function getControlField(stanza: ControlStanza, key: string): string {
  return stanza.get(key.toLowerCase()) ?? '';
}
