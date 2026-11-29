# IdeviceIndex JSON Integration Schema (`legacy-ipa-index` v1)

> Applies to `IdeviceIndex` (`IndexImporter.cs`). Supports `.json`, `.jsonl`, `.jsonl.gz`, and `manifest.json` packages (full replace or incremental upsert/delete).
> Placeholder examples: [examples/index/sample-index.json](../examples/index/sample-index.json) and [examples/index/sample-manifest.json](../examples/index/sample-manifest.json).

---

## 1. Supported Input Formats

1. **Single `.json` array**: top-level `[ { ... }, ... ]`
2. **Single `.json` wrapper object**:
   - `{ "entries": [ { ... }, ... ] }` (or `{ "operations": [ { ... }, ... ] }`)
   - Optional metadata fields: `"schema": "legacy-ipa-index"`, `"schema_version": 1`, `"revision": "2026-11-29"`
3. **Streaming `.jsonl` / `.jsonl.gz`**: one JSON record object per line (recommended for 10,000+ entries).
4. **Manifest package (`manifest.json`)**: points to a base `entries` file (`jsonl` / `jsonl.gz`) plus optional incremental `deltas` array.

---

## 2. Record Object Fields

| Field | Type | Required | Description |
|---|---|---|---|
| `op` | string | No | `"upsert"` (default) or `"delete"`. |
| `id` | string | No | Unique entry ID. Defaults to `"{bundle_id.ToLowerInvariant()}@{version}"` (or `@unknown` if `version` is empty). |
| `bundle_id` | string | Yes (for `upsert`) | iOS `CFBundleIdentifier` (e.g. `"com.example.classicapp"`). |
| `title` | string | No | Display app name. |
| `version` | string | No | `CFBundleShortVersionString` (e.g. `"1.4.2"`). |
| `build` | string | No | `CFBundleVersion` build string. |
| `min_os` | string | No | Minimum iOS version string (e.g. `"6.0"`). |
| `device_family` | string[] | No | Subset of `["iPhone", "iPad", "AppleTV"]`. |
| `arch` | string[] | No | Subset of `["armv6", "armv7", "armv7s", "armv7f", "arm64", "arm64e", "x86_64"]`. |
| `origin` | string | No | Package origin tag (e.g. `"appstore"`, `"archive"`, `"unknown"`). |
| `size` | integer | No | IPA size in bytes (`>= 0`). |
| `size_exact` | boolean | No | `true` if `size` is exact byte length. |
| `icon` | string | No | Relative icon path under the index directory (e.g. `"icons/com.example.classicapp.png"`). Absolute paths and `:`/`/`-prefixed paths are rejected. |
| `category` | string | No | Primary category / genre. |
| `subgenre` | string | No | Secondary genre. |
| `developer` | string | No | Developer / publisher name. |
| `distribution` | string | No | Defaults to `"private"` when omitted. |
| `updated_at` | string | No | ISO-8601 UTC timestamp (e.g. `"2026-11-29T00:00:00Z"`). |
| `descriptions` | object | No | Language-keyed map of plain-text descriptions (e.g. `{ "en": "...", "zh-CN": "..." }`). |
| `sources` | object[] | No | Download mirror list (only `http://` and `https://` URLs are accepted). |

### `sources[]` Item Fields

| Field | Type | Required | Description |
|---|---|---|---|
| `url` | string | Yes | Direct `http://` or `https://` download URL. Non-HTTP(S) schemes are ignored. |
| `page` | string | No | Optional `http://` / `https://` reference / landing page URL. |
| `source_id` | string | No | Mirror identifier (e.g. `"mirror-primary"`). |
| `size` | integer | No | File size in bytes for this mirror (`>= 0`). |
| `sha256` | string | No | Lowercase hex SHA-256 checksum verified by `IdeviceIndex` after download. |
| `status` | string | No | `"ok"` (default) or status tag. |
| `last_checked` | string | No | ISO-8601 UTC timestamp of last availability check. |

---

## 3. Delete Record (`op: "delete"`)

When importing incremental updates (`op: "delete"`), supply either `id`, or `bundle_id` (+ optional `version`):

```json
{ "op": "delete", "id": "com.example.oldapp@1.0.0" }
```

---

## 4. `manifest.json` Structure

```json
{
  "schema": "legacy-ipa-index",
  "schema_version": 1,
  "revision": "2026-11-29.1",
  "entries": {
    "path": "entries.jsonl.gz",
    "format": "jsonl",
    "compression": "gzip"
  },
  "deltas": [
    {
      "path": "delta-2026-11-29.jsonl",
      "format": "jsonl",
      "compression": "none"
    }
  ]
}
```
