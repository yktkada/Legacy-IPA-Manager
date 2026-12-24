# Legacy IPA Manager · User Guide

<p><img src="assets/manager-icon.png" width="88" alt="Legacy IPA Manager icon" /></p>

> IPA library manager, offline compatibility analyzer, and independent multi-device installer for legacy iOS devices on Windows (bundled with four companion tools: `IdeviceIndex.exe`, `CyDownloadRefresh.exe`, `SHSHChecker.exe`, and `IdeviceWeb.exe`). Browser-based Cydia dependency solver: **[CyDownload Web](https://yktkada.github.io/Legacy-IPA-Manager/)**.

**Quick Jump**: [Quick Start](#quick-start) · [UI Tour](#ui-tour) · [Common UI Questions (Blue Bar / Checkmark / Shift+Wheel)](#faq-ui) · [Mouse & Shortcuts](#shortcuts) · [Workflow & Rules](#rules) · [Behavior & Warnings](#warnings) · [Settings Reference](#settings) · [Five Tools](#companion-suite) · [Data & Limits](#data-and-limits) · [Under the Hood](#under-the-hood)

---

<a id="quick-start"></a>
## 1. Requirements & Quick Start

### 1.1 Supported Scope & Environment

| Item | Requirement / Verified Scope |
|---|---|
| OS & Runtime | Windows 10 / 11 (64-bit) + **.NET 10 Desktop Runtime** (distributed as framework-dependent and self-contained `.tar.zst` bundles, with Microsoft Store MSIX packaging support) |
| iTunes | **Required** (provides Apple Mobile Device Service); **no Apple ID sign-in needed** |
| Devices | Jailbroken devices with **AppSync Unified**; hardware-verified on **iOS 4 / 6 / 7 / 8 & iPad** (including iPhone 4 / 4S / 5, iPad 2, iPod touch 5; iOS 9 / 10 target-supported, untested) |
| Permissions | Portable builds require a writable program folder (all state stays in `<program dir>\data`, `cydownload`, `web`, `index`, `library`, and `logs`, not `%APPDATA%` or `%TEMP%`); Store MSIX builds isolate writable state inside `LocalState` |

### 1.2 Four Steps to Your First Install

> Download a `.tar.zst` bundle from [Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases) and extract it to a writable folder (Windows 11 extracts `.tar.zst` natively; on Windows 10, use NanaZip, 7-Zip ZS, or `tar -xf`), then run `IdeviceGui.exe`. Windows SmartScreen may block the unsigned executable on first launch; allow it manually. The steps below begin after launch.

1. **Add or Download IPAs**: Place `.ipa` files into `<writable root>\library`, click **`+`** on the top bar to add folders, or open **`IPA Index…`** (`IdeviceIndex`) to download packages (downloads placed inside a scan root import automatically).
2. **Connect via USB**: Plug in your device and trust the computer, then select its tab across the device strip (click the **Refresh** icon on the far left if newly plugged in).
3. **Filter for Your Device**: Pick **`Installable`** or **`Adapted for Device`** in the compatibility dropdown, or narrow results with `Search...`, `Filter Options...`, and the **`0–9 / A–Z / #`** quick jump bar.
4. **Double-Click to Install**: **Double-click** any IPA row to add it to the right-hand device queue—installation runs automatically and marks the far-left `✓` cell **green** on completion. Multiple devices install concurrently with independent queues.

---

<a id="ui-tour"></a>
## 2. UI Tour

![Legacy IPA Manager Main Window (Fluent Light)](assets/screenshots/main-en-light.png)

> The main window is organized into four areas:
> 1. **Top Bar & Device Tab Strip**: `[+ | Scan Changes]` manages scan folders and reconciles changes; next to it are the four companion launchers—**`IPA Index…`**, **`Cydia Deb…`**, **`SHSH Checker…`**, and **`LAN Web…`**—followed by **`Settings`** (`Cydia Deb…` pre-selects the active device's iOS & arch; `SHSH Checker…` passes ECID over stdin and runs a lookup; `LAN Web…` passes your active DB paths); device telemetry sits on the right (`▾` shows battery telemetry and copies ECID / UDID / Serial). Device tabs fill proportionally with active queue progress.
> 2. **Shared Toolbar & Quick Jump Bar**: Switch between **`Library | This Device`** (local IPAs vs. uninstalling installed user apps); includes multi-select, custom groups, compatibility filter, `Filter Options...`, **`BundleId` grouping (default `Adjacent`)**, `Search...` (`▾` sets target columns & match mode), and counters. **`0–9 / A–Z / #`** below jumps by English letters, digits, or Chinese Pinyin initials.
> 3. **Main Grid**: Virtualized rows with the first two columns (`✓` and icon) locked so row selection colours do not overwrite them; missing disk files are dimmed in grey.
> 4. **Queue & Status / Log Area**: Right-hand queue tracks pending/active installs (**in-memory only; cleared on close**; double-click again to cancel). Press **`Ctrl + L`** anytime to show/hide the log panel; **`Full Rescan`** is located under **`Settings → Troubleshooting`**.

<details>
<summary>View other visual themes (Fluent Dark / Classic Legacy — switch live under Settings → Appearance)</summary>

| Fluent Dark | Classic Legacy |
|---|---|
| ![Fluent Dark Main Window](assets/screenshots/main-en-dark.png) | ![Classic Legacy Main Window](assets/screenshots/main-en-legacy.png) |

</details>

> **Closing Status**: If queues, scans, or icon tasks are still winding down when closing, the window title displays **` - Closing - <current step>`** until exit completes.

---

<a id="faq-ui"></a>
## 3. Common UI Questions (Blue Bar / Checkmark / Shift+Wheel)

### Q1: What is the vertical "blue line" or "blue dot" on the far left of some rows?

It reflects the **`BundleId`** 3-state selector on the toolbar (**`Adjacent`** by default in the main app; **`Collapsed`** by default in `IdeviceIndex`):

| Mode | Visual Cue | Meaning |
|---|---|---|
| **Adjacent** (Main app default) | Multiple versions sit side by side with a continuous **7px left blue bar** (e.g., *TiltShiftGen*, *iPeng*, or *Angry Birds* below) | Groups same-`BundleId` IPAs together inline without adding an extra header row |
| **Collapsed** (`IdeviceIndex` default) | Collapses into `▸ App Name (Count)` with a **left blue dot** (see [IdeviceIndex screenshot](#ideviceindex)) | Shows version span and count; click the group row to expand/collapse (expanded members connect with a blue bar) |
| **Off** | No blue line or dot | Flat list sorted strictly by the active column |

### Q2: Why is the `✓` column sometimes green, sometimes white, and sometimes blank?

<p align="center"><img src="assets/screenshots/main-en-dark.png" width="760" alt="Same-BundleId Adjacent mode showing exact version green check vs alternate version blank on Angry Birds" /></p>

Look at *Angry Birds* at the bottom of the screenshot above (*1.1.0* and *1.5.0* share the left blue bar):

- **Green background + `✓`**: The **exact same version** (same `BundleId` and version) is currently installed on the selected device; on a `Collapsed` group row, it means **at least one member version** is installed.
- **White background + `✓`**: A **different or unknown version** of the same `BundleId` is installed—**only shown when `BundleId` mode is set to `Off`**. It is omitted in `Adjacent` and `Collapsed` modes so sibling versions sitting next to an installed version aren't misread as installed.
- **Blank**: Not installed on the selected device (or an alternate version while in `Adjacent` / `Collapsed` mode).
- **Independent background**: The `✓` cell keeps its own background independently of row selection or queue progress colours.

### Q3: Where is the horizontal scrollbar? How do I view columns cut off on the right?

Grids across the app (`Library`, `This Device`, `IdeviceIndex`, `CyDownloadRefresh`) and the narrow-mode `0–9 / A–Z / #` jump bar hide or narrow standard horizontal scrollbars to preserve vertical list space:

- **Horizontal scrolling**: Hover anywhere over the grid or jump bar and hold **`Shift + Mouse Wheel`** to scroll horizontally.
- **Customize columns**: Drag column headers (from column 3 onward) to reorder, drag edges to resize, or hide unused columns under **`Settings → Library`**.

---

<a id="shortcuts"></a>
## 4. Mouse Gestures & Keyboard Shortcuts

### 4.1 Mouse Gestures

| Gesture | Effect |
|---|---|
| Click column header | Sort ascending / descending |
| Click group row / `Library` toggle | Expand or collapse (`Collapsed` mode) / quick row-height menu (`Small`/`Medium`/`Large`) |
| **Double-click IPA row** (≤ 400 ms) | Enqueue to current device queue; double-click row or queue entry again to cancel |
| Drag in multi-select mode | Toggle check state across dragged rows |
| **`Shift + Mouse Wheel`** | Horizontal scrolling in grids and the quick jump bar |
| Right-click data row | Selects row and opens context menu |

### 4.2 Single-Key Menu & `Ctrl + Alt + <Letter>` Shortcuts

Each context menu item displays its mnemonic letter in the **left icon gutter**: press the **single letter directly while the menu is open**, or **`Ctrl + Alt + <Letter>`** with grid focus (**`Ctrl + L`** globally toggles the log pane).

| Scope | Key | Action |
|---|---|---|
| **Library (Single / General)** | `I` | Force install to current device (skips minimum iOS & free-space checks) |
| | `C` → `B/N/V/O/F/P/R` | Copy submenu: `B` BundleId, `N` Name, `V` Version, `O` Min iOS, `F` File name, `P` Path, `R` Entire row |
| | `E` | Reveal `.ipa` in Windows Explorer |
| | `G` / `W` / `M` / `X` | Add to group / New group... / Manage groups... / Remove from current group |
| | `H` / `D` | `H` Toggle missing files; `D` Remove missing DB records & rescan (**does not delete disk files**) |
| **Library (Multi-select)** | `A` / `K` / `S` / `Z` | `A` Enqueue to all online devices; `K` `Install to...` dialog; `S` Select all visible; `Z` Clear selection |
| **This Device** | `U` / `T` / `D` / `S` / `Z` | `U` Uninstall app; `T` Toggle multi-select; `D` Batch uninstall checked; `S` Select all; `Z` Clear |

---

<a id="rules"></a>
## 5. Workflow & Decision Rules

### 5.1 Queue Scheduling & Pre-Flight Space Checks

- **Per-device isolation**: Each device runs its own serial pump with no cross-device locking; disconnect or error on one device never stalls others.
- **Queue Priority Order**: **`1. Uninstalls first → 2. Largest peak size (compressed + uncompressed) descending → 3. Enqueue order`** (active jobs are not preempted).
- **Non-blocking enqueue & space pre-check**: Enqueuing does not block the UI. After readbacks, the log warns if queued items exceed free storage (without deleting them); right before uploading, `AfcHelper` clears `/PublicStaging` and re-checks live free space, pausing the queue (`Suspended`) instead of failing mid-upload if space is insufficient.

### 5.2 Install / Uninstall Pipelines

```text
Install  : Waiting → Verify Device → Check → Clean /PublicStaging → Check Space → Install → Readback → Done
Uninstall: Waiting → Verify Device → Confirm Installed → Uninstall → Readback → Done
```

- **Strict 3-part success check**: Exit code `0`, zero `ERROR` lines in `stderr`, and up to 3 `ideviceinstaller list --xml` readbacks confirming presence/absence (catches iOS 6/7 exit-code-0 uninstall false positives).
- **Auto-retry & disconnect auto-resume**: Failed jobs retry up to the configured limit (default `2`, unless another version is already confirmed installed). USB drops pause active work and auto-resume after the stability window (default `3 s`) when enabled under **`Settings → Devices`**.
- **Stall watchdogs**: Kills process trees on no-output stalls (`idevice_id` 5s, `ideviceinfo` 15s, `AfcHelper` 30s/15s idle, `ideviceinstaller install` **180s without output**, `list --xml` 30s).

### 5.3 Compatibility Rules

| Option | Offline Check (Local IPA Analysis) |
|---|---|
| **Off** | No compatibility filtering |
| **Installable** | Package device class matches target device and `MinimumOSVersion` ≤ device OS |
| **Adapted for Device** | Passes `Installable` and highest internal screen tier (launch images / storyboards / icons) ≥ device tier (`HardwareModel` primary; packages lacking screen assets default to OG 3.5" iPhone) |

---

<a id="warnings"></a>
## 6. Irreversible Operations & Behavior

| Item | Behavior |
|---|---|
| **Overwrite install** | Installing over an existing `BundleId` recreates its app container and **wipes sandbox data** without confirmation |
| **Memory-only queues** | Queues and online device lists are not saved across restarts |
| **Cancel during install** | Cancelling during upload aborts cleanly; once installation begins, cancelling waits for completion and **automatically uninstalls** |
| **Delete missing records (`D`)** | Deletes dead database rows immediately (**does not delete disk files**) and triggers an incremental rescan |

---

<a id="settings"></a>
## 7. Settings Reference (10 Sections)

Theme changes preview immediately; **OK / Apply** persists settings while **Troubleshooting → Reset all settings to defaults** restores defaults across all tabs.

- **Library**: Row height (`24`/`32`/`40` DIP), search debounce threshold (`1000` rows) & adaptive debounce delay (with IME composition protection), default sort/match mode, **Same `BundleId` display** (main app default **`Adjacent`**), column visibility, and Retina vs. `R` labels.
- **Scan**: Scan roots (`Startup` / `Changes` / `Library` toggles per root), DB batch write size (`1000`), and **Skip incremental scan on startup** (loads cached DB directly on launch without file diffing).
- **Icons**: Single-file SQLite icon store (`data\icons.db`) size cap (`2048 MB`) with manual unreferenced-icon cleanup, viewport drag-decoding toggle, and scale downsampling, paired with a byte-bounded LRU memory cache and automatic off-viewport release.
- **Log & Layout**: Toggle `logs\app.log` (off by default; archived logs older than 7 days are pruned automatically), detailed view, hide right log panel (`Ctrl+L`), reset `45/27/28` split.
- **Appearance**: **Fluent** (default) / **Legacy** theme, Light / Dark / System colour mode, Win11 Mica & `0.97x` click spring (**live without restart**); UI language (`System` / `Simplified Chinese` / `English`, applies on restart).
- **Queue / Devices**: Column order & visibility; poll interval (`2s`), reconnect stability window (`1–10s`, default `3s`), auto-retry attempts (`2–5`, default `2`).
- **Security**: **Allow writing outside program directory** (off by default; requires un-prechecked risk confirmation; `%TEMP%`, `AppData`, `Windows`, and symlinks remain blocked). Under Microsoft Store (MSIX) builds, UAC elevation and off-Store self-update are disabled automatically.
- **Troubleshooting / About**: **Full rescan** (SQLite `QuickCheck`, deep re-parse, orphan cleanup & `VACUUM`), **Reset all settings**, version info, and third-party license viewer.

---

<a id="companion-suite"></a>
## 8. Five Tools (Main App + 4 Companions)

`IdeviceGui.exe` manages the library and device installation, while its top bar provides direct launchers for four companion utilities (each can also be run directly from the program directory). Except for `SHSHChecker.exe` (WinForms), they share the same Fluent/Classic live themes, bilingual `en`/`zh-CN` UI, and portable/Store `LocalState` storage isolation.

| Tool | Entry | Primary Purpose | Network |
|---|---|---|---|
| `IdeviceGui.exe` | Main app | Offline IPA library, screen-fit filtering, concurrent multi-device install/uninstall | No |
| `IdeviceIndex.exe` | `IPA Index…` | Large offline index search (tested 300k+ rows), verified `aria2c` downloads, auto-import | Yes (HTTPS enforced for index updates) |
| `CyDownloadRefresh.exe` | `Cydia Deb…` | APT repo sync, dependency closure solving, content-addressed `.deb` pool, `AutoInstall` export | Yes |
| `SHSHChecker.exe` | `SHSH Checker…` | i4 + Cydia lookup, batch download, headless `--pipe` JSON | Yes |
| `IdeviceWeb.exe` | `LAN Web…` | Read-only library, OTA install, `/repo`, `/remote` download trigger | Private LAN only |
| `IdeviceUpdater.exe` | `Settings → About / Updates` | Checks GitHub Releases for updates & manages update prefs (exits when idle; disabled in MSIX Store builds) | Yes (HTTPS) |

**Jump to**: [IdeviceIndex](#ideviceindex) · [CyDownloadRefresh](#cydownload) · [SHSHChecker](#shsh) · [IdeviceWeb](#web)

<a id="ideviceindex"></a>
### 8.1 `IdeviceIndex.exe` (Offline IPA Index & Verified Downloader)

<p><img src="assets/index-icon.png" width="72" alt="IdeviceIndex icon" /></p>

Launch from **`IPA Index…`** or `IdeviceIndex.exe` to search large offline IPA catalogs and download packages with bundled `aria2c` (full component notes in [IdeviceIndex README](IdeviceGui/prototype/IdeviceIndex/README.md)):

![IdeviceIndex Window (Fluent Light, Collapsed Blue-Dot Groups)](assets/screenshots/index-en-light.png)

<details>
<summary>View IdeviceIndex Fluent Dark & Classic Legacy themes</summary>

| Fluent Dark | Classic Legacy |
|---|---|
| ![IdeviceIndex Fluent Dark](assets/screenshots/index-en-dark.png) | ![IdeviceIndex Classic Legacy](assets/screenshots/index-en-legacy.png) |

</details>

- **Large-Scale Virtualized Browsing (Tested 300,000+ Rows)**: Loads the full catalog into a virtualized grid defaulting to **`Collapsed`** same-`BundleId` groups (blue dot `▸`); shares the **`0–9 / A–Z / #`** Pinyin jump bar and **`Shift + Mouse Wheel`** horizontal scroll; includes `Device: All`, inline **`iOS` version comparison filter** (`2.0`–`10.3.4`), and search mode selector. Selecting any row shows its metadata and download links in the bottom-right **App Details** pane.
- **Download & Auto-Import**: **Double-click** (or `Q` single / `S` checked batch) to queue downloads in `aria2c`; completed `.ipa` files saved into a main scan root notify `IdeviceGui` via the `IdeviceGui.Import.v1` named pipe for incremental import, and `IdeviceIndex` also listens on `IdeviceIndex.WebDownload.v1` for LAN requests from `IdeviceWeb`.
- **Import & Verified Remote Updates**: Supports local `index.db`, `manifest.json` / `.jsonl(.gz)` delta patches, and remote `Index.UpdateUrl` updates—remote updates **enforce HTTPS and `.db.sha256` verification by default**; IPA download sources may use http/https, with HTTPS preferred (schema in [docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md) & [examples/index/sample-index.json](examples/index/sample-index.json)).
- **Shortcuts** (menu letter or `Ctrl + Alt + <Letter>`): `G` expand/collapse group, `Q` download focused, `S` download checked, `C` copy submenu (`N/B/V/O`), `H` row height (`S/M/L`), `Z` clear selection, `Ctrl + L` toggle right panel.
- **`aria2c` Verification & Config Isolation**: Verifies `aria2c.exe` (1.37.0) against `aria2.manifest.json` (version and SHA-256) before every launch, passes RPC secrets via an isolated temporary `--conf-path` config file instead of command-line arguments, disables DHT/LPD/PEX, validates ZIP headers/sizes, and restricts writes to `<writable root>` unless explicitly authorized in `IdeviceIndex` **`Settings → Security`**.

<a id="cydownload"></a>
### 8.2 `CyDownloadRefresh.exe` (Cydia APT Repo & `.deb` Manager)

Launch via **`Cydia Deb…`** (forwards the selected device's `--ios` and `--arch` automatically) to sync Cydia APT repositories, solve Debian dependencies, cache `.deb` packages locally, and export `AutoInstall` directories:

- **Two Workspaces (`Browse | Library`)**: Manage APT sources (`dists` or flat layout, priority, enable/disable, restore built-in defaults) and run single-source or **`Refresh All`** syncs with conservative per-repo concurrency (recommended `≤ 2`) and no-progress timeout (`30s` default) suited to legacy Cydia hosts.
- **Target Presets & Dependency Closure Solver**: Switch target device presets or customize `iOS` version, `ProductType`, `CoreFoundation`, architecture (`iphoneos-arm` / `arm64`), and the **31-package jailbreak baseline** assumption; choose **Resolve Closure**, **Resolve & Download**, or **Download Deb Only**.
- **Whole-Repo Archiving & Content-Addressed Pool**: Right-click any source to **Download All Repo Packages...** (latest versions only or full archive history, with optional auto-grouping). Downloads deduplicate by SHA-256 into `cydownload\pool\objects\<sha256>.deb` indexed by `cydownload\archive.db`, with orphan-pool pruning built in.
- **User Groups & `AutoInstall` Export**: Organize cached packages into custom groups (`groups.json`), break dependency cycles automatically, and topologically export `.deb` files to an output folder (`Ctrl + Alt + L` multi-select, `E` export, `W` new group, `M` manage groups, `H` cycle missing filter, `D` prune missing records, `O` open pool folder).

<a id="shsh"></a>
### 8.3 `SHSHChecker.exe` (SHSH Blob Lookup, Download & Verification)

Launch via **`SHSH Checker…`**: when a device is selected in `IdeviceGui`, its ECID is streamed over stdin (`--ecid-stdin`, keeping it out of command-line arguments) alongside `--product`, `--arch`, and `--auto-query` to pre-select the exact `ProductType` variant and start an automatic **i4 + Cydia** lookup (re-clicking focuses the existing single instance and switches devices).

- **Dual Query Sources & ECID Parsing**: Accepts hex (up to 16 hex digits / `0x...`) or decimal (13+ digits auto-detected) ECIDs; queries i4 (`i4.cn`) and Saurik's Cydia TSS (`cydia.saurik.com`), automatically skipping Cydia for A7+ and iPhone 5c models that have no Cydia cache.
- **Batch Download & Local SHSH Inspection**: Save selected or all `.shsh` / `.shsh2` files cleanly (writes `.part` then renames atomically) and inspect/upload local SHSH blobs asynchronously off the UI thread.
- **Headless `--pipe` JSON Mode**: For scripts and diagnostics, runs without UI or disk writes, emitting one compact UTF-8 JSON line (`schema: 1`):
  ```powershell
  .\SHSHChecker.exe --pipe --ecid <dec|hex> [--product <ProductType>] [--sources i4,cydia] [--timeout 15] [--lang <zh-CN|en|system>] [--self-check]
  ```

<a id="web"></a>
### 8.4 `IdeviceWeb.exe` (LAN Web, OTA Install & Cydia APT Server)

Launch via **`LAN Web…`** to open the single-instance status window (closing or clicking **Exit** stops Kestrel and releases ports immediately—no background tray process). Pages render 10–30 KB lightweight server-side HTML, verified on **iOS 4–10 Safari and Cydia APT**:

- **Four LAN Endpoints**:
  - `/` **LAN Navigation Hub**, plus `/ca.cer` & `/ca.mobileconfig` Root CA profile downloads;
  - `/library` **Read-Only IPA Library** browse, search, Range `.ipa` downloads, and **`itms-services://` HTTPS OTA installs** (`/ota/request`, `iOS 7.1+`, requiring trust of the isolated Root CA profile—and Settings certificate trust toggle on `iOS 10.3+`; tickets expire in 10 minutes);
  - `/repo` **Local Cydia APT Repository** serving `Release`, `Packages` / `Packages.gz`, and Range `.deb` downloads read-only from `CyDownloadRefresh`'s `archive.db` and cache pool;
  - `/remote` **Remote Index Search**: reads `IdeviceIndex`'s `index.db` read-only and, after PIN verification, dispatches download jobs to the running `IdeviceIndex` instance via `IdeviceIndex.WebDownload.v1`.
- **Interface Binding, Port Fallback & Scoped Firewall Rules**: Defaults to **HTTP `8090` / HTTPS `8443`** and automatically steps forward if a port is occupied; binds Kestrel strictly to the selected LAN adapter IP plus `127.0.0.1` (not `0.0.0.0`); includes optional scoped Windows Firewall rules (`private,domain`, `localsubnet`) named with a directory hash so side-by-side copies do not collide.
- **Access Controls & Plaintext Warning**: Enforces private-LAN source IPs and Host header validation; write actions (OTA ticket issuance and `/remote` download triggers) require the **random 6-digit PIN** with brute-force lockout and CSRF checks; includes an optional **Require PIN for read browsing** switch for shared networks and warns when HTTP traffic/login is unencrypted (**do not expose `IdeviceWeb` to the public internet**).

---

<a id="data-and-limits"></a>
## 9. Data Locations, Known Limits & License

- **Storage Isolation** (all paths sit under `<program dir>` in portable mode, or `<LocalState>` under Microsoft Store MSIX builds—no `%APPDATA%` / `%TEMP%` writes):
  - `library\` (default IPA scan root)
  - `data\library.db` (auto-backs up damaged DBs on startup or deferred `quick_check` failure as `*.corrupt.<timestamp>` and rebuilds cleanly), `data\icons.db` (single-file SQLite IPA icon blob store), `data\startup-prefs.ini` (lightweight startup language/theme cache), `data\groups.json`, `data\deviceicons\`, `data\tmp\`, `data\indexer.json`, `data\updater.json`
  - `index\index.db` (`IdeviceIndex` catalog database)
  - `cydownload\` (`CyDownloadRefresh` `archive.db`, `settings.json`, `groups.json`, and `pool\objects\<sha256>.deb`)
  - `web\` (`IdeviceWeb` `settings.json` and isolated `certs\` RSA-2048 Root CA)
  - `logs\` (`app.log` & `crash.log` with 7-day archive retention, `cydownload.log` & `cydownload-crash.log`, `web.log` & `web-crash.log`, `updater.log`)
- **Upgrade & Migration**: Close all five tools and back up `data`, `library`, `index`, `cydownload`, and `web` (including the Root CA certificate so devices do not need to re-trust a new cert) before overwriting binaries. Portable and MSIX builds use different data roots; copy the whole folder tree when migrating between them.
- **Known Limits**:
  - `IdeviceGui.exe` itself makes **no network calls**; online lookups/downloads live inside `IdeviceIndex`, `CyDownloadRefresh`, `SHSHChecker`, and LAN-only `IdeviceWeb`.
  - `This Device` lists user-installed apps only (system apps omitted); architecture mismatches are not blocked; overwrite installs do not preserve app data.
  - `CyDownloadRefresh` does not push `.deb` packages directly over AFC/SSH yet (use `AutoInstall` export or `IdeviceWeb` `/repo`).
  - `IdeviceWeb`'s `/repo` `Release` file omits GPG signatures (`Release.gpg`); do not expose `IdeviceWeb` to the public internet.
- **License & Assets**: Application code (`1.1.0+`) is licensed under **PolyForm Noncommercial License 1.0.0** ([LICENSE](LICENSE)); bundled tools (`aria2c.exe` 1.37.0 GPL-2.0, `ideviceinstaller`, `libimobiledevice`, `SharpCompress`, etc.) are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `LICENSES\`. Custom app icons were created with Gemini and ChatGPT.

---

<a id="under-the-hood"></a>
## 10. Architecture & Under-the-Hood Details

This section explains the underlying engineering logic for power users, testers, and contributors.

### 10.1 Custom-Patched `ideviceinstaller` (Long Paths & UTF-8)

Upstream `ideviceinstaller` on Windows suffers from legacy ANSI codepage and `MAX_PATH` (260-character) limitations—failing on non-ASCII/Chinese paths, deeply nested folders, `\\?\` long paths, UNC shares, or `.ipa` files larger than 2 GB (which remain unaddressed in the upstream release this fork was branched from).

The bundled `ideviceinstaller.exe` (a local fork based on `1.2.0`, source snapshot in `third_party/ideviceinstaller/`) adds:

- **Windows UTF-8 & Wide-Character Path Handling**: Converts and handles Windows paths in UTF-8/wide-character form instead of assuming ASCII-only paths.
- **Long-Path Support (`> 260` Chars) & Manifest**: Embeds a `longPathAware` Windows application manifest and full long-path support so deeply nested `.ipa` files install without moving them to a drive root.
- **UNC & `> 2 GB` Transfer Fixes**: Fixes network share (`\\server\share\...`) handling, large-file transfers over 2 GB, and structured transfer progress output used to drive the GUI's two-stage progress bar.

### 10.2 End-to-End Install/Uninstall Pipeline & False-Success Prevention

Every queued operation passes through **pre-flight checks → two-stage execution → readback verification**:

1. **Pre-Flight Device Verification**: Right before dequeuing a task, the pump re-verifies that the target device is still present in `idevice_id -l` with matching `ProductType` and `ProductVersion`. Any mismatch pauses only that device's queue.
2. **AFC Pre-Flight Cleanup & Space Check**: An isolated `AfcHelper.exe` child process purges leftover files in `/PublicStaging` and checks free device storage before upload begins, suspending the queue on low space.
3. **Two-Stage Execution & Safe Cancellation**:
   - **Upload stage**: Cancelling kills the `ideviceinstaller` process tree immediately without leaving partial app state.
   - **Install stage**: Once `installation_proxy` begins installing, cancelling waits for completion and automatically runs a clean uninstall so no broken container remains.
   - **Silence Timeout**: External CLI calls are guarded by an output-inactivity timeout that terminates stalled process trees.
4. **Strict 3-Part Verification**: On iOS 6 / 7, uninstalling a missing app can still exit with code `0`. The manager combines **exit code + `stderr` scan + up to 3 `ideviceinstaller list --xml` readbacks** so installs/uninstalls are marked successful only when confirmed on-device.

### 10.3 Per-Device Queues, Priority Ordering & Reconnect Recovery

- **Independent Per-Device Pumps**: Each connected device runs its own serial async pump with no global lock, allowing multiple devices to install concurrently without blocking one another.
- **Queue Priority Ordering**: Enqueued tasks sort by **Uninstalls first → `PeakBytes` (`compressed + uncompressed`) descending → FIFO**, freeing space first and installing largest packages while storage is least fragmented.
- **USB Disconnect Auto-Pause & Stability Window**: Disconnecting a cable suspends that device's queue; on reconnect, it waits for the configurable stability window (`3s` default) before resuming so flaky cables do not trigger immediate retries.

### 10.4 Offline Library Reconciliation, Deep Parsing & Screen-Tier Logic

The main application makes **no network calls**; all indexing and compatibility checks run locally:

- **SQLite (`WAL`) + NTFS `FileId` Reconciliation**: Tracks path, size, mtime, and NTFS `FileId` so moved/renamed files on the same volume are recognized without re-parsing. Enabling **Skip incremental scan on startup** loads the cached DB directly on launch without file diffing.
- **IPA Deep Inspection**: Extracts `Info.plist`, per-entry ZIP uncompressed sizes, **Mach-O magic numbers & FAT headers** (`armv6`–`arm64`, with bounded slice limits), and package origin (`SC_Info` Original / `embedded.mobileprovision` Re-signed / Decrypted).
- **CgBI PNG Icon Restoration & Single-File Storage**: Decodes Apple's proprietary `CgBI` PNG format (chunk at offset 12, raw deflate, BGRA→RGBA swap, and alpha un-premultiplication) into standard PNG blobs stored inside single-file SQLite `data\icons.db` (eliminating tens of thousands of loose files), paired with a byte-bounded LRU memory cache and off-viewport icon release.
- **Two-Stage Progressive Startup**: For libraries over 500 rows, startup reads `data\startup-prefs.ini` to initialize theme/language fast and renders the first 200 rows immediately while pre-building the full list off the UI thread and taking over via 3 ms time-sliced batches without `DataGrid` `Reset` stalls.
- **Screen-Tier & Compatibility Logic**: Infers the highest supported screen tier (`OG 3.5"`, `3.5"`, `4"`, `4.7"`, `iPad Retina`) from launch images, storyboards, and icon dimensions, then evaluates **Installable** and **Adapted for Device** against `HardwareModel` (primary) and `ProductType` (fallback).

### 10.5 Process Isolation & Companion IPC Architecture

- **Native Crash Isolation**: Native C libraries (`libimobiledevice` / AFC) run out-of-process in short-lived helpers (`AfcHelper.exe` and `IdeviceIconHelper.exe`), keeping the WPF UI thread non-blocking and isolated from native faults.
- **Companion Named-Pipe & Read-Only DB Isolation**:
  - `IdeviceIndex.exe` validates `aria2c.exe` against `aria2.manifest.json` and passes RPC credentials via an isolated `--conf-path` config (disabling DHT/LPD/PEX); once a `.ipa` lands inside a scan root, it notifies `IdeviceGui` over `IdeviceGui.Import.v1` for incremental import.
  - `IdeviceWeb.exe` opens `library.db`, `archive.db`, and `index.db` strictly with SQLite `Mode=ReadOnly` and delegates remote download jobs to the running `IdeviceIndex` process over the per-user `IdeviceIndex.WebDownload.v1` named pipe.
  - `SHSHChecker.exe` receives device ECIDs via `--ecid-stdin` (keeping sensitive identifiers out of process command lines), routes re-activation switches over `LegacyIpaManager.SHSHChecker.Activate.v1`, and provides headless `--pipe` / `--self-check` entry points alongside `IdeviceWeb.exe --self-check` for automated packaging smoke tests.
