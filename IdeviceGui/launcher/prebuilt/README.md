# Prebuilt Root Launchers

These 6 lightweight native Win32 GUI launcher EXEs live at the root of portable release packages and forward execution directly to `bin\<internal>.exe`.

| Root launcher | Internal target |
|---|---|
| `Legacy IPA Manager.exe` | `bin\IdeviceGui.exe` |
| `IPA Browser.exe` | `bin\IdeviceIndex.exe` |
| `CyDownload.exe` | `bin\CyDownloadRefresh.exe` |
| `SHSH Checker.exe` | `bin\SHSHChecker.exe` |
| `LAN Service.exe` | `bin\IdeviceWeb.exe` |
| `Update Checker.exe` | `bin\IdeviceUpdater.exe` |

- Source: [`../launcher.c`](../launcher.c)
- System DLL dependencies only: `kernel32.dll`, `user32.dll`
- Versionless by design: Windows fixed version fields (`FILEVERSION`/`PRODUCTVERSION`) are intentionally omitted so launchers never change across releases; release packaging (`probe/release_package.py` and GitHub Actions) verifies `SHA256SUMS.txt` and copies these files directly with **no C compiler required**.
- Only regenerate if `../launcher.c` or an app icon changes:
  ```powershell
  python probe/build_launchers.py --out IdeviceGui/launcher/prebuilt --repo-root . --gcc <path-to-gcc> --windres <path-to-windres> --write-sums
  ```
