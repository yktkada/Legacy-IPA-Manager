# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="76" alt="Legacy IPA Manager icon" />
  <img src="assets/index-icon.png" width="76" alt="IPA Browser icon" />
  <img src="assets/cydownload-icon.png" width="76" alt="CyDownload icon" />
  <img src="assets/shsh-icon.png" width="76" alt="SHSH Checker icon" />
</p>

**Offline IPA Library Manager & Companion Utilities for Legacy iOS Devices**

[简体中文](README.md) | **English** · **v1.4.0** · **[Download Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases)** · **[CyDownload Web](https://yktkada.github.io/Legacy-IPA-Manager/)** · [Quick Start](QUICK-START.md) · [快速上手](快速上手.md) · [User Guide](USER-GUIDE.md) · [使用指南](使用指南.md) · [IdeviceIndex README](IdeviceGui/prototype/IdeviceIndex/README.md) · [Changelog](CHANGELOG.md) · [Fork & Maintainer Guide](CONTRIBUTING.md) · [Architecture](ARCHITECTURE.md) · [Security](SECURITY.md) · [Release Notes](RELEASE_NOTES.md)

> A C# / WPF (.NET 10) Windows desktop tool for organizing local `.ipa` libraries and installing apps onto jailbroken legacy iOS devices over USB. Unofficial third-party tool; not affiliated with Apple Inc.
>
> Disclaimer: `SHSHChecker` calls unofficial/private third-party i4 (Aisi) endpoints; this project is not affiliated with i4. Those endpoints may change or stop working at any time—please use them only for devices you own.
>
> Trademark notice: "Cydia" is a registered trademark of SaurikIT, LLC. This project is not affiliated with SaurikIT, LLC.

| Fluent Dark | Fluent Light |
|---|---|
| ![Legacy IPA Manager Fluent Dark](assets/screenshots/main-en-dark.png) | ![Legacy IPA Manager Fluent Light](assets/screenshots/main-en-light.png) |

---

## Download & Requirements

- Download a `.zip` archive from [Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases) (**framework-dependent** requires .NET 10 Desktop Runtime; **self-contained** bundles the runtime).
- Extract to a writable folder and run `Legacy IPA Manager.exe` (actual binaries live in `bin\`). Databases, icon cache, and logs stay inside the program directory.
- Requires **Apple iTunes** (for Apple Mobile Device Service; no Apple ID sign-in needed) and a **jailbroken device with AppSync Unified**. Allow the unsigned executable manually if Windows SmartScreen prompts on first launch.

---

## Components Overview

Each app runs as an independent process sharing the same program directory. To update, download the new archive and extract it over the existing folder:

| Component | Description | Network |
|---|---|---|
| <img src="assets/manager-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`Legacy IPA Manager.exe`** | Main app (`bin\IdeviceGui.exe`): local library scanning, compatibility/screen filtering, app install/uninstall, backup/restore, and read-only device file browser | No |
| <img src="assets/index-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`IPA Browser.exe`** | Offline IPA index browser (300k+ rows) with bundled `aria2c` downloading (`bin\IdeviceIndex.exe`) | Yes |
| <img src="assets/cydownload-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`CyDownload.exe`** | Cydia APT repo sync, Debian dependency closure solver, `.deb` pool, device packages tab, and `sshdeb.tar` generation (`bin\CyDownloadRefresh.exe`); static browser edition at [CyDownload Web](https://yktkada.github.io/Legacy-IPA-Manager/) | Yes |
| <img src="assets/shsh-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`SHSH Checker.exe`** | SHSH blob lookup and download via i4 + Cydia (`bin\SHSHChecker.exe`) | Yes |
| <img src="assets/manager-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`LAN Service.exe`** | Read-only LAN Web server, `itms-services://` OTA install, `/repo`, and `/remote` (`bin\IdeviceWeb.exe`) | LAN only |
| <img src="assets/manager-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`Update Checker.exe`** | On-demand GitHub Releases update checker (`bin\IdeviceUpdater.exe`) | Yes |
| **`bin\lim.exe`** | Unified CLI and interactive `shell` (devices/apps/library/packages/index/backups/SHSH, `--json`, bilingual) | Per command |

| IPA Browser Fluent Dark | IPA Browser Fluent Light |
|---|---|
| ![IPA Browser Fluent Dark](assets/screenshots/index-en-dark.png) | ![IPA Browser Fluent Light](assets/screenshots/index-en-light.png) |

| CyDownload Fluent Dark | CyDownload Fluent Light |
|---|---|
| ![CyDownload Fluent Dark](assets/screenshots/cydownload-en-dark.png) | ![CyDownload Fluent Light](assets/screenshots/cydownload-en-light.png) |

---

## Key Features

- **Offline library & large-list performance**: Incremental scanning for `Info.plist`, unpacked size, Mach-O architectures (`armv6`–`arm64`), and FairPlay/encryption status; tuned for 100k+ row libraries.
- **Compatibility & screen-adaptation filtering**: Analyzes launch images, storyboards, and icon dimensions to separate "installable" from "fits device screen", with `BundleId` grouping (adjacent / collapsed / off) and alphabet jump bar.
- **Per-device concurrent install queues**: Independent pump per device; cleans `/PublicStaging` and checks free space via `AfcHelper.exe` before installs, verifies install/uninstall via `ideviceinstaller list --xml` readback, and handles disconnect recovery.
- **Backup, device files & SSH tools**: App data backup/restore, IPA extraction, read-only AFC / AFC2 / `house_arrest` file browser & export, one-click SSH terminal, and device environment checks (AFC2 / OpenSSH / AppSync).
- **Bilingual, Fluent themes & portable isolation**: English / Simplified Chinese UI, real-time light/dark Fluent themes (with Win11 Mica); portable state stays strictly inside the app directory (MSIX builds isolate to `LocalState`).

---

## Supported Scope & Build

| Item | Details |
|---|---|
| **OS** | 64-bit Windows compatible with .NET 10 Desktop Runtime |
| **Runtime & Build** | .NET 10 Desktop Runtime / .NET 10 SDK + Apple iTunes (Apple Mobile Device Service) |
| **Packaging** | Reuses prebuilt root launcher stubs from `IdeviceGui\launcher\prebuilt\` (no C compiler needed unless editing `launcher.c` or icons) |
| **Tested Devices** | iOS 3.1.3+ (including iPad); on `iPhone 4 / iOS 4.0`, `idevicediagnostics restart` returns `ERROR: Failed to restart device.` (remote restart unsupported on that OS) |

```powershell
# Release build (or open LegacyIpaManager.slnx in Visual Studio / Rider)
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# Fast unit tests
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# WPF UI smoke tests
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui
```

---

## License & Notices

- First-party GUI source and assets (`1.1.0+`) are licensed under **PolyForm Noncommercial License 1.0.0** (see [LICENSE](LICENSE)). Earlier releases (`v1.0.0` / `v1.0.1`) remain **GPL-3.0-only**.
- Bundled `aria2c.exe` (1.37.0) is **GPL-2.0**; notices for `ideviceinstaller` and other third-party components are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
