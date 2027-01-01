#!/usr/bin/env python3
"""Stage and optionally pack a shared self-contained win-x64 MSIX for Microsoft Store.

Publishes IdeviceGui, IdeviceIndex, CyDownloadRefresh, SHSHCheckerWin, AfcHelper,
and IdeviceIconHelper into a single flat directory so all six executables share
one .NET 10 / WPF runtime copy while each retains its own self-contained
`*.runtimeconfig.json` (`includedFrameworks`).

Usage:
  python probe/package_msix.py
  python probe/package_msix.py --stage-only
  python probe/package_msix.py --identity-name <Name> --publisher "<CN=...>" --publisher-display "<Display>"
"""

from __future__ import annotations

import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROPS_FILE = ROOT / "Directory.Build.props"
TOOLKIT_MAIN = ROOT / "idevice-toolkit"
TOOLKIT_LOCAL = ROOT / "toolkit"
TOOLKIT_PUBLIC = ROOT / "public-readme" / "toolkit"
MSIX_DIR = ROOT / "IdeviceGui" / "msix"
MANIFEST_TEMPLATE = MSIX_DIR / "AppxManifest.xml"
ASSETS_DIR = MSIX_DIR / "Assets"
DIST_DIR = ROOT / "probe" / "dist"
STAGE_DIR = DIST_DIR / "_stage_msix"

PROJECTS = [
    ROOT / "IdeviceGui" / "AfcHelper" / "AfcHelper.csproj",
    ROOT / "IdeviceGui" / "prototype" / "IdeviceIconHelper" / "IdeviceIconHelper.csproj",
    ROOT / "IdeviceGui" / "prototype" / "IdeviceIndex" / "IdeviceIndex.csproj",
    ROOT / "IdeviceGui" / "prototype" / "CyDownloadRefresh" / "CyDownloadRefresh.csproj",
    ROOT / "IdeviceGui" / "prototype" / "SHSHCheckerWin" / "SHSHCheckerWin.csproj",
    ROOT / "IdeviceGui" / "prototype" / "IdeviceWeb" / "IdeviceWeb.csproj",
    ROOT / "IdeviceGui" / "prototype" / "IdeviceUpdater" / "IdeviceUpdater.csproj",
    ROOT / "IdeviceGui" / "prototype" / "LimCli" / "LimCli.csproj",
    ROOT / "IdeviceGui" / "prototype" / "IdeviceGui" / "IdeviceGui.csproj",
]

REQUIRED_BINARIES = [
    "IdeviceGui.exe",
    "IdeviceGui.dll",
    "IdeviceGui.Core.dll",
    "IdeviceIndex.exe",
    "IdeviceIndex.dll",
    "IdeviceIndex.Core.dll",
    "CyDownloadRefresh.exe",
    "CyDownloadRefresh.dll",
    "CyDownload.Core.dll",
    "SHSHChecker.exe",
    "SHSHChecker.dll",
    "SHSHChecker.Core.dll",
    "IdeviceShared.Core.dll",
    "IdeviceShared.Wpf.dll",
    "IdeviceWeb.exe",
    "IdeviceWeb.dll",
    "IdeviceUpdater.exe",
    "IdeviceUpdater.dll",
    "lim.exe",
    "lim.dll",
    "lim.runtimeconfig.json",
    "lim.deps.json",
    "System.CommandLine.dll",
    "WindowsFormsIntegration.dll",
    "Microsoft.AspNetCore.dll",
    "Microsoft.AspNetCore.Server.Kestrel.Core.dll",
    "System.Windows.Forms.dll",
    "System.Windows.Forms.Primitives.dll",
    "AfcHelper.exe",
    "AfcHelper.dll",
    "IdeviceIconHelper.exe",
    "IdeviceIconHelper.dll",
    "ideviceinstaller.exe",
    "idevice_id.exe",
    "ideviceinfo.exe",
    "idevicediagnostics.exe",
    "idevicename.exe",
    "aria2c.exe",
    "aria2.manifest.json",
    "e_sqlite3.dll",
    "SharpCompress.dll",
    "Renci.SshNet.dll",
    "BouncyCastle.Cryptography.dll",
    "Microsoft.Extensions.Logging.Abstractions.dll",
    "Microsoft.Extensions.DependencyInjection.Abstractions.dll",
    "zh-CN/IdeviceGui.resources.dll",
    "zh-CN/IdeviceIndex.resources.dll",
    "zh-CN/CyDownloadRefresh.resources.dll",
    "zh-CN/SHSHChecker.resources.dll",
    "zh-CN/IdeviceWeb.resources.dll",
    "zh-CN/IdeviceUpdater.resources.dll",
    "zh-CN/lim.resources.dll",
    "LICENSES/aria2-LICENSE.txt",
    "LICENSES/aria2-SOURCE.txt",
    "LICENSES/ideviceinstaller-COPYING",
    "coreclr.dll",
    "hostfxr.dll",
    "LICENSE",
    "THIRD_PARTY_NOTICES.md",
]

REQUIRED_RUNTIMECONFIGS = [
    "IdeviceGui.runtimeconfig.json",
    "IdeviceIndex.runtimeconfig.json",
    "CyDownloadRefresh.runtimeconfig.json",
    "SHSHChecker.runtimeconfig.json",
    "IdeviceWeb.runtimeconfig.json",
    "IdeviceUpdater.runtimeconfig.json",
    "lim.runtimeconfig.json",
    "AfcHelper.runtimeconfig.json",
    "IdeviceIconHelper.runtimeconfig.json",
]


def read_props_version() -> str:
    text = PROPS_FILE.read_text(encoding="utf-8")
    m = re.search(r"<Version>([^<]+)</Version>", text)
    return m.group(1).strip() if m else "1.2.0"


def to_msix_version(raw: str) -> str:
    parts = [int(p) for p in re.findall(r"\d+", raw)[:4]]
    while len(parts) < 4:
        parts.append(0)
    return ".".join(str(p) for p in parts)


def run(cmd: list[str], cwd: Path = ROOT) -> None:
    print(f"> {' '.join(cmd)}")
    subprocess.run(cmd, cwd=cwd, check=True)


def find_makeappx(explicit: str | None) -> Path | None:
    if explicit:
        p = Path(explicit)
        return p if p.is_file() else None

    which = shutil.which("makeappx.exe") or shutil.which("makeappx")
    if which:
        return Path(which)

    patterns = [
        r"C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe",
        os.path.expandvars(r"%USERPROFILE%\.nuget\packages\microsoft.windows.sdk.buildtools\*\bin\*\x64\makeappx.exe"),
        os.path.expandvars(r"%USERPROFILE%\.nuget\packages\microsoft.windows.sdk.buildtools\*\bin\x64\makeappx.exe"),
    ]
    matches: list[Path] = []
    for pat in patterns:
        matches.extend(Path(m) for m in glob.glob(pat))
    return sorted(matches)[-1] if matches else None


def render_manifest(
    dest: Path,
    version: str,
    identity_name: str | None,
    publisher: str | None,
    publisher_display: str | None,
) -> None:
    ET.register_namespace("", "http://schemas.microsoft.com/appx/manifest/foundation/windows10")
    ET.register_namespace("uap", "http://schemas.microsoft.com/appx/manifest/uap/windows10")
    ET.register_namespace("rescap", "http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities")

    tree = ET.parse(MANIFEST_TEMPLATE)
    root = tree.getroot()
    ns = {"f": "http://schemas.microsoft.com/appx/manifest/foundation/windows10"}

    ident = root.find("f:Identity", ns)
    if ident is None:
        raise RuntimeError("AppxManifest.xml missing <Identity>")
    ident.set("Version", to_msix_version(version))
    if identity_name:
        ident.set("Name", identity_name)
    if publisher:
        ident.set("Publisher", publisher)

    props = root.find("f:Properties", ns)
    if props is not None and publisher_display:
        pub_disp = props.find("f:PublisherDisplayName", ns)
        if pub_disp is not None:
            pub_disp.text = publisher_display

    tree.write(dest, encoding="utf-8", xml_declaration=True)


def verify_stage(stage: Path) -> None:
    for rel in REQUIRED_BINARIES:
        p = stage / rel
        if not p.is_file():
            raise RuntimeError(f"Missing required MSIX payload file: {p}")

    for cfg_name in REQUIRED_RUNTIMECONFIGS:
        cfg_path = stage / cfg_name
        if not cfg_path.is_file():
            raise RuntimeError(f"Missing runtimeconfig: {cfg_path}")
        data = json.loads(cfg_path.read_text(encoding="utf-8"))
        ro = data.get("runtimeOptions", {})
        if "includedFrameworks" not in ro:
            raise RuntimeError(
                f"{cfg_name} does not contain 'includedFrameworks' (not published self-contained)"
            )

    zh_index_res = stage / "zh-CN" / "IdeviceIndex.resources.dll"
    zh_gui_res = stage / "zh-CN" / "IdeviceGui.resources.dll"
    zh_cyd_res = stage / "zh-CN" / "CyDownloadRefresh.resources.dll"
    zh_shsh_res = stage / "zh-CN" / "SHSHChecker.resources.dll"
    zh_web_res = stage / "zh-CN" / "IdeviceWeb.resources.dll"
    zh_upd_res = stage / "zh-CN" / "IdeviceUpdater.resources.dll"
    zh_lim_res = stage / "zh-CN" / "lim.resources.dll"
    for sat in (zh_index_res, zh_gui_res, zh_cyd_res, zh_shsh_res, zh_web_res, zh_upd_res, zh_lim_res):
        if not sat.is_file():
            raise RuntimeError(f"Missing Chinese satellite assembly: {sat}")

    manifest_path = stage / "AppxManifest.xml"
    tree = ET.parse(manifest_path)
    root = tree.getroot()
    if "allowElevation" in manifest_path.read_text(encoding="utf-8"):
        raise RuntimeError("AppxManifest.xml must NOT declare allowElevation")

    # Verify visual assets referenced by manifest exist
    for asset in ("StoreLogo.png", "Square44x44Logo.png", "Square150x150Logo.png", "Wide310x150Logo.png"):
        if not (stage / "Assets" / asset).is_file():
            raise RuntimeError(f"Missing MSIX visual asset: Assets/{asset}")

    # Confirm no PDB symbols remain
    pdbs = list(stage.rglob("*.pdb"))
    if pdbs:
        raise RuntimeError(f"Unexpected PDB files remain in stage: {pdbs[:5]}")

    # Smoke-test IdeviceWeb runtime dependencies (ASP.NET Core shared framework)
    web_smoke_data = stage.parent / "_web_selfcheck_tmp"
    if web_smoke_data.exists():
        shutil.rmtree(web_smoke_data, ignore_errors=True)
    web_env = os.environ.copy()
    web_env["IDEVICEWEB_DATA"] = str(web_smoke_data)
    web_env["DOTNET_MULTILEVEL_LOOKUP"] = "0"
    try:
        subprocess.run(
            [
                "dotnet", "exec",
                "--runtimeconfig", str(stage / "IdeviceWeb.runtimeconfig.json"),
                "--depsfile", str(stage / "IdeviceWeb.deps.json"),
                str(stage / "IdeviceWeb.dll"),
                "--allow-test-data-dir",
                "--self-check",
            ],
            cwd=str(stage),
            env=web_env,
            check=True,
            timeout=30,
        )
    finally:
        shutil.rmtree(web_smoke_data, ignore_errors=True)

    file_count = sum(1 for p in stage.rglob("*") if p.is_file())
    total_mb = sum(p.stat().st_size for p in stage.rglob("*") if p.is_file()) / (1024 * 1024)
    print(f"MSIX stage verified: {file_count} files, {total_mb:.2f} MiB ({len(PROJECTS)} EXEs sharing one .NET 10 runtime)")


def main() -> int:
    parser = argparse.ArgumentParser(description="Stage/pack Legacy IPA Manager MSIX (shared self-contained)")
    parser.add_argument("--version", default=read_props_version(), help="Version (default from Directory.Build.props)")
    parser.add_argument("--stage-only", action="store_true", help="Only stage and verify folder; skip makeappx")
    parser.add_argument("--makeappx", default=None, help="Explicit path to makeappx.exe")
    parser.add_argument("--identity-name", default=None, help="Override AppxManifest Identity Name")
    parser.add_argument("--publisher", default=None, help="Override AppxManifest Identity Publisher")
    parser.add_argument("--publisher-display", default=None, help="Override AppxManifest PublisherDisplayName")
    args = parser.parse_args()

    toolkit = TOOLKIT_MAIN if TOOLKIT_MAIN.exists() else (TOOLKIT_LOCAL if TOOLKIT_LOCAL.exists() else TOOLKIT_PUBLIC)
    if not (toolkit / "ideviceinstaller.exe").is_file():
        raise RuntimeError(f"Toolkit not found at {toolkit}")

    if STAGE_DIR.exists():
        shutil.rmtree(STAGE_DIR)
    STAGE_DIR.mkdir(parents=True, exist_ok=True)

    for proj in PROJECTS:
        run([
            "dotnet", "publish", str(proj),
            "-c", "Release",
            "-r", "win-x64",
            "--self-contained", "true",
            "--nologo",
            f"-p:ToolkitDir={toolkit}",
            "-o", str(STAGE_DIR),
        ])

    # Ensure e_sqlite3.dll sits next to EXEs in stage root as well as runtimes/win-x64/native
    native_sqlite = STAGE_DIR / "runtimes" / "win-x64" / "native" / "e_sqlite3.dll"
    if native_sqlite.is_file() and not (STAGE_DIR / "e_sqlite3.dll").is_file():
        shutil.copy2(native_sqlite, STAGE_DIR / "e_sqlite3.dll")

    # Ensure extra aria2 license/source files if present in toolkit
    for extra in ("aria2-LICENSE.txt", "aria2-LICENSE-OpenSSL.txt", "aria2-SOURCE.txt"):
        src = toolkit / extra
        if src.is_file():
            shutil.copy2(src, STAGE_DIR / extra)

    for pdb in STAGE_DIR.rglob("*.pdb"):
        pdb.unlink()

    shutil.copytree(ASSETS_DIR, STAGE_DIR / "Assets", dirs_exist_ok=True)
    render_manifest(
        STAGE_DIR / "AppxManifest.xml",
        args.version,
        args.identity_name,
        args.publisher,
        args.publisher_display,
    )

    verify_stage(STAGE_DIR)

    msix_out = DIST_DIR / f"Legacy-IPA-Manager-v{args.version}-win-x64.msix"
    if args.stage_only:
        print(f"Stage-only complete: {STAGE_DIR}")
        return 0

    makeappx = find_makeappx(args.makeappx)
    if makeappx is None:
        print(
            "makeappx.exe not installed on this machine; staged folder is ready at:\n"
            f"  {STAGE_DIR}\n"
            "Install Windows SDK Build Tools or run:\n"
            f'  makeappx.exe pack /o /d "{STAGE_DIR}" /p "{msix_out}"'
        )
        return 0

    if msix_out.exists():
        msix_out.unlink()
    run([str(makeappx), "pack", "/o", "/d", str(STAGE_DIR), "/p", str(msix_out)])
    size_mb = msix_out.stat().st_size / (1024 * 1024)
    print(f"MSIX created: {msix_out} ({size_mb:.2f} MiB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
