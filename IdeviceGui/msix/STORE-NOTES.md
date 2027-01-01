# Microsoft Store (MSIX) Packaging & Submission Guide (`msstore`)

This document covers building, locally verifying, and submitting the `msstore` branch of **Legacy IPA Manager** to Microsoft Store as a self-contained MSIX (`runFullTrust`).

## 1. Prerequisites

- **Developer Account**: Individual developer account at `https://storedeveloper.microsoft.com` (no registration fee; requires Microsoft account + government ID + selfie verification).
- **No Commercial Certificate Required**: Microsoft Store automatically re-signs your uploaded `.msix` package with the official Microsoft Store certificate upon certification. For local sideload testing only, sign with a self-signed certificate using `signtool.exe`.
- **MSIX Packing Tool (`makeappx.exe`)**: Included in Windows 10/11 SDK (`Windows Kits\10\bin\<ver>\x64\makeappx.exe`) or the `Microsoft.Windows.SDK.BuildTools` NuGet package.

## 2. Building the Shared Self-Contained MSIX Package

Run from the repository root:

```powershell
# Stage shared self-contained output (all EXEs + toolkit + licenses + AppxManifest + Assets)
python probe/package_msix.py

# Replace Identity Name / Publisher with your Partner Center Product Identity values when building for upload:
python probe/package_msix.py `
  --identity-name "<YourStorePackageIdentityName>" `
  --publisher "<YourStorePublisherDN>" `
  --publisher-display "<YourPublisherDisplayName>"
```

If `makeappx.exe` is detected on the machine (Windows Kits 10 SDK, NuGet `Microsoft.Windows.SDK.BuildTools`, or `--makeappx <path>`), the script produces `probe\dist\Legacy-IPA-Manager-v<ver>-win-x64.msix`. Without `makeappx.exe`, it completes and validates the ready-to-pack folder `probe\dist\_stage_msix` and prints the exact `makeappx pack` command.

## 3. Store Compliance Notes (4A + 2A + 3)

- **Self-contained shared runtime (`3`)**: `IdeviceGui.exe`, `IdeviceIndex.exe`, `AfcHelper.exe`, and `IdeviceIconHelper.exe` are published self-contained (`win-x64`) into one flat directory sharing a single `.NET 10` / WPF runtime copy, each with its own `includedFrameworks` `*.runtimeconfig.json`.
- **Package storage (`2A`)**: When packaged (`GetCurrentPackageFamilyName` present), `data/`, `logs/`, `library/`, and `index/` automatically resolve to `%LOCALAPPDATA%\Packages\<PackageFamilyName>\LocalState`, never writing to read-only `WindowsApps`. `ShellFolderOpener` disables `Verb="runas"` inside MSIX (`allowElevation` is NOT requested).
- **Store update policy (`4A`)**: External GitHub release auto-check and download prompts in `IdeviceIndex` are disabled automatically in MSIX Store mode (`Updates for this Microsoft Store edition are managed automatically by Microsoft Store`).
- **Zero built-in IPA repositories**: `IdeviceIndex` ships with no default remote IPA source (`Index.UpdateUrl` defaults to empty). Users supply their own local `.ipa` backups or self-hosted/personal index files.

## 4. Partner Center Submission Checklist

1. **Product Identity**: Under *Product management -> Product Identity*, copy **Package/Identity/Name**, **Package/Identity/Publisher**, and **Package/Properties/PublisherDisplayName**, and pass them to `probe/package_msix.py`.
2. **Restricted Capability Declaration (`runFullTrust`)**:
   - In Partner Center *Submission -> Submission options -> Restricted capabilities*, declare `runFullTrust` with justification:
     > Legacy IPA Manager is a Win32/.NET 10 WPF desktop application packaged via Desktop Bridge (MSIX). It requires `runFullTrust` to invoke bundled `libimobiledevice` CLI helpers (`ideviceinstaller.exe`, `idevice_id.exe`, `ideviceinfo.exe`), `aria2c.exe`, and local Apple Mobile Device Service communication (`usbmuxd`) for managing user-selected local `.ipa` backups.
3. **Notes for Certification (Policy 10.3 & External iTunes Dependency)**:
   - Include clear instructions in **Notes for certification**:
     > 1. Physical iOS hardware is NOT required to verify app launch, UI, or offline library browsing. Without a connected iOS device, testers can click "Add Scan Root..." in the main window to scan any folder containing `.ipa` archives, browse metadata/filters/groups, open Settings (appearance/localization/columns), and open "IPA Index" (`IdeviceIndex.exe`) to import or inspect an offline SQLite/JSONL index.
     > 2. Installing/uninstalling packages on physical iOS 4-10 devices requires Apple Mobile Device Service (included with iTunes for Windows, installed separately by the user). The app never downloads or installs external system drivers/run-times silently.
     > 3. This utility is strictly for managing legitimate personal `.ipa` backups, self-developed test builds, and legacy device maintenance. No copyright-protected software or external piracy links are bundled or linked.
