#!/usr/bin/env python3
"""Verify or populate the local idevice toolkit directory from a Release archive or existing folder.

Legacy IPA Manager requires a Windows x64 toolkit directory (passed via -p:ToolkitDir=<dir>,
or auto-detected at ./idevice-toolkit or ./toolkit) to build and run.

Usage:
  python scripts/setup_toolkit.py --check
  python scripts/setup_toolkit.py --check --dest path/to/toolkit
  python scripts/setup_toolkit.py --from-zip Legacy-IPA-Manager-1.4.0.zip
  python scripts/setup_toolkit.py --from-dir path/to/existing/bin --dest idevice-toolkit
"""

from __future__ import annotations

import argparse
import json
import shutil
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

REQUIRED_EXECUTABLES = [
    "ideviceinstaller.exe",
    "idevice_id.exe",
    "ideviceinfo.exe",
    "idevicediagnostics.exe",
    "idevicename.exe",
    "aria2c.exe",
]

REQUIRED_METADATA = [
    "aria2.manifest.json",
]

REQUIRED_DLLS = [
    "libbz2-1.dll",
    "libcrypto-3-x64.dll",
    "libimobiledevice-1.0.dll",
    "libimobiledevice-glue-1.0.dll",
    "liblzma-5.dll",
    "libplist-2.0.dll",
    "libssl-3-x64.dll",
    "libusbmuxd-2.0.dll",
    "libzip.dll",
    "libzstd.dll",
    "zlib1.dll",
]

OPTIONAL_FILES = [
    "aria2-LICENSE.txt",
    "aria2-LICENSE-OpenSSL.txt",
    "aria2-SOURCE.txt",
]

ALL_ROOT_FILES = REQUIRED_EXECUTABLES + REQUIRED_METADATA + REQUIRED_DLLS


def default_toolkit_dir() -> Path:
    for name in ("idevice-toolkit", "toolkit"):
        candidate = ROOT / name
        if (candidate / "ideviceinstaller.exe").is_file():
            return candidate
    return ROOT / "idevice-toolkit"


def check_toolkit(dest: Path) -> int:
    missing: list[str] = []
    for name in ALL_ROOT_FILES:
        if not (dest / name).is_file():
            missing.append(name)

    licenses_dir = dest / "LICENSES"
    has_licenses = licenses_dir.is_dir() and any(licenses_dir.iterdir())
    if not has_licenses:
        missing.append("LICENSES/*")

    if missing:
        print(f"[FAIL] Toolkit directory incomplete: {dest}")
        for item in missing:
            print(f"  missing: {item}")
        print("\nHint: copy from an existing Legacy IPA Manager Release .zip:")
        print("  python scripts/setup_toolkit.py --from-zip Legacy-IPA-Manager-<ver>.zip")
        return 1

    manifest_path = dest / "aria2.manifest.json"
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        aria_ver = manifest.get("version", "unknown")
    except Exception as exc:
        print(f"[FAIL] Invalid aria2.manifest.json: {exc}")
        return 1

    print(f"[OK] Toolkit ready: {dest}")
    print(f"  executables: {len(REQUIRED_EXECUTABLES)}, dlls: {len(REQUIRED_DLLS)}, aria2: {aria_ver}")
    return 0


def populate_from_zip(zip_path: Path, dest: Path) -> int:
    if not zip_path.is_file():
        print(f"[FAIL] Archive not found: {zip_path}")
        return 1

    wanted_names = {n.lower(): n for n in (ALL_ROOT_FILES + OPTIONAL_FILES)}
    copied = 0
    dest.mkdir(parents=True, exist_ok=True)
    licenses_out = dest / "LICENSES"

    with zipfile.ZipFile(zip_path, "r") as zf:
        for info in zf.infolist():
            if info.is_dir():
                continue
            posix = info.filename.replace("\\", "/")
            lower = posix.lower()
            parts = posix.split("/")

            # Match files inside <Top>/bin/<name> or <Top>/bin/LICENSES/<file>
            if len(parts) >= 2 and parts[-2].lower() == "licences":
                continue
            if len(parts) >= 3 and parts[-2].lower() == "licenses":
                out_file = licenses_out / parts[-1]
                out_file.parent.mkdir(parents=True, exist_ok=True)
                with zf.open(info) as src, out_file.open("wb") as dst:
                    shutil.copyfileobj(src, dst)
                copied += 1
                continue

            base_lower = parts[-1].lower()
            if base_lower in wanted_names and ("/bin/" in f"/{lower}" or len(parts) <= 2):
                out_file = dest / wanted_names[base_lower]
                with zf.open(info) as src, out_file.open("wb") as dst:
                    shutil.copyfileobj(src, dst)
                copied += 1

    print(f"Extracted {copied} toolkit file(s) from {zip_path.name} -> {dest}")
    return check_toolkit(dest)


def populate_from_dir(src_dir: Path, dest: Path) -> int:
    if not src_dir.is_dir():
        print(f"[FAIL] Source directory not found: {src_dir}")
        return 1

    dest.mkdir(parents=True, exist_ok=True)
    copied = 0
    for name in ALL_ROOT_FILES + OPTIONAL_FILES:
        src = src_dir / name
        if src.is_file():
            shutil.copy2(src, dest / name)
            copied += 1

    src_licenses = src_dir / "LICENSES"
    if src_licenses.is_dir():
        dst_licenses = dest / "LICENSES"
        dst_licenses.mkdir(parents=True, exist_ok=True)
        for item in src_licenses.iterdir():
            if item.is_file():
                shutil.copy2(item, dst_licenses / item.name)
                copied += 1

    print(f"Copied {copied} toolkit file(s) from {src_dir} -> {dest}")
    return check_toolkit(dest)


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify or populate the Legacy IPA Manager toolkit directory.")
    parser.add_argument("--dest", type=Path, default=default_toolkit_dir(), help="Target toolkit directory (default: idevice-toolkit or toolkit)")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--check", action="store_true", help="Verify that the toolkit directory has all required files")
    group.add_argument("--from-zip", type=Path, help="Extract required toolkit files from a Release .zip archive")
    group.add_argument("--from-dir", type=Path, help="Copy required toolkit files from an existing bin/ or toolkit/ directory")
    args = parser.parse_args()

    if args.from_zip:
        return populate_from_zip(args.from_zip.resolve(), args.dest.resolve())
    if args.from_dir:
        return populate_from_dir(args.from_dir.resolve(), args.dest.resolve())
    return check_toolkit(args.dest.resolve())


if __name__ == "__main__":
    sys.exit(main())
