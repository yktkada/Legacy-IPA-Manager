# Legacy IPA Manager Release

IPA library manager, compatibility analyzer, and multi-device installer for legacy iOS devices on Windows.

## v1.3.0

### English

This release expands Legacy IPA Manager into a complete desktop suite with offline Cydia `.deb` management, SHSH blob lookup, a local LAN Web/OTA server, and an opt-in standalone update checker, alongside a full 100k-row performance overhaul, single-file SQLite icon storage, and broad security/reliability hardening.

#### Highlights
- **New Companion Suite**: Added **`CyDownloadRefresh.exe`** (offline Cydia APT browser, Debian dependency resolver & `.deb` downloader), **`SHSHChecker.exe`** (prefilled SHSH blob lookup + `--pipe` JSON mode), **`IdeviceWeb.exe`** (LAN read-only library/OTA server, local `/repo`, and `/remote` trigger), and **`IdeviceUpdater.exe`** (on-demand GitHub Releases update checker; disabled in MSIX Store builds).
- **100k-Row Performance & Single-File `icons.db`**: Added two-stage progressive startup rendering (immediate 200-row first screen + 3 ms time-sliced background takeover without `Reset` stalls), migrated loose icon files into single-file SQLite `data\icons.db` with byte-bounded LRU memory caching and off-viewport release, plus adaptive search debounce, incremental delta updates, idle control warmup, `data\startup-prefs.ini` startup caching, and 7-day log cleanup.
- **Safer Remote Updates & LAN Controls**: Enforced HTTPS + `.db.sha256` index verification by default in `IdeviceIndex`, isolated `aria2c` RPC secrets into config files, and added plaintext HTTP notices, optional read-only PIN gating, CSRF protection on `/remote`, and isolated LAN firewall rules in `IdeviceWeb`.
- **Stability, Shared Architecture & Portability**: Extracted `IdeviceShared.Core` / `IdeviceShared.Wpf`, capped Mach-O fat header counts during IPA parsing, disabled HTTP auto-redirects on SHSH clients, added automatic corrupt-DB backup & rebuild on deferred `quick_check` failure, unified Fluent/Classic live theme switching and portable storage across all tools, and switched `SHA256SUMS.txt` to UTF-8.
- **Updated `.tar.zst` Downloads**:
  - `Legacy-IPA-Manager-1.3.0.tar.zst` — **Recommended** (requires .NET 10 Desktop Runtime)
  - `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst` — Self-contained (includes .NET 10 runtime)

- **Full Changelog**: [CHANGELOG.md](CHANGELOG.md)
- **User Guide**: [USER-GUIDE.md](USER-GUIDE.md)

### 简体中文

此版本将 Legacy IPA Manager 扩展为完整的伴生工具套件——新增离线 Cydia `.deb` 管理、SHSH 备份查询、局域网 Web/OTA 服务与独立更新检查工具，同时完成 10 万行级资料库性能专项优化、单文件 SQLite 图标库迁移以及全套件安全与稳定性加固。

#### 更新亮点
- **全新伴生工具套件**：新增 **`CyDownloadRefresh.exe`**（离线 Cydia 源浏览、Debian 依赖解析与 `.deb` 下载）、**`SHSHChecker.exe`**（带入当前设备自动查 SHSH 与 `--pipe` JSON 模式）、**`IdeviceWeb.exe`**（局域网只读资料库/OTA 安装、本地 `/repo` 与远程下载 `/remote`）及 **`IdeviceUpdater.exe`**（按需更新检查组件，MSIX 商店版自动禁用）。
- **10 万行级性能优化与单文件 `icons.db`**：新增两阶段渐进启动上屏（>500 行先 200 行首屏 + 3 ms 时间片后台无缝接管，消除 `Reset` 卡顿），将海量散列图标小文件迁移至单文件 SQLite `data\icons.db`（配合字节上限 LRU 内存缓存与视口外释放），并新增自适应搜索防抖、增量差分刷新、空闲控件预热、`data\startup-prefs.ini` 启动缓存与 7 天历史日志自动清理。
- **远程索引与局域网安全加固**：`IdeviceIndex` 远程更新默认强制 HTTPS 与 `.db.sha256` 校验并隔离 `aria2c` RPC 密钥；`IdeviceWeb` 新增明文 HTTP 风险提示、只读 PIN 可选开关、`/remote` CSRF 防护以及按目录隔离的防火墙放行。
- **架构共享与稳定性提升**：抽离 `IdeviceShared.Core` / `IdeviceShared.Wpf` 共享类库，限制离线 IPA 解析 Mach-O Fat 头数量，禁用 SHSH HTTP 客户端自动重定向，为延迟 `quick_check` 失败补全自动备份损坏库与重建闭环，统一全套件 Fluent/经典实时主题与便携隔离，并将 `SHA256SUMS.txt` 统一为 UTF-8 编码。
- **双版本 `.tar.zst` 下载**：
  - `Legacy-IPA-Manager-1.3.0.tar.zst` — 框架依赖版（**推荐**，需安装 .NET 10 Desktop Runtime）
  - `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst` — 独立包含依赖版（内置 .NET 10 运行时，解压即用）

- **完整更新日志**：[CHANGELOG.md](CHANGELOG.md)
- **使用指南**：[使用指南.md](使用指南.md)

---

## v1.2.1

### English

This release brings much faster search and sorting for large libraries and 200k-row indexes, refined device tab progress, Microsoft Store compatibility, updated bilingual guides with screenshots, and smaller `.tar.zst` downloads.

This update includes performance optimizations, reliability improvements, and other enhancements.

#### Highlights
- **Much Faster Search & Large-Library Sorting**: `IdeviceIndex` now searches and sorts 200,000+ entries smoothly with 60 ms typing debounce and IME composition support; `IdeviceGui` processes large-library (> 2,000 IPAs) filtering, grouping, and sorting in the background without freezing the UI.
- **Refined Queue Stages & Shortcuts**: Added layered progress display on device tabs, clearer `Transferring` / `Extracting` / `Installing` stages, and unified single-key shortcuts for multi-selection and context menus.
- **Microsoft Store Compatible**: Ready for Store packaging while keeping the portable version strictly inside the program folder.
- **Updated User Guides & Screenshots**: Refreshed [USER-GUIDE.md](USER-GUIDE.md) and [使用指南.md](使用指南.md) with new screenshots.
- **Smaller `.tar.zst` Downloads**:
  - `Legacy-IPA-Manager-1.2.1.tar.zst` — **Recommended** (requires .NET 10 Desktop Runtime)
  - `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst` — Self-contained (includes .NET 10 runtime)

- **Full Changelog**: [CHANGELOG.md](CHANGELOG.md)
- **User Guide**: [USER-GUIDE.md](USER-GUIDE.md)

### 简体中文

此版本大幅提升了大资料库与 20 万行索引的搜索排序流畅度，改进了设备页签进度显示与快捷键体验，补全了微软商店兼容适配与新版使用指南截图，并改用体积更小的 `.tar.zst` 发布包。

本更新包含性能优化、可靠性改善与其他改进。

#### 更新亮点
- **搜索与大列表排序明显提速**：`IdeviceIndex` 在 20 万行以上索引下依然流畅响应，支持 60 ms 输入防抖并在中文输入法打字期间不触发多余卡顿；主程序 `IdeviceGui` 将超过 2,000 行的筛选、同 ID 分组与排序移至后台处理并修复列头排序箭头。
- **队列进度与快捷键体验提升**：设备页签新增叠层进度显示，细化「传输中 / 解压中 / 安装中」阶段状态，并统一多选与右键菜单单字母快捷键。
- **Microsoft Store 兼容**：支持商店安装模式下的目录隔离，便携版继续保持零用户目录写入。
- **新版双语指南与截图**：更新 [使用指南.md](使用指南.md) 与 [USER-GUIDE.md](USER-GUIDE.md)，补充主程序与 `IdeviceIndex` 界面截图。
- **更小体积的双版本下载**：
  - `Legacy-IPA-Manager-1.2.1.tar.zst` — 框架依赖版（**推荐**，需安装 .NET 10 Desktop Runtime）
  - `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst` — 独立包含依赖版（内置 .NET 10 运行时，解压即用）

- **完整更新日志**：[CHANGELOG.md](CHANGELOG.md)
- **使用指南**：[使用指南.md](使用指南.md)

---

## v1.2.0

### English

This release introduces a brand-new **Fluent** visual style, along with numerous bug fixes, performance optimizations, and feature improvements.

#### Highlights
- **Fluent Visual Style & Live Theme Switching**: Added the Fluent theme (with Windows 11 Mica) alongside Classic mode, Light/Dark/System appearance, accent color presets, and click-spring feedback—all switching live without restarting (only language changes require a restart).
- **Smoother Scrolling & Queue Progress**: Improved large-list scrolling and icon loading smoothness across both `IdeviceGui` and `IdeviceIndex`, and added a live transfer progress bar with pulse animation for queued items.
- **Reliability & Startup Fixes**: Added automatic backup and recovery for corrupted library databases, removed unnecessary startup UAC prompts, and fixed `0xc0000142` errors when opening folders or license files.
- **Open Index Schema & Unified Licensing**: Added public JSON index format documentation ([docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md)) and examples ([examples/index/](examples/index/)), unified both About pages, and consolidated third-party notices into `LICENSES/` ([THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).

- **Full Changelog**: [CHANGELOG.md](CHANGELOG.md)
- **User Guide**: [USER-GUIDE.md](USER-GUIDE.md)

### 简体中文

此版本带来了全新的 **Fluent** 视觉风格，并包含大量 Bug 修复、性能优化与功能改进。

#### 更新亮点
- **全新 Fluent 视觉风格与实时换肤**：新增 Fluent 主题（支持 Windows 11 Mica）与经典主题切换，支持浅色/深色/跟随系统、强调色预设与点击缩放反馈，修改后立即生效（仅切换界面语言需重启）。
- **大列表滚动优化与队列进度条**：优化 `IdeviceGui` 与 `IdeviceIndex` 大型列表的滚动与图标加载流畅度，并为设备队列新增实时传输进度条与脉冲动画。
- **稳定性与启动体验修复**：新增损坏资料库自动备份与重建恢复、移除不必要的启动 UAC 弹窗，并修复打开目录或许可文件时偶发 `0xc0000142` 的问题。
- **开放索引规范与许可归档**：提供第三方索引接入 JSON 规范（[docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md)）与示例（[examples/index/](examples/index/)），统一双端「关于」页面并归档第三方许可至 `LICENSES/`（[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)）。

- **完整更新日志**：[CHANGELOG.md](CHANGELOG.md)
- **使用指南**：[使用指南.md](使用指南.md)

---

## v1.1.0

### Highlights
- **Unified Bilingual Application (`Strings.resx`)**: Merged the former separate English and Chinese source trees into a single bilingual build (`System` / `Simplified Chinese` / `English`, switchable live in `Settings -> Layout`).
- **Companion Offline Index & Downloader (`IdeviceIndex.exe`)**:
  - Browse massive offline IPA indexes (`200,000+` row virtualized grid or optional 500-row paging) with BundleId grouping, advanced multi-condition filtering, `93`-version iOS catalog quick filter, and remote `Index.UpdateUrl` sync.
  - Built-in `aria2c` (1.37.0) download engine with 4-step SHA-256 verification, resume support, ZIP validation, proxy modes (`system` / `manual` / `none`), strict write-boundary protection, and automatic named-pipe import (`IdeviceGui.Import.v1`) into the main library.
- **Unified Bottom Status Bar & Read-Only History**:
  - Always-visible bilingual status bar with 6-second sticky error protection, hover summary of the latest 5 notices, and a left-side `History (N)` read-only popup (newest first, up to 50 entries).
  - Automatic promotion of silent background/filesystem errors and off-UI drive reachability probing with circuit-breaker throttling when library drives disconnect.
- **UI & Out-of-the-Box Experience Polish**:
  - Log panel hidden by default for a cleaner two-column startup layout (toggleable anytime via the toolbar button or `Ctrl+L`).
  - Refined no-device states (hiding empty device tabs and `More` menu, disabling device-only actions, fallback queue header/suspend label, and two-state empty-queue guidance), fixed default group selection (`All`), and unified `24 px` toolbar control heights/spacing.
  - Added **0–9 / A–Z / #** Pinyin jump bar, left-gutter single-key shortcut badges (`Ctrl+Alt+<Key>`), per-device library scroll memory, live closing-step progress in the window title bar, and `WM_DEVICECHANGE` USB event detection with adaptive polling.
- **New Dual-Tier Application Icons**:
  - S-tier icons (`app.ico`) for desktop, taskbar, and Alt+Tab; L-tier icons (`icon_large.png` / `assets/`) for About dialogs, README, and User Guides (custom artwork created by the project owner with Gemini and ChatGPT).
- **License Update (`1.1.0+`)**:
  - First-party source code and custom assets starting with **v1.1.0** are licensed under the **PolyForm Noncommercial License 1.0.0** (`LICENSE`). Prior releases (`v1.0.0` / `v1.0.1`) remain `GPL-3.0-only`. Bundled `toolkit/` (`ideviceinstaller.exe`, `aria2c.exe`, `libimobiledevice`, etc.) and `third_party/` keep their original GPL-2.0 / LGPL-2.1 / permissive licenses (`THIRD_PARTY_NOTICES.md`).

### Supported Devices & Scope
- **Tested Hardware**: iPhone 4 (iOS 4.1), iPad 2 (iOS 6.1.3), iPhone 4S (iOS 7.1.1), iPhone 5 (iOS 8.1.2), iPod touch 5 (iOS 8.4.1)
- **iOS Scope**: iOS 4 / 6 / 7 / 8 and iPad verified; iOS 9 / 10 untested
- **Requirement**: Windows 10/11 (x64), .NET 10 Desktop Runtime, Apple iTunes (for Apple Mobile Device Service), jailbroken device with AppSync Unified

### Package Contents
- `Legacy-IPA-Manager-Windows.zip` — Unified English / Simplified Chinese build including `IdeviceGui.exe`, `IdeviceIndex.exe`, `AfcHelper.exe`, `IdeviceIconHelper.exe`, bundled `idevice` + `aria2c` toolkit, license texts, User Guides, and `SHA256SUMS.txt`.
- Note: No IPA files or `index.db` are bundled with the release.

### Notes
- Unofficial third-party tool. Not affiliated with Apple Inc.
- Use only with software you are legally allowed to use.
