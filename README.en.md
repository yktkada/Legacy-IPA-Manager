# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="92" alt="Legacy IPA Manager icon" />
  <img src="assets/index-icon.png" width="92" alt="IdeviceIndex icon" />
</p>

**Offline IPA Library, Compatibility Filter & Multi-Device Installer for Legacy iOS Devices**

[简体中文](README.md) | **English** · **v1.3.0** · **[Download Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases)** · **[CyDownload Web](https://yktkada.github.io/Legacy-IPA-Manager/)**

**Documentation:** [User Guide](USER-GUIDE.md) · [使用指南](使用指南.md) · [IdeviceIndex README](IdeviceGui/prototype/IdeviceIndex/README.md) · [Changelog](CHANGELOG.md) · [Release Notes](RELEASE_NOTES.md)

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

- Download a `.tar.zst` archive from [Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases) (**framework-dependent** requires .NET 10 Desktop Runtime; **self-contained** bundles the runtime).
- Extract to a writable folder and run `IdeviceGui.exe`. Databases, icon cache, and logs stay inside the program directory (no `%APPDATA%` or `%TEMP%` writes).
- Requires **Apple iTunes** (for Apple Mobile Device Service; no Apple ID sign-in needed) and a **jailbroken device with AppSync Unified**. Allow the unsigned executable manually if Windows SmartScreen prompts on first launch.

---

## Components Overview

Each tool runs as an independent process sharing Fluent/Legacy live themes, bilingual `en`/`zh-CN` UI, and portable storage. `IdeviceGui.exe` makes no network calls; online features live in the companion tools:

| Component | Summary | Network |
|---|---|---|
| **`IdeviceGui.exe`** | Main app: local IPA library scan, offline compatibility/screen-fit filter, independent per-device install & uninstall queues | No |
| **`IdeviceIndex.exe`** | Offline IPA catalog browser (300k+ rows), verified `aria2c` downloader, and automatic import into `IdeviceGui` | Yes (HTTPS enforced for index updates) |
| **`CyDownloadRefresh.exe`** | Cydia APT repo sync, Debian dependency closure solver, content-addressed `.deb` pool, and `AutoInstall` export; also available online as static [CyDownload Web](https://yktkada.github.io/Legacy-IPA-Manager/) | Yes |
| **`SHSHChecker.exe`** | i4 + Cydia SHSH blob lookup, batch download, and headless `--pipe` JSON output | Yes |
| **`IdeviceWeb.exe`** | LAN Web server: read-only library browse, `itms-services://` OTA install, local `/repo`, and `/remote` download trigger | Private LAN only |
| **`IdeviceUpdater.exe`** | Standalone update checker & settings window (auto-exits when idle; disabled in Microsoft Store MSIX builds) | Yes (HTTPS) |

| IdeviceIndex Fluent Dark | IdeviceIndex Fluent Light |
|---|---|
| ![IdeviceIndex Fluent Dark](assets/screenshots/index-en-dark.png) | ![IdeviceIndex Fluent Light](assets/screenshots/index-en-light.png) |

---

## Key Features

- **Offline Library & Large-List Performance**: Incremental scan parsing `Info.plist`, uncompressed sizes, Mach-O architectures (`armv6`–`arm64`), and package origin; stores decoded icons in single-file SQLite `data\icons.db`; supports 100k-row libraries with fast first-screen rendering, seamless background loading, and smooth virtualized scrolling.
- **Offline Compatibility & Screen-Fit Filter**: Infers supported screen tiers from launch images, storyboards, and icons to separate **Installable** vs. **Adapted for Device**, with 3-state same-`BundleId` grouping (`Adjacent` / `Collapsed` / `Off`), Pinyin jump bar, and multi-condition filters.
- **Independent Multi-Device Queues**: Per-device queues install concurrently; `AfcHelper.exe` purges `/PublicStaging` and checks free space before transfer; installs/uninstalls verify via exit code plus `ideviceinstaller list --xml` readback with automatic reconnect resume.
- **Bilingual, Dual-Theme & Portable**: Built-in English / Simplified Chinese, Fluent (with Win11 Mica) and Classic Legacy live themes, and strict program-directory isolation (MSIX builds isolate to Store `LocalState`).

---

## Supported Scope & Build

| Item | Details |
|---|---|
| **OS** | Windows 10 / 11 (x64) |
| **Runtime / SDK** | .NET 10 Desktop Runtime (run) / .NET 10 SDK (build) + Apple iTunes (Apple Mobile Device Service) |
| **Tested Devices** | iPhone 4 (iOS 4.1), iPad 2 (iOS 6.1.3), iPhone 4S (iOS 7.1.1), iPhone 5 (iOS 8.1.2), iPod touch 5 (iOS 8.4.1) |
| **iOS Scope** | **iOS 4 / 6 / 7 / 8 + iPad** hardware-verified; **iOS 9 / 10 target-supported, untested** |

```powershell
# Release build (bundles main app, companion tools, and toolkit/; no MSYS2 needed)
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# Fast unit test gate (excludes Integration & WPF UI window tests)
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# WPF UI smoke test gate (requires desktop session)
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui
```

---

## License & Notices

- Main application & companions (`1.1.0+`): **PolyForm Noncommercial License 1.0.0** ([LICENSE](LICENSE), [COPYRIGHT](COPYRIGHT)). `v1.0.0` / `v1.0.1` remain `GPL-3.0-only`.
- Bundled `aria2c.exe` (1.37.0): **GPL-2.0** (`toolkit/aria2-LICENSE.txt`). `libimobiledevice` / `ideviceinstaller` and other third-party notices: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `toolkit/LICENSES/`.
- Custom application icons were created by the project owner with Gemini and ChatGPT.
