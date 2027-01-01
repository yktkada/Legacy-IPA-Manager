#!/usr/bin/env python3
"""Unified release preparation & zip deflate -9 (.zip) packaging script.

Produces two win-x64 archives under probe/dist/, each containing a single
top-level `Legacy IPA Manager/` directory:
  1. Legacy-IPA-Manager-<ver>.zip                  (Framework-dependent, Recommended)
  2. Legacy-IPA-Manager-<ver>--self-contained.zip  (Self-contained, includes .NET 10 runtime)

Usage:
  python probe/release_package.py                  # preflight + package both .zip locally
  python probe/release_package.py --package-only   # skip preflight, package both .zip locally
  python probe/release_package.py --sync-public    # also verify public worktree (never pushes without --push)
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PUBLIC_DIR = ROOT / "public-readme"
DIST_DIR = ROOT / "probe" / "dist"
IGUI_CSPROJ = ROOT / "IdeviceGui" / "prototype" / "IdeviceGui" / "IdeviceGui.csproj"
PROPS_FILE = ROOT / "Directory.Build.props"
TOOLKIT_MAIN = ROOT / "idevice-toolkit"
TOOLKIT_LOCAL = ROOT / "toolkit"
TOOLKIT_PUBLIC = PUBLIC_DIR / "toolkit"

TOP_FOLDER = "Legacy IPA Manager"
DOC_FILES = [
    "LICENSE",
    "THIRD_PARTY_NOTICES.md",
    "CHANGELOG.md",
    "快速上手.md",
    "QUICK-START.md",
    "使用指南.md",
    "USER-GUIDE.md",
    "README.md",
]


def read_props_version() -> str:
    text = PROPS_FILE.read_text(encoding="utf-8")
    m = re.search(r"<Version>([^<]+)</Version>", text)
    return m.group(1).strip() if m else "0.0.0"


def run(cmd: list[str], cwd: Path = ROOT) -> None:
    print(f"> {' '.join(cmd)}")
    subprocess.run(cmd, cwd=cwd, check=True)


def write_sha256sums(stage_dir: Path) -> None:
    lines: list[str] = []
    for path in sorted(p for p in stage_dir.rglob("*") if p.is_file()):
        rel = path.relative_to(stage_dir).as_posix().replace("/", "\\")
        if rel == "SHA256SUMS.txt":
            continue
        h = hashlib.sha256()
        with path.open("rb") as f:
            for chunk in iter(lambda: f.read(1024 * 1024), b""):
                h.update(chunk)
        lines.append(f"{h.hexdigest()}  {rel}")
    (stage_dir / "SHA256SUMS.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


PREBUILT_LAUNCHERS_DIR = ROOT / "IdeviceGui" / "launcher" / "prebuilt"

REQUIRED_STAGE_FILES = [
    "Legacy IPA Manager.exe",
    "IPA Browser.exe",
    "CyDownload.exe",
    "SHSH Checker.exe",
    "LAN Service.exe",
    "Update Checker.exe",
    "bin/portable-root.marker",
    "bin/IdeviceGui.exe",
    "bin/IdeviceGui.dll",
    "bin/IdeviceGui.Core.dll",
    "bin/IdeviceGui.runtimeconfig.json",
    "bin/IdeviceShared.Core.dll",
    "bin/IdeviceShared.Wpf.dll",
    "bin/IdeviceIndex.exe",
    "bin/IdeviceIndex.dll",
    "bin/IdeviceIndex.Core.dll",
    "bin/IdeviceIndex.runtimeconfig.json",
    "bin/CyDownloadRefresh.exe",
    "bin/CyDownloadRefresh.dll",
    "bin/CyDownload.Core.dll",
    "bin/CyDownloadRefresh.runtimeconfig.json",
    "bin/SHSHChecker.exe",
    "bin/SHSHChecker.dll",
    "bin/SHSHChecker.Core.dll",
    "bin/SHSHChecker.runtimeconfig.json",
    "bin/IdeviceWeb.exe",
    "bin/IdeviceWeb.dll",
    "bin/IdeviceWeb.runtimeconfig.json",
    "bin/IdeviceUpdater.exe",
    "bin/IdeviceUpdater.dll",
    "bin/IdeviceUpdater.runtimeconfig.json",
    "bin/lim.exe",
    "bin/lim.dll",
    "bin/lim.runtimeconfig.json",
    "bin/lim.deps.json",
    "bin/System.CommandLine.dll",
    "bin/AfcHelper.exe",
    "bin/AfcHelper.dll",
    "bin/AfcHelper.runtimeconfig.json",
    "bin/IdeviceIconHelper.exe",
    "bin/IdeviceIconHelper.dll",
    "bin/IdeviceIconHelper.runtimeconfig.json",
    "bin/zh-CN/IdeviceGui.resources.dll",
    "bin/zh-CN/IdeviceIndex.resources.dll",
    "bin/zh-CN/CyDownloadRefresh.resources.dll",
    "bin/zh-CN/SHSHChecker.resources.dll",
    "bin/zh-CN/IdeviceWeb.resources.dll",
    "bin/zh-CN/IdeviceUpdater.resources.dll",
    "bin/zh-CN/lim.resources.dll",
    "bin/e_sqlite3.dll",
    "bin/SharpCompress.dll",
    "bin/Renci.SshNet.dll",
    "bin/BouncyCastle.Cryptography.dll",
    "bin/Microsoft.Extensions.Logging.Abstractions.dll",
    "bin/Microsoft.Extensions.DependencyInjection.Abstractions.dll",
    "bin/ideviceinstaller.exe",
    "bin/idevice_id.exe",
    "bin/ideviceinfo.exe",
    "bin/idevicename.exe",
    "bin/idevicediagnostics.exe",
    "bin/aria2c.exe",
    "bin/aria2.manifest.json",
    "bin/LICENSES/aria2-LICENSE.txt",
    "bin/LICENSES/aria2-SOURCE.txt",
    "bin/LICENSES/ideviceinstaller-COPYING",
    "LICENSE",
    "THIRD_PARTY_NOTICES.md",
]

RUNTIMECONFIG_FILES = [
    "bin/IdeviceGui.runtimeconfig.json",
    "bin/IdeviceIndex.runtimeconfig.json",
    "bin/CyDownloadRefresh.runtimeconfig.json",
    "bin/SHSHChecker.runtimeconfig.json",
    "bin/IdeviceWeb.runtimeconfig.json",
    "bin/IdeviceUpdater.runtimeconfig.json",
    "bin/lim.runtimeconfig.json",
    "bin/AfcHelper.runtimeconfig.json",
    "bin/IdeviceIconHelper.runtimeconfig.json",
]


LAUNCHER_EXES = [
    "Legacy IPA Manager.exe",
    "IPA Browser.exe",
    "CyDownload.exe",
    "SHSH Checker.exe",
    "LAN Service.exe",
    "Update Checker.exe",
]


def verify_pe_gui_launcher(exe_path: Path) -> None:
    size = exe_path.stat().st_size
    if not (64 * 1024 <= size <= 512 * 1024):
        raise RuntimeError(f"Launcher size out of expected range (64-512 KiB): {exe_path.name} ({size} bytes)")
    data = exe_path.read_bytes()
    if len(data) < 0x40 or data[:2] != b"MZ":
        raise RuntimeError(f"Launcher missing MZ header: {exe_path.name}")
    pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
    if pe_offset + 4 + 20 + 70 > len(data) or data[pe_offset : pe_offset + 4] != b"PE\x00\x00":
        raise RuntimeError(f"Launcher missing PE header: {exe_path.name}")
    opt_offset = pe_offset + 4 + 20
    opt_magic = struct.unpack_from("<H", data, opt_offset)[0]
    if opt_magic not in (0x10B, 0x20B):
        raise RuntimeError(f"Launcher has invalid PE optional header magic 0x{opt_magic:X}: {exe_path.name}")
    subsystem = struct.unpack_from("<H", data, opt_offset + 68)[0]
    if subsystem != 2:  # IMAGE_SUBSYSTEM_WINDOWS_GUI
        raise RuntimeError(f"Launcher is not GUI subsystem (subsystem={subsystem}): {exe_path.name}")


def verify_prebuilt_launchers(prebuilt_dir: Path = PREBUILT_LAUNCHERS_DIR) -> None:
    sums_path = prebuilt_dir / "SHA256SUMS.txt"
    if not sums_path.is_file():
        raise RuntimeError(f"Missing prebuilt launcher checksum file: {sums_path}")
    expected: dict[str, str] = {}
    for line in sums_path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line:
            continue
        parts = line.split("  ", 1)
        if len(parts) != 2:
            raise RuntimeError(f"Invalid line in {sums_path}: {line}")
        expected[parts[1]] = parts[0].lower()
    missing_entries = [name for name in LAUNCHER_EXES if name not in expected]
    if missing_entries:
        raise RuntimeError(f"{sums_path} missing entries: {', '.join(missing_entries)}")
    for name in LAUNCHER_EXES:
        exe_path = prebuilt_dir / name
        if not exe_path.is_file():
            raise RuntimeError(f"Missing prebuilt launcher: {exe_path}")
        actual = hashlib.sha256(exe_path.read_bytes()).hexdigest().lower()
        if actual != expected[name]:
            raise RuntimeError(f"Prebuilt launcher SHA256 mismatch for {name}: expected {expected[name]}, got {actual}")
        verify_pe_gui_launcher(exe_path)


def verify_staged_payload(stage_dir: Path, self_contained: bool, allow_dotnet_fallback: bool = False) -> None:
    missing = [rel for rel in REQUIRED_STAGE_FILES if not (stage_dir / rel).is_file()]
    if missing:
        raise RuntimeError(f"Missing staged release files ({stage_dir}): {', '.join(missing)}")

    for launcher_name in LAUNCHER_EXES:
        verify_pe_gui_launcher(stage_dir / launcher_name)

    if self_contained:
        sc_missing = [
            rel for rel in ("bin/System.Windows.Forms.dll", "bin/System.Windows.Forms.Primitives.dll")
            if not (stage_dir / rel).is_file()
        ]
        if sc_missing:
            raise RuntimeError(f"Missing self-contained WinForms runtime files ({stage_dir}): {', '.join(sc_missing)}")
        for cfg in RUNTIMECONFIG_FILES:
            data = json.loads((stage_dir / cfg).read_text(encoding="utf-8"))
            if "includedFrameworks" not in data.get("runtimeOptions", {}):
                raise RuntimeError(f"Self-contained runtimeconfig missing 'includedFrameworks': {cfg}")

    for rel in (
        "bin/data",
        "bin/logs",
        "bin/cydownload",
        "bin/web",
        "bin/library",
        "bin/index",
        "bin/backups",
        "bin/ssh",
    ):
        if (stage_dir / rel).exists():
            raise RuntimeError(f"Forbidden runtime directory leaked into staged release: {rel}")

    forbidden_files = []
    for p in stage_dir.rglob("*"):
        if not p.is_file():
            continue
        low = p.name.lower()
        if (
            low.endswith((".pdb", ".zip", ".db", ".db-wal", ".db-shm", ".sqlite", ".sqlite3", ".log", ".tmp"))
            or ".bak" in low
            or low == "sshdeb.tar"
        ):
            forbidden_files.append(p.relative_to(stage_dir).as_posix())
    if forbidden_files:
        raise RuntimeError(f"Forbidden dev/backup/runtime files leaked into staged release: {', '.join(forbidden_files[:10])}")

    smoke = subprocess.run(
        [str(stage_dir / "SHSH Checker.exe"), "--pipe", "--self-check"],
        cwd=stage_dir,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=15,
    )
    if smoke.returncode == 0xC0000142 and allow_dotnet_fallback:
        print("  [warn] SHSHChecker launcher returned 0xC0000142; retrying via dotnet exec (--allow-dotnet-fallback).")
        smoke = subprocess.run(
            [
                "dotnet",
                "exec",
                "--runtimeconfig",
                str(stage_dir / "bin" / "SHSHChecker.runtimeconfig.json"),
                str(stage_dir / "bin" / "SHSHChecker.dll"),
                "--pipe",
                "--self-check",
            ],
            cwd=stage_dir,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=15,
        )
    if smoke.returncode != 0:
        raise RuntimeError(
            f"Staged SHSHChecker --pipe --self-check failed (exit={smoke.returncode}): "
            f"{smoke.stderr.strip() or smoke.stdout.strip()}"
        )
    payload = json.loads(smoke.stdout.strip())
    if not payload.get("ok"):
        raise RuntimeError(f"Staged SHSHChecker --pipe --self-check ok!=true: {smoke.stdout.strip()}")


def stage_payload(
    bin_dir: Path,
    stage_dir: Path,
    toolkit_dir: Path,
    self_contained: bool,
    version: str,
    allow_dotnet_fallback: bool = False,
) -> None:
    if stage_dir.exists():
        shutil.rmtree(stage_dir)
    bin_stage = stage_dir / "bin"
    bin_stage.mkdir(parents=True, exist_ok=True)

    shutil.copytree(bin_dir, bin_stage, dirs_exist_ok=True)
    for runtime_sub in ("data", "logs", "cydownload", "web", "library", "index", "backups", "ssh"):
        sub = bin_stage / runtime_sub
        if sub.exists():
            shutil.rmtree(sub)

    shutil.copytree(toolkit_dir, bin_stage, dirs_exist_ok=True)
    for stale in ("README.md", "SHA256SUMS.txt"):
        stale_path = bin_stage / stale
        if stale_path.exists():
            stale_path.unlink()
    for p in list(bin_stage.rglob("*")):
        if not p.is_file():
            continue
        low = p.name.lower()
        if (
            low.endswith((".pdb", ".zip", ".db", ".db-wal", ".db-shm", ".sqlite", ".sqlite3", ".log", ".tmp"))
            or ".bak" in low
            or low == "sshdeb.tar"
        ):
            p.unlink()
    (bin_stage / "portable-root.marker").write_text("", encoding="utf-8")

    verify_prebuilt_launchers(PREBUILT_LAUNCHERS_DIR)
    for launcher_name in LAUNCHER_EXES:
        src_launcher = PREBUILT_LAUNCHERS_DIR / launcher_name
        shutil.copy2(src_launcher, stage_dir / launcher_name)

    for name in DOC_FILES:
        src = ROOT / name
        if not src.exists() and (PUBLIC_DIR / name).exists():
            src = PUBLIC_DIR / name
        if src.exists():
            shutil.copy2(src, stage_dir / name)

    assets_src = ROOT / "assets" if (ROOT / "assets").exists() else PUBLIC_DIR / "assets"
    if assets_src.exists():
        shutil.copytree(assets_src, stage_dir / "assets", dirs_exist_ok=True)

    verify_staged_payload(stage_dir, self_contained, allow_dotnet_fallback=allow_dotnet_fallback)
    write_sha256sums(stage_dir)


def compress_zip_deflate9(stage_parent: Path, out_archive: Path) -> None:
    out_archive.parent.mkdir(parents=True, exist_ok=True)
    if out_archive.exists():
        out_archive.unlink()

    top_dir = stage_parent / TOP_FOLDER
    with zipfile.ZipFile(
        out_archive,
        mode="w",
        compression=zipfile.ZIP_DEFLATED,
        compresslevel=9,
    ) as zf:
        for file_path in sorted(p for p in top_dir.rglob("*") if p.is_file()):
            arcname = file_path.relative_to(stage_parent).as_posix()
            zf.write(file_path, arcname=arcname)

    with zipfile.ZipFile(out_archive, mode="r") as zf:
        bad = zf.testzip()
        if bad is not None:
            raise RuntimeError(f"Zip integrity check failed at entry: {bad}")
        entries = zf.namelist()
        if not entries or not all(e.startswith(f"{TOP_FOLDER}/") for e in entries):
            raise RuntimeError(f"Zip layout check failed: expected single top-level '{TOP_FOLDER}/' folder")
        print(f"  [ok] Verified {len(entries)} zip entries in {out_archive.name}")


def build_and_package(version: str, allow_dotnet_fallback: bool = False) -> list[Path]:
    outputs: list[Path] = []
    toolkit = TOOLKIT_MAIN if TOOLKIT_MAIN.exists() else (TOOLKIT_LOCAL if TOOLKIT_LOCAL.exists() else TOOLKIT_PUBLIC)

    # 1. Recommended: Framework-dependent build
    run([
        "dotnet", "build", str(IGUI_CSPROJ),
        "-c", "Release", "--nologo",
        f"-p:ToolkitDir={toolkit}",
    ])
    rec_bin = IGUI_CSPROJ.parent / "bin" / "Release" / "net10.0-windows"
    rec_stage_root = DIST_DIR / "_stage_recommended"
    stage_payload(rec_bin, rec_stage_root / TOP_FOLDER, toolkit, self_contained=False, version=version, allow_dotnet_fallback=allow_dotnet_fallback)
    rec_archive = DIST_DIR / f"Legacy-IPA-Manager-{version}.zip"
    compress_zip_deflate9(rec_stage_root, rec_archive)
    shutil.rmtree(rec_stage_root, ignore_errors=True)
    outputs.append(rec_archive)

    # 2. Self-contained: includes .NET 10 runtime
    sc_pub = DIST_DIR / "_publish_self_contained"
    if sc_pub.exists():
        shutil.rmtree(sc_pub)
    run([
        "dotnet", "publish", str(IGUI_CSPROJ),
        "-c", "Release", "-r", "win-x64", "--self-contained", "true",
        "--nologo", f"-p:ToolkitDir={toolkit}",
        "-o", str(sc_pub),
    ])
    sc_stage_root = DIST_DIR / "_stage_self_contained"
    stage_payload(sc_pub, sc_stage_root / TOP_FOLDER, toolkit, self_contained=True, version=version, allow_dotnet_fallback=allow_dotnet_fallback)
    sc_archive = DIST_DIR / f"Legacy-IPA-Manager-{version}--self-contained.zip"
    compress_zip_deflate9(sc_stage_root, sc_archive)
    shutil.rmtree(sc_pub, ignore_errors=True)
    shutil.rmtree(sc_stage_root, ignore_errors=True)
    outputs.append(sc_archive)

    return outputs


def main() -> int:
    parser = argparse.ArgumentParser(description="Legacy IPA Manager release packaging tool")
    parser.add_argument("--version", default=read_props_version(), help="Release version (default from Directory.Build.props)")
    parser.add_argument("--package-only", action="store_true", help="Skip preflight_check.py")
    parser.add_argument("--sync-public", action="store_true", help="Run release build & fast test gate in public-readme")
    parser.add_argument(
        "--allow-dotnet-fallback",
        action="store_true",
        help="Allow falling back to `dotnet exec` if staged SHSHChecker launcher exits with 0xC0000142",
    )
    args = parser.parse_args()

    preflight_script = ROOT / "probe" / "preflight_check.py"
    if not args.package_only:
        if preflight_script.is_file():
            run([sys.executable, str(preflight_script)])
        else:
            print("  [info] probe/preflight_check.py not present; skipping preflight checks.")

    if args.sync_public:
        if not PUBLIC_DIR.exists():
            raise RuntimeError(f"public worktree not found: {PUBLIC_DIR}")
        run(["dotnet", "build", "IdeviceGui/prototype/IdeviceGui/IdeviceGui.csproj", "-c", "Release", "--nologo"], cwd=PUBLIC_DIR)
        run([
            "dotnet", "test", "tests/IdeviceGui.Tests/IdeviceGui.Tests.csproj",
            "-c", "Release", "--nologo", "--", "--filter-not-trait", "Category=Integration", "--filter-not-trait", "Category=Ui",
        ], cwd=PUBLIC_DIR)
        run([
            "dotnet", "test", "tests/IdeviceGui.Tests/IdeviceGui.Tests.csproj",
            "-c", "Release", "--nologo", "--no-build", "--", "--filter-trait", "Category=Ui", "--filter-not-trait", "Category=Integration", "--parallel", "none",
        ], cwd=PUBLIC_DIR)
        run([
            "dotnet", "test", "tests/IdeviceGui.Tests/IdeviceGui.Tests.csproj",
            "-c", "Release", "--nologo", "--no-build", "--", "--filter-trait", "Category=MultiProcess", "--parallel", "none",
        ], cwd=PUBLIC_DIR)

    archives = build_and_package(args.version, allow_dotnet_fallback=args.allow_dotnet_fallback)
    print("\n=== Release Archives Ready ===")
    for item in archives:
        size_mib = item.stat().st_size / (1024 * 1024)
        print(f"  - {item} ({size_mib:.2f} MiB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
