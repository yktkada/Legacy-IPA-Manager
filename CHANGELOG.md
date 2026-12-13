# Changelog / 更新日志

All notable user-facing changes after **v1.1.0** are documented in this file.  
本文件记录 **v1.1.0** 之后所有面向用户与贡献者的主要变更。

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).  
For **v1.1.0** release notes, see [GitHub Releases (v1.1.0)](https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.1.0)（v1.1.0 发布说明请见 [GitHub Releases (v1.1.0)](https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.1.0)）。

---

## [1.3.0] - 2026-12-13

[简体中文](#130-zh) | [English](#130-english)

<a id="130-zh"></a>
### 简体中文

本更新带来了多项重要的新功能，同时包含大量性能优化，bug修复与其他改进。此版本将主程序扩展为完整的伴生工具套件——新增离线 Cydia `.deb` 管理、SHSH 备份查询、局域网 Web/OTA 服务与独立更新检查工具，同时完成 10 万行级资料库全量性能专项优化、单文件 SQLite 图标库迁移以及全套件安全与稳定性加固。

#### 新增（Added）
- **`CyDownloadRefresh.exe`（离线 Cydia 源与 `.deb` 管理器）**：新增离线 Cydia APT 软件源浏览、Debian 依赖闭包求解、内容寻址 `.deb` 下载池、整源批量下载、自定义分组与 `AutoInstall` 拓扑导出工具，可从主界面工具栏直接打开。
- **`SHSHChecker.exe`（SHSH 备份查询伴侣）**：新增独立 SHSH 查询窗口，支持从主程序工具栏带入当前选中设备的机型、架构与 ECID 自动查询，同时提供无头 `--pipe` JSON 输出模式。
- **`IdeviceWeb.exe`（局域网 Web 与 OTA 伴侣）**：新增局域网 Web 服务，支持只读 IPA 资料库浏览与 `itms-services://` OTA 无线安装、局域网 Cydia APT 源 `/repo`，以及受 PIN 与 CSRF 保护的 `/remote` 远程调用 `IdeviceIndex` 下载；支持按目录隔离的局域网防火墙放行与退出清理。
- **`IdeviceUpdater.exe`（独立更新检查组件）**：为便携版/非商店版新增按需启动、空闲自退的 GitHub Releases 更新检查与配置窗口（Microsoft Store MSIX 打包版自动禁用站外自更新）。
- **全套件共享基础设施**：抽离 `IdeviceShared.Core` 与 `IdeviceShared.Wpf` 共享类库并统一伴生进程启动器与 CLI 约定，全套件共用 Fluent/经典实时主题切换、中英双语资源与 `<程序目录>\data` / `logs` 便携隔离。

#### 性能与存储优化（Performance & Storage）
- **10 万行级资料库与两阶段渐进上屏**：资料库超过 500 行时启动先快速渲染前 200 行首屏，同时在后台预构建全量行并以 3 ms 时间片渐进接管，消除 `DataGrid` 全表 `Reset` 引起的闪断卡顿。
- **单文件 SQLite 图标库（`data\icons.db`）**：将海量散列图标小文件迁移至单文件 `IconBlobStore` SQLite 数据库（支持带近期写入保护的手动清理未引用图标），配合字节上限 LRU 内存缓存与视口外自动释放，大幅降低目录文件数与拖动滚动条时的内存/CPU 占用。
- **响应速度与维护优化**：新增自适应搜索防抖、无整表重载的增量差分刷新、空闲期控件预热、轻量级启动偏好缓存 `data\startup-prefs.ini` 以及 7 天过期归档日志自动清理。

#### 安全与稳定性（Security & Reliability）
- **`IdeviceIndex` 索引校验与密钥隔离**：远程索引更新默认强制要求 HTTPS 与 `.db.sha256` 校验（导入窗口保留显式选项供兼容旧版 HTTP 或未签名库），并将 `aria2c` RPC 密钥改由独立配置文件传递，不再暴露在进程命令行参数中。
- **`IdeviceWeb` 局域网安全防护**：为只读资料库与 OTA 页面增加明文 HTTP 风险提示及可选只读 PIN 开关（保护 `/library*` 与 `/remote*`，同时保留 Cydia APT `/repo*` 匿名访问），为 `/remote` 登录加入 CSRF 校验、失败记录表上限控制、`/healthz` 限制仅本机回环可访问（外部监控请改用 TCP 端口探测）以及显式扫描根目录校验。
- **解析器、网络客户端与生命周期加固**：为离线 IPA 解析的 Mach-O Fat 头数量设置安全上限，禁用 SHSH 查询 HTTP 客户端自动重定向（GET 请求在同源 + HTTPS 下最多手动跟随 2 跳），为延迟 `quick_check` 失败补全自动备份损坏库与重建闭环，修复单实例、队列取消、原子写盘及后台保存设置异常重复上报等问题。

#### 打包发布（Packaging）
- **新版 `.tar.zst` 发布套件**：`Legacy-IPA-Manager-1.3.0.tar.zst` 与 `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst` 现完整打包全部桌面主/伴生程序（含 `IdeviceUpdater.exe`）、`IdeviceShared.Core.dll` / `IdeviceShared.Wpf.dll`、辅助进程、双语资源与 UTF-8 `SHA256SUMS.txt`。

---

<a id="130-english"></a>
### English

This update brings several major new features, along with extensive performance optimizations, bug fixes, and other improvements. It expands Legacy IPA Manager into a complete companion suite with offline Cydia `.deb` management, SHSH blob lookup, a local LAN Web/OTA server, and an opt-in standalone update checker, alongside a full 100k-row performance overhaul, single-file SQLite icon storage, and broad security/reliability hardening.

#### Added
- **`CyDownloadRefresh.exe` (Offline Cydia Repo & `.deb` Manager)**: Added a dedicated Cydia APT repository browser (`Browse` / `Library` / `Queue` / `Sources`), Debian dependency closure resolver, content-addressed `.deb` download pool, batch whole-repo archive downloader, custom user groups, and `AutoInstall` topological exporter; launchable directly from the main toolbar.
- **`SHSHChecker.exe` (SHSH Blob Lookup Companion)**: Added standalone SHSH lookup integrated into the `IdeviceGui` toolbar, prefilling the selected device's model, architecture, and ECID to query blobs automatically, plus a headless `--pipe` JSON mode.
- **`IdeviceWeb.exe` (LAN Web & OTA Companion)**: Added a local Web server for read-only IPA library browsing and `itms-services://` OTA installs (`/library`, `/ota/request`), local Cydia APT `/repo` serving, and PIN + CSRF-protected `/remote` download triggers routed to `IdeviceIndex`, with opt-in per-directory Windows Firewall rules and safe window-close cleanup.
- **`IdeviceUpdater.exe` (Standalone Update Checker)**: Added an on-demand update checker & settings companion for portable/non-Store builds (auto-exits when idle; automatically disabled in Microsoft Store MSIX builds).
- **Unified Companion Infrastructure**: Extracted `IdeviceShared.Core` and `IdeviceShared.Wpf` shared libraries plus unified satellite launching and CLI contracts across all desktop companions, sharing Fluent/Classic live theme switching, dual-language (`en` / `zh-CN`) localization, and portable `<program dir>\data` & `logs` isolation.

#### Performance & Storage
- **100k-Row Library & Two-Stage Progressive Startup**: Libraries over 500 rows now render an initial 200-row first screen immediately while pre-building the full list off the UI thread and taking over progressively via 3 ms time-sliced `Replace`/`Add` batches without `DataGrid` `Reset` teardown stalls.
- **Single-File SQLite Icon Store (`data\icons.db`)**: Replaced tens of thousands of loose icon files with a single SQLite blob store (`IconBlobStore`) featuring manual unreferenced-icon cleanup with recent-write protection, paired with a byte-bounded LRU memory cache and automatic off-viewport icon release.
- **Responsive Scrolling, Search & Startup**: Added adaptive search debouncing, incremental delta library updates without full reloads, idle-time control warmup, lightweight `data\startup-prefs.ini` startup preference caching, and automatic 7-day retention cleanup for archived logs.

#### Security & Reliability
- **`IdeviceIndex` Safer Updates & Secrets Isolation**: Enforced HTTPS and `.db.sha256` verification by default for remote index updates (with explicit opt-in toggles in the import dialog for legacy HTTP or unverified databases), and moved `aria2c` RPC secrets out of process command-line arguments into an isolated config file.
- **`IdeviceWeb` LAN Safety & Access Controls**: Added an explicit plaintext HTTP warning banner plus an optional read-only PIN switch for library & remote routes (keeping anonymous Cydia APT `/repo` access intact), CSRF enforcement on `/remote` sign-in, bounded failed-login tracking, `/healthz` restricted to loopback only (use TCP port probing for external monitoring), and validated explicit scan-root configuration.
- **Parser, Client & Lifecycle Hardening**: Capped Mach-O fat binary header counts during offline IPA parsing, disabled HTTP auto-redirects on SHSH lookup clients (with bounded same-origin HTTPS GET redirects up to 2 hops), added automatic corrupt-DB backup & rebuild on deferred `quick_check` failure, tightened single-instance locking, queue cancellation, and atomic persistence, and eliminated duplicate error reporting on background settings saves.

#### Packaging
- **Updated `.tar.zst` Bundles**: Release archives (`Legacy-IPA-Manager-1.3.0.tar.zst` and `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst`) now bundle all desktop executables (`IdeviceGui`, `IdeviceIndex`, `CyDownloadRefresh`, `SHSHChecker`, `IdeviceWeb`, `IdeviceUpdater`), `IdeviceShared.Core.dll` / `IdeviceShared.Wpf.dll`, `AfcHelper.exe`, `IdeviceIconHelper.exe`, localized resources, and UTF-8 `SHA256SUMS.txt`.

---

## [1.2.1] - 2026-12-01

[English](#121-english) | [简体中文](#121-zh)

<a id="121-english"></a>
### English

This update includes performance optimizations, reliability improvements, and other enhancements.

#### Added
- **Microsoft Store Compatibility**: Added Store-compatible storage isolation while keeping the standalone portable version strictly inside the program folder.
- **Layered Device Tab Progress & Queue Stages**: Added layered progress display on device tabs, clearer queue stages (Transferring / Extracting / Installing), and unified single-key shortcuts for multi-selection and context menus.

#### Performance
- **Instant Index Search & Sorting (`IdeviceIndex`)**: Accelerated search and sorting across 200,000+ index entries, with smoother typing (60 ms debounce and pausing intermediate filtering during Chinese/IME composition).
- **Responsive Large-Library Sorting (`IdeviceGui`)**: Moved filtering, grouping, and sorting for large libraries (> 2,000 IPAs) to the background so the window stays responsive, while keeping column sort arrows accurate.

#### Fixed
- **Index Refresh & Dialog Polish**: Improved automatic refresh detection after index updates and fixed minor dialog layout details.

#### Docs & Downloads
- **Updated User Guides & Screenshots**: Refreshed [USER-GUIDE.md](USER-GUIDE.md) and [使用指南.md](使用指南.md) with new screenshots of both `IdeviceGui` and `IdeviceIndex`.
- **Smaller `.tar.zst` Downloads**: Switched release archives to `.tar.zst` in two options: `Legacy-IPA-Manager-1.2.1.tar.zst` (Recommended, requires .NET 10 Desktop Runtime) and `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst` (includes .NET 10 runtime).

---

<a id="121-zh"></a>
### 简体中文

本更新包含性能优化、可靠性改善与其他改进。

#### 新增（Added）
- **Microsoft Store 兼容**：支持微软商店打包的目录隔离；独立便携版仍严格将数据、缓存与日志保留在程序目录内。
- **设备页签叠层进度与队列阶段**：精细化设备页签上的队列进度显示，细化「传输中 / 解压中 / 安装中」阶段状态，并统一多选与右键菜单单字母快捷键。

#### 性能（Performance）
- **`IdeviceIndex` 搜索与排序大幅提速**：即使在 20 万行以上索引下也能快速搜索与排序，支持 60 ms 输入防抖并在中文输入法打字期间跳过中间过滤，输入更跟手。
- **大资料库筛选排序不卡顿（`IdeviceGui`）**：超过 2,000 个 IPA 的筛选、同 BundleId 分组与排序移至后台处理，同时修复排序后列头箭头丢失的问题。

#### 修复（Fixed）
- **索引刷新与窗口细节修复**：优化索引更新后的自动重载判断，并修复若干设置与许可窗口显示细节。

#### 文档与下载（Docs & Downloads）
- **新版使用指南与界面截图**：更新 [USER-GUIDE.md](USER-GUIDE.md) 与 [使用指南.md](使用指南.md)，补充主程序与 `IdeviceIndex` 界面截图。
- **更小体积的 `.tar.zst` 发布包**：提供两个版本供下载——`Legacy-IPA-Manager-1.2.1.tar.zst`（框架依赖，推荐，需 .NET 10 Desktop Runtime）与 `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst`（自带 .NET 10 运行时，解压即用）。

---

## [1.2.0] - 2026-11-29

[English](#120-english) | [简体中文](#120-zh)

<a id="120-english"></a>
### English

#### Added
- **Fluent UI & Live Appearance Switching**: Added Fluent (`ThemeMode=System`, Win11 Mica) and Classic Legacy dual themes, Light/Dark/System mode, accent color presets, and click-spring toggle with live in-place switching in both `IdeviceGui` and `IdeviceIndex` (only language changes still require a restart). See [USER-GUIDE.md](USER-GUIDE.md).
- **Queue Transfer Progress & Pulse**: Added a shared per-item transfer progress bar and pulse animation in the device queue.
- **Empty Library Hint**: Added a dedicated empty-library overlay prompting users to click the Add Folder icon to add a scan root.
- **Corrupted Database Auto-Recovery**: Added `PRAGMA quick_check(1)` validation on startup; corrupted `library.db` files are automatically backed up as `*.corrupt.<timestamp>` and recreated cleanly with status-bar notification. See [USER-GUIDE.md](USER-GUIDE.md).
- **Shared License Dialog & Consolidated `LICENSES/`**: Added a shared bilingual `LicenseDialogWindow` linked from both About tabs, and consolidated all third-party license/source notices into `toolkit/LICENSES/` (copied alongside `LICENSE` and `THIRD_PARTY_NOTICES.md`). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- **Public Index JSON Schema & Examples**: Added formal JSON format documentation and placeholder examples for third-party `IdeviceIndex` integration. See [docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md) and [examples/index/](examples/index/).

#### Changed
- **Unified About Tabs**: Aligned both `IdeviceGui` and `IdeviceIndex` About pages under the **Legacy IPA Manager** branding (`1.2.0`) with inline hyperlinks for PolyForm Noncommercial 1.0.0, third-party licenses, and opening `IdeviceIndex`.
- **Single-Architecture `win-x64` Build**: Locked build and output layout to `win-x64` (`Directory.Build.props`).
- **Documentation Sync**: Updated [USER-GUIDE.md](USER-GUIDE.md) and [使用指南.md](使用指南.md) to reflect live theme switching, DB auto-recovery, `LICENSES/`, and the public index schema.

#### Performance
- **DataGrid Scroll & Icon Loading**: Optimized virtualized `DataGrid` scroll paths, icon decoding/throttled drag-loading (`Icons.LoadWhileDragging`), `IpaScanner` incremental scanning, and visible-window-first theme refresh across `IdeviceGui` and `IdeviceIndex`.

#### Fixed
- **Startup UAC & Folder Reveal (`0xc0000142`)**: Removed unnecessary startup UAC trigger, fixed Explorer folder reveal (`ShellFolderOpener.RevealAsync` / `SystemDirectory` for `notepad.exe`) to prevent `0xc0000142` caused by bundled DLLs, and fixed selected-row text contrast.
- **Queue, Import & UI Edge Cases**: Fixed `QueueProgressRatio` Freezable binding, `SettingsWindow` OK close behavior, group dropdown manage action, and startup/import/scan identity edge cases.
- **Security & Test Boundaries**: Disabled `IDEVICEGUI_DATA` / `IDEVICEINDEX_DATA` environment overrides in Release builds unless `--allow-test-data-dir` is passed, and hardened `aria2` download/path validation.

---

<a id="120-zh"></a>
### 简体中文

#### 新增（Added）
- **Fluent UI 与主题实时切换**：为 `IdeviceGui` 与 `IdeviceIndex` 引入 Fluent（`ThemeMode=System`、Win11 Mica）与经典双套主题、浅色/深色/跟随系统模式、强调色与点击缩放开关，支持免重启实时生效（仅切换界面语言仍需重启）。详见 [使用指南.md](使用指南.md)。
- **队列传输进度条**：为设备队列项新增共享的传输进度条与脉冲动画。
- **空资料库引导提示**：资料库为空时显示居中提示，引导点击添加文件夹图标添加扫描根目录。
- **损坏数据库自动恢复**：启动时执行 `PRAGMA quick_check(1)` 检测；若 `library.db` 损坏，自动备份为 `*.corrupt.<时间戳>` 并重建新库，同时在状态栏提示。详见 [使用指南.md](使用指南.md)。
- **共享许可弹窗与 `LICENSES/` 归档**：新增跟随界面语言与实时主题的共享二级许可弹窗 `LicenseDialogWindow`，并将全部第三方许可与源码声明归档至 `toolkit/LICENSES/`（随 `LICENSE` 与 `THIRD_PARTY_NOTICES.md` 一同分发）。详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
- **公开索引 JSON 规范与示例**：新增供第三方接入 `IdeviceIndex` 的 JSON 格式规范与占位符示例文件。详见 [docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md) 与 [examples/index/](examples/index/)。

#### 变更（Changed）
- **双端「关于」页面统一**：主程序与 `IdeviceIndex`「关于」页统一为 **Legacy IPA Manager**（`1.2.0`），内嵌 PolyForm Noncommercial 1.0.0、第三方许可与打开 IPA 索引的超链接。
- **锁定 `win-x64` 构建输出**：通过 `Directory.Build.props` 统一锁定 `win-x64` 运行时与输出路径。
- **文档同步**：更新 [使用指南.md](使用指南.md) 与 [USER-GUIDE.md](USER-GUIDE.md)，移除过时重启/根目录许可描述并补充新特性说明。

#### 性能优化（Performance）
- **列表滚动与图标热路径**：优化 `DataGrid` 虚拟化滚动、图标拖拽节流加载（`Icons.LoadWhileDragging`）、`IpaScanner` 增量扫描路径，以及双端主题切换时的可视区优先刷新。

#### 修复（Fixed）
- **启动 UAC 与打开目录报错（`0xc0000142`）**：移除不必要的启动 UAC 触发；修复在程序目录下直接拉起资源管理器/记事本导致的 `0xc0000142`（改用 `ShellFolderOpener.RevealAsync` 与 `SystemDirectory`）；修复选中行文字对比度问题。
- **队列、导入与窗口边界**：修复 `QueueProgressRatio` Freezable 绑定、`SettingsWindow` 确定关闭逻辑、分组下拉管理动作及启动/导入/扫描文件身份边界问题。
- **安全与环境变量边界**：Release 构建默认禁用 `IDEVICEGUI_DATA` / `IDEVICEINDEX_DATA` 覆盖（除非显式传入 `--allow-test-data-dir`），并加固 `aria2` 下载与路径校验。
