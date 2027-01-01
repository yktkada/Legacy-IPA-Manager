# Legacy IPA Manager · User Guide

> This user guide is for power users, testers, and contributors. It documents the architecture, install/uninstall pipeline, offline library engine, security boundaries, and inter-process communication of **Legacy IPA Manager for Windows**. For everyday usage, see **[Quick Start](QUICK-START.md)**; Chinese version: **[使用指南.md](使用指南.md)** (quick start: **[快速上手.md](快速上手.md)**); browser-based Cydia dependency solver: **[CyDownload Web](https://yktkada.github.io/Legacy-IPA-Manager/)**.

**Contents**: [1. Design Principles & Scope](#principles) · [2. Custom-Patched `ideviceinstaller`](#ideviceinstaller) · [3. Install/Uninstall Pipeline & False-Success Prevention](#pipeline) · [4. Per-Device Queues & Priority Model](#queue) · [5. Offline Library, Deep Parsing & Compatibility](#library-engine) · [6. Security Boundaries & Process Isolation](#security-ipc) · [7. Storage Layout & Known Limits](#storage-limits)

---

<a id="principles"></a>
## 1. Design Principles & Scope

Legacy IPA Manager is built to manage large local IPA libraries and legacy jailbroken iOS devices **reliably, offline, and verifiably** on Windows:

- **Zero network calls in the main app**: `IdeviceGui.exe` never touches the network. Index updates, Cydia APT syncs, SHSH queries, and LAN hosting live in separate companion executables.
- **Portable isolation**: Portable builds store all state inside the program folder; Microsoft Store (MSIX) builds isolate writable state inside `<LocalState>`. Every component redirects `TEMP`, `TMP`, and `SQLITE_TMPDIR` to `data\tmp\` rather than `%APPDATA%` or `%TEMP%`.
- **Native crash & UI isolation**: Native C libraries (`libimobiledevice` / AFC) run inside short-lived child processes so native faults or stalls cannot crash or freeze the WPF UI thread.
- **Concurrent devices, isolated failures**: No global operation lock; disconnects, timeouts, or errors pause only the affected device's queue.
- **Verified scope**: Hardware-tested on **iOS 3.1.3+ (including iPad)** across representative legacy models (iPhone 4 / 4S / 5, iPad 2, iPod touch 5); on `iPhone 4 / iOS 4.0`, `idevicediagnostics restart` returns `ERROR: Failed to restart device.`.

---

<a id="ideviceinstaller"></a>
## 2. Custom-Patched `ideviceinstaller`

Upstream `ideviceinstaller` on Windows suffers from legacy ANSI codepage and `MAX_PATH` (260-character) limits—failing on non-ASCII/Unicode paths, deeply nested directories, `\\?\` long paths, UNC shares, and `.ipa` archives larger than 2 GB (unaddressed in the upstream release this fork branched from).

The bundled `ideviceinstaller.exe` (forked from `1.2.0`; source snapshot in `third_party/ideviceinstaller/`) adds:

- **UTF-8 & wide-character Windows paths**: Handles Windows paths as UTF-8 / wide characters instead of assuming ASCII-only paths.
- **Long-path support (`> 260` chars)**: Embeds a `longPathAware` application manifest and handles long paths so deeply nested archives install in place.
- **UNC & `> 2 GB` transfer fixes**: Fixes network share paths (`\\server\share\...`), large-file byte counters, and structured stdout progress driving the two-stage GUI progress bar.

---

<a id="pipeline"></a>
## 3. Install/Uninstall Pipeline & False-Success Prevention

```text
Install  : Waiting → Verify Device → Check → Clean /PublicStaging → Check Space → Install → Readback → Done
Uninstall: Waiting → Verify Device → Confirm Installed → Uninstall → Readback → Done
```

Every queued task runs through **pre-flight checks → two-stage execution → 3-part readback verification**:

1. **Three-point device identity verification**: Confirmed on list refresh, on enqueue, and **right before each task executes**. The pump verifies the UDID is present in `idevice_id -l` with matching `ProductType` and `ProductVersion`; any mismatch suspends only that device's queue.
2. **AFC cleanup & space pre-check**: An isolated `AfcHelper.exe` child process removes stale files in `/PublicStaging` and reads live free storage before uploading. Low storage suspends the queue rather than failing mid-transfer.
3. **Two-stage execution & safe cancellation**:
   - **Upload stage**: Cancelling terminates the `ideviceinstaller` process tree immediately without leaving partial app state.
   - **Install stage**: Once `installation_proxy` begins unpacking, cancelling waits for completion and automatically runs a clean uninstall to avoid broken containers.
   - **No-output watchdogs**: Kills stalled process trees after output inactivity (`idevice_id` `5s`, `ideviceinfo` `15s`, `AfcHelper` `30s/15s` idle, `ideviceinstaller install` scaled by package size `180s` / `300s` / `600s` with a fresh-install readback check on timeout, `list --xml` `30s`).
4. **Strict 3-part success check**: On iOS 6 / 7, uninstalling a missing app can still exit with code `0`. Tasks succeed only when **exit code is `0` + `stderr` has no `ERROR:` lines + up to 3 `ideviceinstaller list --xml` readbacks** confirm the target `BundleId` appeared (install) or vanished (uninstall).
5. **Auto-retry & disconnect recovery**: Failed tasks retry up to the configured limit (default `2`, range `2–5`; skipped when readback shows another version is already installed). USB drops pause active work and resume after the stability window (`3s` default, range `1–10s`) when enabled.

---

<a id="queue"></a>
## 4. Per-Device Queues & Priority Model

- **Independent per-UDID async pumps**: Each online device runs its own serial pump with no global lock (per-UDID memory locks only, never spanning `await` or I/O). Multiple devices install concurrently without blocking one another.
- **Priority ordering**: Pending jobs sort by **`1. Uninstalls first → 2. PeakBytes (compressed + uncompressed estimate) descending → 3. FIFO`** (active jobs are never preempted)—freeing space first and installing largest archives while storage is least fragmented.
- **Memory-only queues**: Queues and device lists live purely in memory and clear on close. After each readback, the log flags queued items that may exceed free storage without deleting them; live `AfcHelper` checks enforce space right before upload.

---

<a id="library-engine"></a>
## 5. Offline Library, Deep Parsing & Compatibility

### 5.1 SQLite (`WAL`) & NTFS `FileId` Reconciliation

- Uses SQLite `WAL` mode with `PRAGMA quick_check(1)` validation; damaged databases are automatically backed up as `*.corrupt.<timestamp>` and recreated cleanly.
- Records path, size, mtime, and NTFS `(volume serial, FileId)` so moved or renamed files on the same volume reconcile without re-parsing. Enabling **Skip incremental scan on startup** loads the cached DB directly.

### 5.2 Deep IPA Inspection & CgBI Icon Restoration

- **Metadata & architectures**: Extracts `Info.plist`, per-entry ZIP uncompressed sizes, **Mach-O magic numbers & FAT headers** (`armv6` / `armv7` / `armv7s` / `arm64`, with bounded slice limits), and origin (`SC_Info` Original / `embedded.mobileprovision` Re-signed / Decrypted).
- **CgBI PNG decoding & single-file icon store**: Apple's proprietary `CgBI` PNGs (chunk at offset `12`, raw deflate, premultiplied BGRA) are decoded into standard PNG blobs inside single-file SQLite `data\icons.db` (default cap `2048 MB`), avoiding tens of thousands of loose files. Memory usage is capped by a byte-bounded LRU cache with off-viewport release.

### 5.3 Virtualization & Two-Stage Progressive Startup

- For libraries above `500` rows, startup reads `data\startup-prefs.ini` to initialize theme/language rapidly and renders the first `200` rows immediately. The full row set is pre-built off the UI thread and merged via **`3 ms` time-sliced batches** without `DataGrid` `Reset` stalls.
- Search includes IME composition protection and adaptive debouncing (default threshold `1000` rows). Virtualized grids handle `100k+` local library rows and `300k+` read-only index rows smoothly.

### 5.4 Offline Screen-Tier & Compatibility Evaluation

- Scans launch images (`Default*.png`), storyboards, and icon dimensions to derive the highest supported screen tier (`OG 3.5"`, `3.5"`, `4"`, `4.7"`, `iPad Retina`; packages lacking screen cues default to OG 3.5" iPhone).
- Evaluates **Off**, **Installable** (device class match & `MinimumOSVersion` ≤ OS), and **Adapted for Device** (`Installable` + screen tier ≥ device tier) against `HardwareModel` (primary) and `ProductType` (fallback).

---

<a id="security-ipc"></a>
## 6. Security Boundaries & Process Isolation

### 6.1 Filesystem & Elevation Boundaries

- **Writes outside the program directory are blocked by default**; enabling them requires an un-prechecked risk confirmation dialog. System paths (`%TEMP%`, `AppData`, `Windows`) and reparse points/symlinks remain blocked.
- **MSIX Store constraints**: UAC elevation and off-Store self-update are automatically disabled; all writable state stays inside `<LocalState>`.

### 6.2 Companion Isolation & Named-Pipe IPC

| Channel / Mechanism | Direction | Security & Isolation Role |
|---|---|---|
| `AfcHelper.exe` / `IdeviceIconHelper.exe` | Main app → short-lived helpers | Isolates native `libimobiledevice` / AFC crashes and hangs |
| `IdeviceGui.Import.v1` | `IdeviceIndex` → `IdeviceGui` | Triggers incremental import when `aria2c.exe` finishes inside a scan root |
| `IdeviceIndex.WebDownload.v1` | `IdeviceWeb` → `IdeviceIndex` | `IdeviceWeb` opens SQLite `Mode=ReadOnly` and delegates remote downloads to `IdeviceIndex` |
| `--ecid-stdin` + `LegacyIpaManager.SHSHChecker.Activate.v1` | `IdeviceGui` → `SHSHChecker` | Passes ECID over stdin (never command-line args); routes single-instance device switches over pipe |
| `IdeviceUpdater.exe` (`IdeviceGui.Updater.v1`) | 5 apps ↔ update daemon | `--daemon` exits when idle; disabled in MSIX Store builds |
| `aria2c.exe` isolation | `IdeviceIndex` → `aria2c` | Verifies version & SHA-256 against `aria2.manifest.json`; passes RPC secrets via temporary `--conf-path`; disables DHT/LPD/PEX |
| Remote index updates | `IdeviceIndex` → remote host | Enforces HTTPS and `.db.sha256` verification by default |
| `IdeviceWeb` LAN security | LAN clients → Kestrel | Binds strictly to selected adapter IP + `127.0.0.1` (not `0.0.0.0`); private-LAN IP & Host checks; random 6-digit PIN, lockout & CSRF for write actions; scoped firewall rules (`private,domain`, `localsubnet`, folder hash) |

### 6.3 Headless & Self-Check Entry Points

- `SHSHChecker.exe --pipe`: read-only single-line UTF-8 JSON (`schema: 1`, no UI, no disk writes) for scripting and diagnostics.
- `IdeviceWeb.exe --self-check` & `SHSHChecker.exe --self-check`: headless smoke checks for automated packaging verification.

---

<a id="storage-limits"></a>
## 7. Storage Layout & Known Limits

- **Directory layout** (under `<program dir>` in portable mode, `<LocalState>` in MSIX): `library\` (default IPA scan root), `data\` (`library.db`, `icons.db`, `startup-prefs.ini`, `groups.json`, `deviceicons\`, `tmp\`, `indexer.json`, `updater.json`), `index\index.db`, `cydownload\` (`archive.db`, `pool\objects\<sha256>.deb`), `web\` (settings & isolated RSA-2048 Root CA `certs\`), and `logs\` (7-day archive retention).
- **Known technical limits**:
  - `This Device` lists user-installed apps only (system apps omitted).
  - Architecture mismatches are not blocked; overwrite installs recreate the app container and wipe prior sandbox data.
  - `CyDownloadRefresh` does not push `.deb` files directly via AFC/SSH (use `AutoInstall` export or `IdeviceWeb /repo`).
  - `IdeviceWeb` `/repo` emits `Release` (with `Date:`) without GPG `Release.gpg` signatures; HTTP mode is unencrypted—**do not expose it to the public internet**.
- **License**: Application code (`1.1.0+`) uses **PolyForm Noncommercial License 1.0.0** ([LICENSE](LICENSE)); third-party notices live in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and `LICENSES\`.
