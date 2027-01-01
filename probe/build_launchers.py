#!/usr/bin/env python3
"""Build the 6 lightweight native Win32 launcher EXEs for portable <root>\\bin\\ layout.

Supports both MSVC (cl.exe + rc.exe, e.g. GitHub Actions windows-latest)
and MinGW-w64 (gcc.exe + windres.exe, on PATH or via --gcc/--windres / MINGW_BIN).
The compiled EXEs link only against Windows system DLLs (kernel32/user32).
"""
from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import tempfile
from dataclasses import dataclass
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
LAUNCHER_SRC = ROOT / "IdeviceGui" / "launcher" / "launcher.c"


@dataclass(frozen=True)
class LauncherSpec:
    output_name: str
    target_exe: str
    title: str
    icon_rel: str
    description: str


LAUNCHERS: list[LauncherSpec] = [
    LauncherSpec(
        output_name="Legacy IPA Manager.exe",
        target_exe="IdeviceGui.exe",
        title="Legacy IPA Manager",
        icon_rel="IdeviceGui/prototype/IdeviceGui/app.ico",
        description="Legacy IPA Manager Launcher",
    ),
    LauncherSpec(
        output_name="IPA Browser.exe",
        target_exe="IdeviceIndex.exe",
        title="IPA Browser",
        icon_rel="IdeviceGui/prototype/IdeviceIndex/app.ico",
        description="IPA Browser Launcher",
    ),
    LauncherSpec(
        output_name="CyDownload.exe",
        target_exe="CyDownloadRefresh.exe",
        title="CyDownload",
        icon_rel="IdeviceGui/prototype/CyDownloadRefresh/app.ico",
        description="CyDownload Launcher",
    ),
    LauncherSpec(
        output_name="SHSH Checker.exe",
        target_exe="SHSHChecker.exe",
        title="SHSH Checker",
        icon_rel="IdeviceGui/prototype/SHSHCheckerWin/app.ico",
        description="SHSH Checker Launcher",
    ),
    LauncherSpec(
        output_name="LAN Service.exe",
        target_exe="IdeviceWeb.exe",
        title="LAN Service",
        icon_rel="IdeviceGui/prototype/IdeviceWeb/app.ico",
        description="LAN Service Launcher",
    ),
    LauncherSpec(
        output_name="Update Checker.exe",
        target_exe="IdeviceUpdater.exe",
        title="Update Checker",
        icon_rel="IdeviceGui/prototype/IdeviceUpdater/app.ico",
        description="Update Checker Launcher",
    ),
]


def render_rc(spec: LauncherSpec, icon_path: Path) -> str:
    rc_icon = str(icon_path.resolve()).replace("\\", "\\\\")
    return f"""#include <winver.h>
1 ICON "{rc_icon}"
VS_VERSION_INFO VERSIONINFO
 FILEFLAGSMASK 0x3fL
 FILEFLAGS 0x0L
 FILEOS VOS_NT_WINDOWS32
 FILETYPE VFT_APP
 FILESUBTYPE 0x0L
BEGIN
    BLOCK "StringFileInfo"
    BEGIN
        BLOCK "040904B0"
        BEGIN
            VALUE "CompanyName", "Legacy IPA Manager"
            VALUE "FileDescription", "{spec.description}"
            VALUE "InternalName", "{spec.output_name}"
            VALUE "OriginalFilename", "{spec.output_name}"
            VALUE "ProductName", "{spec.title}"
        END
    END
    BLOCK "VarFileInfo"
    BEGIN
        VALUE "Translation", 0x0409, 1200
    END
END
"""


def find_toolchain(gcc_override: str | None = None, windres_override: str | None = None) -> tuple[str, str, str]:
    if gcc_override or windres_override:
        if not (gcc_override and windres_override):
            raise RuntimeError("Both --gcc and --windres (or MINGW_GCC and MINGW_WINDRES) must be specified together.")
        if not Path(gcc_override).is_file() or not Path(windres_override).is_file():
            raise RuntimeError(f"Configured MinGW tools not found: gcc={gcc_override}, windres={windres_override}")
        return ("mingw", gcc_override, windres_override)

    cl = shutil.which("cl")
    rc = shutil.which("rc")
    if cl and rc:
        return ("msvc", cl, rc)

    gcc = shutil.which("gcc") or shutil.which("x86_64-w64-mingw32-gcc")
    windres = shutil.which("windres") or shutil.which("x86_64-w64-mingw32-windres")
    if gcc and windres:
        return ("mingw", gcc, windres)

    env_gcc = os.environ.get("MINGW_GCC")
    env_windres = os.environ.get("MINGW_WINDRES")
    if env_gcc and env_windres and Path(env_gcc).is_file() and Path(env_windres).is_file():
        return ("mingw", env_gcc, env_windres)

    mingw_bin = os.environ.get("MINGW_BIN")
    if mingw_bin:
        bin_dir = Path(mingw_bin)
        cand_gcc = bin_dir / "gcc.exe"
        cand_windres = bin_dir / "windres.exe"
        if cand_gcc.is_file() and cand_windres.is_file():
            return ("mingw", str(cand_gcc), str(cand_windres))

    raise RuntimeError(
        "No native Windows C compiler found. Install Visual Studio Build Tools (cl.exe + rc.exe) "
        "or MinGW-w64 (gcc.exe + windres.exe) on PATH, or pass --gcc/--windres (or set MINGW_BIN / MINGW_GCC+MINGW_WINDRES)."
    )


def write_sha256sums(out_dir: Path) -> None:
    import hashlib

    lines: list[str] = []
    for spec in sorted(LAUNCHERS, key=lambda s: s.output_name.lower()):
        exe_path = out_dir / spec.output_name
        if not exe_path.is_file():
            raise FileNotFoundError(f"Missing launcher for checksum: {exe_path}")
        digest = hashlib.sha256(exe_path.read_bytes()).hexdigest().lower()
        lines.append(f"{digest}  {spec.output_name}")
    (out_dir / "SHA256SUMS.txt").write_text("\n".join(lines) + "\n", encoding="utf-8")


def build_all(
    out_dir: Path,
    repo_root: Path,
    gcc_override: str | None = None,
    windres_override: str | None = None,
    write_sums: bool = False,
) -> None:
    if not LAUNCHER_SRC.exists():
        raise FileNotFoundError(f"Missing launcher source: {LAUNCHER_SRC}")

    kind, cc, rc_tool = find_toolchain(gcc_override, windres_override)
    out_dir.mkdir(parents=True, exist_ok=True)
    print(f"Building {len(LAUNCHERS)} native launchers with {kind} ({cc})")

    env = os.environ.copy()
    if kind == "mingw":
        cc_dir = str(Path(cc).parent)
        env["PATH"] = cc_dir + os.pathsep + env.get("PATH", "")

    with tempfile.TemporaryDirectory(prefix="idg-launchers-", dir=str(ROOT / "probe")) as tmp:
        tmp_path = Path(tmp)
        for spec in LAUNCHERS:
            icon_path = repo_root / spec.icon_rel
            if not icon_path.exists():
                raise FileNotFoundError(f"Missing icon for {spec.output_name}: {icon_path}")

            stem = spec.target_exe.removesuffix(".exe")
            rc_file = tmp_path / f"{stem}.rc"
            rc_file.write_text(render_rc(spec, icon_path), encoding="utf-8")
            out_exe = out_dir / spec.output_name

            if kind == "msvc":
                res_file = tmp_path / f"{stem}.res"
                obj_file = tmp_path / f"{stem}.obj"
                subprocess.run([rc_tool, "/nologo", f"/fo{res_file}", str(rc_file)], check=True, env=env)
                subprocess.run(
                    [
                        cc, "/nologo", "/O2", "/W3", "/MT", "/utf-8",
                        f'/DTARGET_EXE=L"{spec.target_exe}"',
                        f'/DLAUNCHER_TITLE=L"{spec.title}"',
                        f"/Fo{obj_file}",
                        f"/Fe{out_exe}",
                        str(LAUNCHER_SRC),
                        str(res_file),
                        "/link", "/SUBSYSTEM:WINDOWS", "kernel32.lib", "user32.lib",
                    ],
                    check=True,
                    env=env,
                )
            else:
                res_obj = tmp_path / f"{stem}.res.o"
                subprocess.run([rc_tool, "-i", str(rc_file), "-O", "coff", "-o", str(res_obj)], check=True, env=env)
                subprocess.run(
                    [
                        cc, "-O2", "-Wall", "-Wextra", "-municode", "-mwindows", "-s", "-static",
                        f'-DTARGET_EXE=L"{spec.target_exe}"',
                        f'-DLAUNCHER_TITLE=L"{spec.title}"',
                        str(LAUNCHER_SRC),
                        str(res_obj),
                        "-o", str(out_exe),
                        "-lkernel32", "-luser32",
                    ],
                    check=True,
                    env=env,
                )
            print(f"  -> {out_exe.name} ({out_exe.stat().st_size} bytes)")
    if write_sums:
        write_sha256sums(out_dir)
        print(f"  -> SHA256SUMS.txt ({len(LAUNCHERS)} entries)")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True, help="Output directory for the 6 launcher EXEs")
    parser.add_argument("--repo-root", default=str(ROOT), help="Repo root containing app.ico files")
    parser.add_argument("--gcc", default=None, help="Explicit path to MinGW-w64 gcc.exe")
    parser.add_argument("--windres", default=None, help="Explicit path to MinGW-w64 windres.exe")
    parser.add_argument("--write-sums", action="store_true", help="Refresh SHA256SUMS.txt in output directory")
    args = parser.parse_args()
    build_all(
        Path(args.out).resolve(),
        Path(args.repo_root).resolve(),
        gcc_override=args.gcc,
        windres_override=args.windres,
        write_sums=args.write_sums,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
