#!/usr/bin/env python3
"""Build compact JSON index files for CyDownload Web.

Modes:
  --from-db <archive.db>  Export the 5 live repos from a local CyDownloadRefresh archive.db.
  --live                  Fetch Packages(.bz2/.gz/plain) directly from upstream repos.
"""
from __future__ import annotations

import argparse
import bz2
import gzip
import hashlib
import io
import json
import pathlib
import re
import sqlite3
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime, timezone

USER_AGENT = "Telesphoreo APT-HTTP/1.0.592"
SCHEMA_VERSION = 1

DEFAULT_REPOS = [
    {
        "name": "saurik",
        "baseUrl": "http://apt.saurik.com",
        "layout": "dists",
        "suite": "ios/793.00",
        "component": "main",
        "architecture": "iphoneos-arm",
        "priority": 1,
    },
    {
        "name": "bigboss",
        "baseUrl": "http://apt.thebigboss.org/repofiles/cydia",
        "layout": "dists",
        "suite": "stable",
        "component": "main",
        "architecture": "iphoneos-arm",
        "priority": 2,
    },
    {
        "name": "aptgs",
        "baseUrl": "http://apt.gs",
        "layout": "flat",
        "suite": None,
        "component": None,
        "architecture": "iphoneos-arm",
        "priority": 3,
    },
    {
        "name": "julioverne",
        "baseUrl": "https://julioverne.github.io",
        "layout": "flat",
        "suite": None,
        "component": None,
        "architecture": "iphoneos-arm",
        "priority": 4,
    },
    {
        "name": "cokepokes",
        "baseUrl": "https://cokepokes.github.io",
        "layout": "flat",
        "suite": None,
        "component": None,
        "architecture": "iphoneos-arm",
        "priority": 5,
    },
]

FIRMWARE_RE = re.compile(
    r"(?:firmware|cy\+os\.ios)\s*\(\s*>=\s*([0-9]+(?:\.[0-9]+){0,2})\s*\)",
    re.IGNORECASE,
)


def parse_min_ios(dep_text: str) -> str:
    if not dep_text:
        return ""
    best_text = ""
    best_tuple: tuple[int, ...] | None = None
    for m in FIRMWARE_RE.finditer(dep_text):
        raw = m.group(1)
        parts = [int(p) for p in raw.split(".")]
        padded = tuple(parts + [0] * (4 - len(parts)))
        if best_tuple is None or padded > best_tuple:
            best_tuple = padded
            best_text = raw
    return best_text


def parse_control_stanzas(text: str) -> list[dict[str, str]]:
    stanzas: list[dict[str, str]] = []
    fields: dict[str, str] = {}
    last_key: str | None = None

    def flush() -> None:
        nonlocal fields, last_key
        if fields:
            stanzas.append(fields)
        fields = {}
        last_key = None

    for raw in text.splitlines():
        line = raw.rstrip("\r")
        if not line:
            flush()
            continue
        if line[0] in (" ", "\t"):
            if last_key is not None and last_key in fields:
                fields[last_key] = fields[last_key] + "\n" + line.strip()
            continue
        colon = line.find(":")
        if colon <= 0:
            continue
        key = line[:colon].strip().lower()
        if not key:
            continue
        last_key = key
        if key not in fields:
            fields[key] = line[colon + 1 :].lstrip()

    flush()
    return stanzas


MAX_DECOMPRESSED_BYTES = 64 * 1024 * 1024


def decompress_auto(data: bytes, max_bytes: int = MAX_DECOMPRESSED_BYTES) -> str:
    if data[:3] == b"BZh":
        dec = bz2.BZ2Decompressor()
        chunks: list[bytes] = []
        total = 0
        pos = 0
        step = 64 * 1024
        while not dec.eof:
            if dec.needs_input:
                if pos >= len(data):
                    break
                inp = data[pos : pos + step]
                pos += step
            else:
                inp = b""
            out = dec.decompress(inp, max_length=step)
            total += len(out)
            if total > max_bytes:
                raise RuntimeError(f"Decompressed bzip2 exceeds limit ({max_bytes} bytes)")
            chunks.append(out)
        if not dec.eof:
            raise RuntimeError("Truncated bzip2 stream")
        raw = b"".join(chunks)
    elif data[:2] == b"\x1f\x8b":
        with gzip.GzipFile(fileobj=io.BytesIO(data)) as gz:
            chunks = []
            total = 0
            while True:
                part = gz.read(64 * 1024)
                if not part:
                    break
                total += len(part)
                if total > max_bytes:
                    raise RuntimeError(f"Decompressed gzip exceeds limit ({max_bytes} bytes)")
                chunks.append(part)
        raw = b"".join(chunks)
    else:
        if len(data) > max_bytes:
            raise RuntimeError(f"Plain index exceeds limit ({max_bytes} bytes)")
        raw = data
    return raw.decode("utf-8-sig", errors="replace")


def candidate_urls(repo: dict) -> list[str]:
    root = repo["baseUrl"].rstrip("/")
    if repo["layout"] == "dists":
        stem = f"{root}/dists/{repo['suite']}/{repo['component']}/binary-{repo['architecture']}"
    else:
        stem = root
    return [f"{stem}/Packages.bz2", f"{stem}/Packages.gz", f"{stem}/Packages"]


def fetch_repo_live(repo: dict, timeout: int = 120, retries: int = 3) -> list[list]:
    last_err: Exception | None = None
    for url in candidate_urls(repo):
        for attempt in range(1, retries + 1):
            req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
            try:
                with urllib.request.urlopen(req, timeout=timeout) as resp:
                    data = resp.read()
                text = decompress_auto(data)
                stanzas = parse_control_stanzas(text)
                tuples: list[list] = []
                for s in stanzas:
                    pkg_id = s.get("package", "")
                    ver = s.get("version", "")
                    if not pkg_id or not ver:
                        continue
                    depends = s.get("depends", "")
                    predepends = s.get("pre-depends", "")
                    size_raw = s.get("size", "")
                    try:
                        size_num = max(0, int(size_raw)) if size_raw else 0
                    except ValueError:
                        size_num = 0
                    dep_combined = f"{predepends}, {depends}" if predepends else depends
                    tuples.append([
                        pkg_id,
                        s.get("name") or pkg_id,
                        ver,
                        s.get("section", ""),
                        s.get("description", ""),
                        depends,
                        predepends,
                        s.get("provides", ""),
                        s.get("filename", ""),
                        size_num,
                        s.get("sha256", ""),
                        parse_min_ios(dep_combined),
                        s.get("architecture") or repo["architecture"],
                    ])
                if not tuples:
                    raise RuntimeError(f"No valid packages parsed from {url}")
                return tuples
            except urllib.error.HTTPError as exc:
                last_err = exc
                print(f"  [warn] {url} (attempt {attempt}/{retries}): {exc}", file=sys.stderr)
                if exc.code in (404, 403, 410):
                    break  # Don't retry permanent client errors; move to next candidate URL
            except Exception as exc:  # noqa: BLE001
                last_err = exc
                print(f"  [warn] {url} (attempt {attempt}/{retries}): {exc}", file=sys.stderr)
            if attempt < retries:
                time.sleep(attempt * 2)
    raise RuntimeError(f"Failed to fetch repo {repo['name']}: {last_err}")


def export_from_db(db_path: pathlib.Path) -> tuple[list[dict], dict[str, tuple[list[list], str | None]]]:
    uri = db_path.resolve().as_uri() + "?mode=ro"
    con = sqlite3.connect(uri, uri=True)
    try:
        repo_rows = con.execute(
            "SELECT name, base_url, layout, suite, component, priority, last_fetch "
            "FROM repos WHERE enabled = 1 ORDER BY priority"
        ).fetchall()
        repos: list[dict] = []
        payloads: dict[str, tuple[list[list], str | None]] = {}
        for name, base_url, layout, suite, component, priority, last_fetch in repo_rows:
            pkg_rows = con.execute(
                "SELECT package_id, name, version, section, description, depends, "
                "predepends, provides, filename, size, sha256, min_ios, architecture "
                "FROM packages WHERE repo = ? ORDER BY package_id, version",
                (name,),
            ).fetchall()
            if not pkg_rows:
                continue
            tuples = [
                [
                    r[0] or "",
                    r[1] or "",
                    r[2] or "",
                    r[3] or "",
                    r[4] or "",
                    r[5] or "",
                    r[6] or "",
                    r[7] or "",
                    r[8] or "",
                    int(r[9]) if r[9] else 0,
                    r[10] or "",
                    r[11] or "",
                    r[12] or "iphoneos-arm",
                ]
                for r in pkg_rows
            ]
            repos.append({
                "name": name,
                "baseUrl": base_url,
                "layout": layout,
                "suite": suite,
                "component": component,
                "architecture": "iphoneos-arm",
                "priority": int(priority),
            })
            payloads[name] = (tuples, last_fetch)
        return repos, payloads
    finally:
        con.close()


def write_outputs(
    out_dir: pathlib.Path,
    repos: list[dict],
    payloads: dict[str, tuple[list[list], str | None]],
    missing_repos: list[str] | None = None,
) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    manifest_repos = []
    total_pkgs = 0
    total_raw = 0
    total_gz = 0
    now_iso = datetime.now(timezone.utc).isoformat()

    for repo in repos:
        name = repo["name"]
        if name not in payloads:
            continue
        tuples, fetched_at = payloads[name]
        doc = {
            "repo": name,
            "baseUrl": repo["baseUrl"],
            "layout": repo["layout"],
            "suite": repo["suite"] or None,
            "component": repo["component"] or None,
            "architecture": repo["architecture"],
            "priority": repo["priority"],
            "fetchedAt": fetched_at or now_iso,
            "packages": tuples,
        }
        raw = json.dumps(doc, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        gz_len = len(gzip.compress(raw, compresslevel=6))
        digest = hashlib.sha256(raw).hexdigest()
        filename = f"{name}.json"
        (out_dir / filename).write_bytes(raw)

        total_pkgs += len(tuples)
        total_raw += len(raw)
        total_gz += gz_len
        manifest_repos.append({
            "name": name,
            "baseUrl": repo["baseUrl"],
            "layout": repo["layout"],
            "suite": repo["suite"] or None,
            "component": repo["component"] or None,
            "architecture": repo["architecture"],
            "priority": repo["priority"],
            "pkgCount": len(tuples),
            "fetchedAt": fetched_at or now_iso,
            "file": filename,
            "sha256": digest,
            "bytes": len(raw),
            "gzipBytes": gz_len,
        })
        print(f"  {name:12s} {len(tuples):6d} pkgs  raw={len(raw)/1024:8.1f} KB  gzip={gz_len/1024:7.1f} KB")

    manifest = {
        "schemaVersion": SCHEMA_VERSION,
        "generatedAt": now_iso,
        "totalPackages": total_pkgs,
        "partial": bool(missing_repos),
        "missingRepos": missing_repos or [],
        "repos": manifest_repos,
    }
    manifest_bytes = json.dumps(manifest, ensure_ascii=False, indent=2).encode("utf-8")
    (out_dir / "manifest.json").write_bytes(manifest_bytes)
    print(f"TOTAL: {len(manifest_repos)} repos, {total_pkgs} pkgs, raw={total_raw/1024/1024:.2f} MB, gzip={total_gz/1024/1024:.2f} MB")


def main() -> int:
    parser = argparse.ArgumentParser(description="Build compact CyDownload Web JSON index.")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--from-db", type=pathlib.Path, help="Read from local archive.db")
    mode.add_argument("--live", action="store_true", help="Fetch live upstream repos")
    parser.add_argument(
        "--out",
        type=pathlib.Path,
        default=pathlib.Path(__file__).resolve().parent.parent / "public" / "data",
        help="Output directory (default: web/public/data)",
    )
    parser.add_argument("--allow-partial", action="store_true", help="Keep going if a live repo fails")
    args = parser.parse_args()

    if args.from_db:
        if not args.from_db.exists():
            print(f"DB not found: {args.from_db}", file=sys.stderr)
            return 1
        repos, payloads = export_from_db(args.from_db)
        write_outputs(args.out, repos, payloads)
        return 0

    now_iso = datetime.now(timezone.utc).isoformat()
    payloads: dict[str, tuple[list[list], str | None]] = {}
    ok_repos: list[dict] = []
    missing_repos: list[str] = []
    for repo in DEFAULT_REPOS:
        print(f"Fetching {repo['name']} ({repo['baseUrl']})...", flush=True)
        try:
            tuples = fetch_repo_live(repo)
            payloads[repo["name"]] = (tuples, now_iso)
            ok_repos.append(repo)
        except Exception as exc:  # noqa: BLE001
            print(f"[error] {exc}", file=sys.stderr)
            fallback_file = args.out / f"{repo['name']}.json"
            if fallback_file.exists():
                print(f"  keeping existing snapshot {fallback_file.name}", file=sys.stderr)
                prev = json.loads(fallback_file.read_text(encoding="utf-8"))
                payloads[repo["name"]] = (prev["packages"], prev.get("fetchedAt"))
                ok_repos.append(repo)
            elif not args.allow_partial:
                return 1
            else:
                missing_repos.append(repo["name"])
    if not ok_repos:
        print("No repositories succeeded.", file=sys.stderr)
        return 1
    write_outputs(args.out, ok_repos, payloads, missing_repos=missing_repos)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
