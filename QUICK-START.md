# Legacy IPA Manager · Quick Start

<p><img src="assets/manager-icon.png" width="88" alt="Legacy IPA Manager icon" /></p>

> Offline IPA library manager, compatibility filter, and concurrent multi-device installer for legacy iOS devices on Windows (main app + 5 companion tools). For architecture, false-success prevention, and security isolation details, see the **[User Guide](USER-GUIDE.md)**; Chinese: **[快速上手](快速上手.md)** / **[使用指南](使用指南.md)**.

**Quick Jump**: [Requirements & 4 Steps](#quick-start) · [UI Overview](#ui-tour) · [3 Common UI Questions](#faq-ui) · [Gestures & Shortcuts](#shortcuts) · [Warnings & Settings](#warnings) · [Six Tools](#companion-suite) · [Data & License](#data-and-limits)

---

<a id="quick-start"></a>
## 1. Requirements & 4 Steps

| Item | Notes |
|---|---|
| OS & Runtime | Windows 10 / 11 (64-bit); framework-dependent builds need **.NET 10 Desktop Runtime**, self-contained bundles work out of the box |
| Drivers | **Apple iTunes** is required (provides Apple Mobile Device Service); **no Apple ID sign-in needed** |
| Devices | Jailbroken with **AppSync Unified**; hardware-verified on **iOS 3.1.3+ (including iPad)** |
| Folder | Extract to a writable folder and run **`Legacy IPA Manager.exe`** (binaries live under `bin\`); allow SmartScreen if prompted |

> Extract the `.zip` archive using Windows File Explorer or any standard ZIP tool.

1. **Add IPAs**: Drop `.ipa` files into `library\`, click **`+`** on the top bar to add folders, or open **`Get IPA…`** to download (files saved inside a scan root import automatically).
2. **Connect via USB**: Plug in your device, trust the computer, and pick its tab on the device strip (click the **Refresh** icon on the left if it doesn't appear yet).
3. **Filter for Your Device**: Choose **`Installable`** or **`Adapted for Device`** in the compatibility dropdown, or narrow down with `Search...`, `Filter Options...`, and the **`0–9 / A–Z / #`** quick jump bar.
4. **Double-Click to Install**: **Double-click** any row to enqueue and install automatically—completed rows turn **green `✓`** on the far left. Multiple devices run concurrently in independent queues.

---

<a id="ui-tour"></a>
## 2. UI Overview

![Legacy IPA Manager Main Window (Fluent Light)](assets/screenshots/main-en-light.png)

Four main regions:

1. **Top Bar & Device Strip**: `[+ | Scan Changes]` manages scan folders; companion buttons (**`Get IPA…`**, **`Cydia Deb…`**, **`SHSH Checker…`**, **`LAN Service`**, **`Settings`**) sit beside live device telemetry (`▾` copies ECID / UDID / Serial). Device tab backgrounds fill with queue progress.
2. **Toolbar & Jump Bar**: `Library | This Device` switches local IPAs vs. installed user apps; holds multi-select, custom groups, compatibility, filters, **`BundleId` mode (default `Adjacent`)**, `Search...` (`▾` sets target columns & match mode), and the **`0–9 / A–Z / #`** Pinyin jump bar.
3. **Main Grid**: The first two columns (`✓` and icon) keep independent backgrounds unaffected by selection highlight; missing disk files render dimmed in grey.
4. **Queue & Log Area**: Double-click rows or queue entries to enqueue/cancel (**in-memory only; cleared on close**). Press **`Ctrl + L`** to toggle logs; `Full Rescan` lives in **`Settings → Troubleshooting`**. While background work winds down at close, the title bar displays **` - Closing - <step>`**.

<details>
<summary>View Fluent Dark screenshot (switch live under Settings → Appearance)</summary>

| Fluent Dark |
|---|
| ![Fluent Dark Main Window](assets/screenshots/main-en-dark.png) |

</details>

---

<a id="faq-ui"></a>
## 3. Three Common UI Questions

### Q1: What is the left "blue line" or "blue dot" on some rows?

It corresponds to the toolbar's **`BundleId`** 3-state selector:

| Mode | Visual | Meaning |
|---|---|---|
| **Adjacent** (Main app default) | Sibling versions sit together with a continuous **left blue bar** | Groups same-`BundleId` IPAs inline without adding header rows |
| **Collapsed** (`IdeviceIndex` default) | Collapses to `▸ App Name (Count)` with a **left blue dot** | Click to expand/collapse; expanded members connect with a blue bar |
| **Off** | No blue line or dot | Flat list sorted strictly by the active column |

### Q2: Why is the `✓` column sometimes green, sometimes white, and sometimes blank?

<p align="center"><img src="assets/screenshots/main-en-dark.png" width="760" alt="Same-BundleId Adjacent mode showing exact version green check vs alternate version blank on Angry Birds" /></p>

- **Green `✓`**: The **exact same version** is installed on the selected device (on a collapsed group row, at least one version inside is installed).
- **White `✓`**: A **different version** of the same `BundleId` is installed—**shown only when `BundleId` mode is `Off`** so adjacent historical versions are not misread as installed.
- **Blank**: Not installed, or another version in `Adjacent` / `Collapsed` mode.

### Q3: Where is the horizontal scrollbar?

The main app **Library** and **This Device** grids show horizontal scrollbars on demand by default (`Auto`, appearing only when columns exceed the window width). To save vertical room, uncheck **Show horizontal scrollbar** under **`Settings → Log & Layout`**:

- **Scroll horizontally**: Drag the bottom scrollbar, or hover the grid / jump bar and hold **`Shift + Mouse Wheel`**.
- **Adjust columns**: Drag headers (from column 3 onward) to reorder, drag edges to resize, or toggle columns under **`Settings → Library`**.

---

<a id="shortcuts"></a>
## 4. Gestures & Shortcuts

| Mouse Gesture | Effect |
|---|---|
| Click header / group row / `Library` label | Sort / expand-collapse group / switch row height (`Small`/`Medium`/`Large`) |
| **Double-click IPA row** (≤ 400 ms) | Enqueue to current device; double-click row or queue item again to cancel |
| Drag in multi-select mode | Batch-toggle check state across dragged rows |
| **`Shift + Mouse Wheel`** | Horizontal scrolling in grids and the jump bar (main app grids default to `Auto`; toggle in `Settings → Log & Layout`) |
| **Hold `Alt` + Letter** | Displays KeyTip badges above top-bar controls while holding `Alt` (hidden on release); press the letter to trigger |

Single letters appear in each context menu's left gutter: **press the letter while the menu is open**, or **`Ctrl + Alt + <Letter>`** with grid focus (**`Ctrl + L`** globally toggles logs):

| Scope | Keys | Action |
|---|---|---|
| **Library** | `I` | Force install (skips minimum iOS & space checks) |
| | `C` → `B/N/V/O/F/P/R` | Copy: BundleId / Name / Version / Min iOS / File name / Path / Row |
| | `E` | Reveal `.ipa` in Windows Explorer |
| | `G` / `W` / `M` / `X` | Add to group / New group / Manage groups / Remove from group |
| | `H` / `D` | Toggle missing files / Remove missing DB records & rescan (**keeps disk files**) |
| **Library (multi)** | `A` / `K` / `S` / `Z` | All online devices / `Install to...` dialog / Select all visible / Clear |
| **This Device** | `U` / `T` / `D` / `S` / `Z` | Uninstall / Toggle multi-select / Batch uninstall / Select all / Clear |

---

<a id="warnings"></a>
## 5. Warnings & Key Settings

| Action | Behavior |
|---|---|
| **Overwrite install** | Installing over an existing `BundleId` **recreates its container and wipes app data** with no prompt |
| **Memory-only queues** | Queues and online device lists clear when you close the window |
| **Cancel during install** | Upload-stage cancels abort immediately; install-stage cancels wait and **auto-uninstall** |
| **Remove missing (`D`)** | Removes dead DB records only—**does not delete disk files** |

**Key Settings entry points** (reset everything under **`Troubleshooting`**):

- **Appearance**: **Fluent / Legacy** theme, Light/Dark/System, Mica & click spring (live); language changes require restart.
- **Scan**: Manage scan roots and toggle **Skip incremental scan on startup** for faster launches.
- **Library / Icons**: Row height, columns, `BundleId` mode, `data\icons.db` cap (default `2048 MB`) & cleanup.
- **Devices / Log**: Reconnect stability window (default `3s`), retry attempts (default `2`), toggle `logs\app.log`.
- **Security**: External writes blocked by default (MSIX builds also disable elevation & off-Store self-update).

---

<a id="companion-suite"></a>
## 6. Six Tools at a Glance

Except for `SHSHChecker.exe` (WinForms), all apps share Fluent/Legacy themes, bilingual UI, and portable isolation:

| Tool | Entry | Purpose | Network |
|---|---|---|---|
| `Legacy IPA Manager.exe` | Main app | Offline IPA library, compatibility filtering, multi-device installs | No |
| `IPA Browser.exe` | `Get IPA…` | 300k+ row offline index, verified `aria2c` downloads, auto-import | Yes (HTTPS updates) |
| `CyDownload.exe` | `Cydia Deb…` | APT repo sync, dependency solver, `.deb` pool & `AutoInstall` export | Yes |
| `SHSH Checker.exe` | `SHSH Checker…` | i4 + Cydia lookup, batch download & headless `--pipe` JSON | Yes |
| `LAN Service.exe` | `LAN Service` | LAN read-only library, OTA install, `/repo` & `/remote` downloads | Private LAN only |
| `Update Checker.exe` | `Settings → About / Updates` | Standalone update checker & settings (disabled in MSIX Store builds) | Yes (HTTPS) |

<a id="ideviceindex"></a>
### `IdeviceIndex.exe` Quick View

![IdeviceIndex Window (Fluent Light, Collapsed Blue-Dot Groups)](assets/screenshots/index-en-light.png)

<details>
<summary>View IdeviceIndex Fluent Dark & Classic Legacy themes</summary>

| Fluent Dark | Classic Legacy |
|---|---|
| ![IdeviceIndex Fluent Dark](assets/screenshots/index-en-dark.png) | ![IdeviceIndex Classic Legacy](assets/screenshots/index-en-legacy.png) |

</details>

- Defaults to **`Collapsed`** `BundleId` groups (blue dot `▸`), shares **`0–9 / A–Z / #`** & **`Shift + Mouse Wheel`**, and double-click (`Q` / `S`) queues `aria2c` downloads with automatic main-app import.
- Imports local `index.db`, delta patches, or HTTPS remote updates (see [IdeviceIndex README](IdeviceGui/prototype/IdeviceIndex/README.md) & [index schema](docs/INDEX-SCHEMA.md)).
- Keys: `G` expand/collapse, `Q` download focused, `S` download checked, `C` copy, `H` row height, `Z` clear, `Ctrl + L` toggle right panel.

### Other Three Utilities

- **`CyDownloadRefresh.exe`**: Auto-receives the active device's iOS/arch; offers `Browse | Library`, dependency preview/download, whole-repo archiving, and `AutoInstall` export (`Ctrl + Alt + L` multi-select, `E` export, `W` new group, `M` manage groups, `O` open pool).
- **`SHSHChecker.exe`**: Opens pre-filled with the active device's ECID and auto-queries i4 + Cydia; supports hex/decimal ECID, `.shsh` / `.shsh2` downloads, **`shsh.host` / `TSS Saver` browser links**, and headless `.\SHSHChecker.exe --pipe --ecid <ECID>`.
- **`IdeviceWeb.exe`**: Stops immediately when closed or on **Exit**; serves `/` Root CA downloads, `/library` & HTTPS OTA (`iOS 7.1+` requires trusting the CA), `/repo` Cydia source, and `/remote` download triggers. Default ports: HTTP `8090` / HTTPS `8443`; write actions require the random 6-digit PIN—**never expose to the public internet**.

---

<a id="data-and-limits"></a>
## 7. Data Locations, Limits & License

- **Storage**: All state lives under `<program dir>` (portable) or `<LocalState>` (MSIX)—`library\`, `data\`, `index\`, `cydownload\`, `web\`, and `logs\`. Back up these folders (especially `web\certs\` so devices keep trusting the CA) before overwriting binaries on upgrade.
- **Limits**: `This Device` shows user apps only; architecture mismatches are not blocked; `CyDownloadRefresh` does not push `.deb` via AFC/SSH; `IdeviceWeb` omits `Release.gpg` signatures.
- **Deep Dive**: For false-success prevention, custom `ideviceinstaller`, CgBI decoding, security rules, and IPC pipes, read the **[User Guide](USER-GUIDE.md)**.
- **License**: `1.1.0+` is licensed under **PolyForm Noncommercial License 1.0.0** ([LICENSE](LICENSE)); third-party notices are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `LICENSES\`. Icons were created with Gemini and ChatGPT.
