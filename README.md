# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="96" alt="Legacy IPA Manager icon" />
  <img src="assets/index-icon.png" width="96" alt="IdeviceIndex icon" />
</p>

**IPA Library, Compatibility Analyzer & Multi-Device Installer for Legacy iOS Devices**

[English](README.md) | [简体中文](README.zh-CN.md)

**Documentation:** [User Guide](USER-GUIDE.md) · [使用指南](使用指南.md) · [IdeviceIndex Component README](IdeviceGui/prototype/IdeviceIndex/README.md) · [Changelog](CHANGELOG.md) · [Release Notes](RELEASE_NOTES.md)

> A C# / WPF (.NET 10) Windows desktop tool built for managing large local `.ipa` collections and installing apps onto jailbroken legacy iOS devices (with AppSync Unified) over USB.
>
> Unofficial third-party tool. Not affiliated with Apple Inc.

| Fluent Dark | Fluent Light |
|---|---|
| ![Legacy IPA Manager Fluent Dark](assets/screenshots/main-en-dark.png) | ![Legacy IPA Manager Fluent Light](assets/screenshots/main-en-light.png) |

---

## Core Strengths

### 1. Intelligent Multi-Device Installation Queues
- **True Per-Device Concurrency**: Each connected device runs an independent serial pump with zero cross-device locking — verified installing on 4 devices simultaneously.
- **Instant Enqueue & Smart Scheduling**: Tasks enqueue instantaneously and sort automatically by **Uninstalls first -> largest `PeakBytes` (`compressed + uncompressed`) descending -> FIFO**.
- **Pre-Flight Staging & Space Protection**: Uses an isolated `AfcHelper.exe` process to purge `/PublicStaging` and measure real free storage before upload; suspends safely on low space instead of failing mid-install.
- **Strict 3-Part Verification**: Combines CLI exit code, `stderr` scan, and up to 3 `ideviceinstaller list --xml` readbacks to prevent false successes (including iOS 6/7 exit-code-0 uninstall quirks).
- **Disconnect Auto-Resume & Safe Cancel**: Automatically pauses on USB disconnect and resumes after a configurable stability window; cancelling during transfer kills the process tree, while cancelling after installation begins waits for completion and automatically uninstalls cleanly.

### 2. High-Scale Library (100,000+ IPAs) & Deep Offline Parsing
- **Incremental Reconciliation & Single-File Icon Store**: SQLite (`WAL`) + NTFS `FileId` / size / mtime tracking; deep-parses `Info.plist`, ZIP uncompressed breakdown, Mach-O architectures (`armv6`-`arm64`), package origin (`SC_Info` Original / `embedded.mobileprovision` Re-signed / Decrypted), and stores CgBI-restored PNG icons in single-file SQLite `data\icons.db` (paired with a byte-bounded LRU memory cache and automatic off-viewport release).
- **Two-Stage Startup & Fast Navigation**: Libraries over 500 rows render an immediate 200-row first screen while pre-building the full list off-UI and taking over via 3 ms time-sliced batches without `Reset` stalls; includes adaptive search debounce, same-`BundleId` 3-state grouping (`Adjacent` default / `Collapsed` / `Off`), **0-9 / A-Z / #** quick jump bar (with Chinese Pinyin initials), `Shift + Mouse Wheel` horizontal scrolling, user custom groups (`data\groups.json`), per-device scroll memory, and automatic missing-file detection/dimming.

### 3. Hardware-Accurate Compatibility & Rule Filtering
- **100% Offline Screen-Tier Analysis**: Extracts highest supported screen tier (`OG 3.5"`, `3.5"`, `4"`, `4.7"`, `iPad Retina`) directly from internal IPA launch images, storyboards, and icon dimensions.
- **3-State Compatibility & Multi-Group Filter**: Instant switching between **Off / Installable / Adapted** for the active device (`HardwareModel` primary + `ProductType` fallback), plus composable AND/OR advanced filters by version, size, architecture, state, and origin.
- **Live Installed Matching**: Highlights exact-version matches in green (`✓`) inside the locked checkmark column (and alternate versions in white `✓` when same-`BundleId` grouping is set to `Off`) directly in the library grid.

### 4. Keyboard-First Desktop UX & Portable Isolation
- **Single-Key Menu & Global Shortcuts**: Left-gutter shortcut badges in context menus (`<Letter>` while open, or `Ctrl + Alt + <Letter>` directly on the grid: `C` copy submenu, `E` reveal in Explorer, `I` force install, `G/W/M/X` groups, `H/D` missing files, `Ctrl + L` toggle log).
- **Bilingual UI (`Strings.resx`) & Dual Themes**: Seamless English and Simplified Chinese interface switching (`Settings -> Appearance`), Fluent (default, with Win11 Mica) & Classic Legacy visual styles, 3-state same-`BundleId` display (`Adjacent` default / `Collapsed` / `Off`), plus live shutdown step progress in the window title bar.
- **Zero User-Directory Footprint**: Stores databases, caches, and logs strictly inside the program directory (`data`, `cydownload`, `web`, `index`, `logs`) without touching `%APPDATA%` or `%TEMP%` (Microsoft Store packaged builds use isolated Store `LocalState`).

---

## Companion Suite

All standalone companion apps share `IdeviceShared.Core` / `IdeviceShared.Wpf`, Fluent/Classic live themes, bilingual resources (`en` / `zh-CN`), and portable isolation, and can be launched straight from `IdeviceGui`:

- **`IdeviceIndex.exe` (Offline IPA Index & Downloader)**: Browse 300,000+ indexed entries with BundleId grouping, 93-version iOS comparison filters, and instant search; enforces HTTPS + `.db.sha256` verification by default for remote index updates, isolates `aria2c` RPC secrets into a config file, verifies `aria2c.exe` by SHA-256 on startup, and imports completed downloads into `IdeviceGui` over a local named pipe ([IdeviceIndex README](IdeviceGui/prototype/IdeviceIndex/README.md)).
- **`CyDownloadRefresh.exe` (Offline Cydia Repo & `.deb` Manager)**: Browse Cydia APT sources, resolve Debian dependency closures, download `.deb` packages into a content-addressed pool, archive entire repos in batch, organize user groups, and export `AutoInstall` directories in topological order.
- **`SHSHChecker.exe` (SHSH Blob Lookup Companion)**: Queries saved SHSH blobs using Cydia TSS and i4 APIs (auto-prefilled from the selected connected device's model, architecture, and ECID), and also exposes a headless `--pipe` single-line JSON mode.
- **`IdeviceWeb.exe` (LAN Web & OTA Companion)**: Serves read-only library browsing and `itms-services://` OTA installs (`/library`, `/ota/request` with explicit HTTP plaintext banner and optional read PIN), a local Cydia APT `/repo` mirror, and a PIN + CSRF-protected `/remote` download trigger wired to `IdeviceIndex`, with opt-in per-directory LAN firewall rules and window-close cleanup.
- **`IdeviceUpdater.exe` (Standalone Update Checker)**: On-demand GitHub Releases update checker and preferences companion for portable/non-Store builds (exits automatically when idle; disabled automatically in Microsoft Store MSIX builds).

| IdeviceIndex Fluent Dark | IdeviceIndex Fluent Light |
|---|---|
| ![IdeviceIndex Fluent Dark](assets/screenshots/index-en-dark.png) | ![IdeviceIndex Fluent Light](assets/screenshots/index-en-light.png) |

---

## Supported Scope & Requirements

| Item | Details |
|---|---|
| **OS** | Windows 10 / 11 (x64) |
| **Runtime** | .NET 10 Desktop Runtime (users) / .NET 10 SDK (build) + Apple iTunes (for Apple Mobile Device Service; no Apple ID sign-in required) |
| **Tested Devices** | iPhone 4 (iOS 4.1), iPad 2 (iOS 6.1.3), iPhone 4S (iOS 7.1.1), iPhone 5 (iOS 8.1.2), iPod touch 5 (iOS 8.4.1) |
| **iOS Scope** | **iOS 4 / 6 / 7 / 8 + iPad** hardware-verified; **iOS 9 / 10 untested** |

---

## Build & Verify

```powershell
# Release build (bundles AfcHelper, IdeviceIconHelper, IdeviceIndex, CyDownloadRefresh, SHSHChecker, IdeviceWeb, IdeviceUpdater, and toolkit/)
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release

# Fast unit test gate (excludes Integration & interactive WPF UI smoke tests)
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# WPF UI smoke test gate (requires desktop session)
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release -- --filter-trait Category=Ui
```

`IdeviceGui.csproj` automatically falls back to `toolkit\` when present (and accepts `-p:ToolkitDir=...`), so builds require no external MSYS2 setup. Third-party toolchain source snapshots are under `third_party/` (see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).

---

## License & Assets

- Main application (`1.1.0+`): **PolyForm Noncommercial License 1.0.0** ([LICENSE](LICENSE), [COPYRIGHT](COPYRIGHT)). Prior versions (`v1.0.0` / `v1.0.1`) remain `GPL-3.0-only`.
- Bundled `aria2c.exe` (1.37.0): **GPL-2.0** (`toolkit/aria2-LICENSE.txt`, `toolkit/aria2-SOURCE.txt`).
- Bundled `libimobiledevice` / `ideviceinstaller` components: see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `toolkit/LICENSES/`.
- Custom application icons (`assets/` & `app.ico`) were created by the project owner with Gemini and ChatGPT.
