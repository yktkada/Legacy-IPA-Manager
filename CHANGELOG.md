# Changelog / 更新日志

All notable user-facing changes after **v1.1.0** are documented in this file.  
本文件记录 **v1.1.0** 之后所有面向用户与贡献者的主要变更。

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).  
For **v1.1.0** release notes, see [GitHub Releases (v1.1.0)](https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.1.0)（v1.1.0 发布说明请见 [GitHub Releases (v1.1.0)](https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.1.0)）。

---

## [1.4.0] - 2027-01-01

[简体中文](#140-zh) | [English](#140-english)

<a id="140-zh"></a>
### 简体中文

本更新对设备维护、批量备份与命令行体验作出了诸多改进。Legacy IPA Manager 现在不仅能管理本地 IPA 资料库和并发安装应用，还可以直接备份与恢复应用数据、浏览设备文件、一键打开设备 SSH 终端、在 CyDownload 中管理设备上的插件，并通过全新的统一命令行工具 `lim.exe` 完成自动化操作。同时，还进一步完善了筛选与统计操作、界面一致性、多语言文案以及大资料库响应速度，并支持安装了 iOS 3.1.3 或更新版本的旧设备。

**Legacy IPA Manager（主程序）**

- 新增应用数据备份与恢复功能，支持对已越狱设备上的第三方应用执行数据备份、恢复、全量备份和 IPA 提取
- 为「此设备」页签添加了只读文件浏览与导出视图，同时接入 AFC、AFC2 与 `house_arrest` 通道，可切换查看已安装应用或设备文件
- 为设备页签增添了右键菜单，内含多种实用功能；
- 为「更多设备信息」弹窗添加了设备环境检测按钮，可检测 AFC2、OpenSSH 与 AppSync 安装状态
- 识别和跳过不兼容的 iOS 1.x（Protocol v1）早期设备；
- 完善了「来源凭证」与「加密状态」的识别与显示，新增简洁模式架构展示；
- 支持自动高亮使用您的 Apple ID 购买的 App，您输入的 Apple ID 信息由 DPAPI 加密库保护；
- 设备应用页现在将显示更多信息，例如入库勾选状态与加密状态；
- 重做了快速筛选功能；
- 新增的「设置 → 统计」功能可查看各筛选维度下的库存数量与磁盘占用；
- 改进多选操作：`Ctrl` + 点击某项可自动进入多选模式并选中该项；为高危操作增添了保护，并移除向全部在线设备批量安装入口
- 重做底部进度条，优化大列表滚动时的预览与响应体验
- 新增 32 位设备架构兼容过滤，同时补齐 iOS 11+ `arm64` 判定与 iPhone 6 放宽 4 英寸开关
- 支持将设备已安装的应用一键导出为分组并整组安装
- 新增独立 `devices.db` 用来缓存设备容量与外壳颜色，设备页签现在会同步显示外壳色
- 为设备应用页添加了可排序的应用大小与数据大小列，并补齐空状态与图标占位
- 支持按住 `Alt` 显示快捷键徽标，新增页签拖拽排序、同包双击切换与横向滚动条开关
- 新增延迟滚动预览，拖动滚动条时会显示双行气泡，并可配置刷新间隔与速度阈值
- 移除了打开目录时的自动 UAC 提权，低完整性提示现在支持勾选不再显示

**CyDownload**

- 新增「设备」页签，可查看已安装插件、刷新并管理软件状态，并与主程序统一分组管理与列表体验
- 设备页签右键菜单新增一键打开独立 SSH 终端窗口功能
- 新增通过 USB SSH 自动引导安装 AFC2 的功能，并支持任意插件在 AFC2 与 SSH 通道间自动回退推送
- 支持现场打包生成用于旧版刷机越狱环境的 `sshdeb.tar` 集成包
- 将 Cydia Downloader 统一更名为 CyDownload
- 新增多源并行同步与切源缓存，依赖求解会优先选用官方源并支持版本约束回退
- 添加了自动下载、列表筛选、可配置双击动作与推送后动作

**`lim.exe`**

- 新增随主程序分发的统一命令行工具 `lim.exe`，覆盖设备、应用、资料库、插件、索引、备份与 SHSH 查询
- 支持 `--json` 结构化输出与中英双语提示，提供 dry-run 预览、批量操作、历史记录与进程内交互式会话 `lim shell`
- 同步了主程序与 CyDownload 的常用功能，新增分组管理、资料库维护、统计、多维筛选、Apple ID 加密库管理与插件分组导出

**IPA Browser、SHSH Checker、LAN Service 与 Update Checker**

- 精简窗口标题与工具提示，并统一了名称（`IPA Browser`、`SHSH Checker`、`LAN Service`、`Update Checker`）
- `IPA Browser` 优化分页跳转索引、查重容器预分配与增量导入等热点操作，完善了多选与滚动预览体验
- 为 `IPA Browser` 添加了差集刷新功能，并支持从主程序直接打开下载器
- 优化了 `LAN Service` 的索引与计数缓存，并完善远程下载联动

**通用与性能**

- 移除了旧版 Legacy 主题
- 全面精修了 7 个工程的双语文案
- 进一步优化加载、扫描、启动与图标访问，并改进了安全性
- 提供了 6 个无版本根目录启动壳，程序主体文件统一迁入 `bin` 目录
- 内置了 `usbmuxd` 组件，主程序启用 ReadyToRun 编译以加快启动
- 统一了浅色与深色 Fluent 主题的边框圆角、悬停选中按下对比度与滚动条样式
- 优化中文拼音排序预热、设备并行探测与两段式列表回读，提升首屏与批量入队响应速度
- 修复了多轮排查发现的崩溃、竞态、筛选往返、菜单定位、启动图解析与下载取消等问题
- 修复了部分 iTunes 下载包中购买账号无法读取的问题，并兼容更多元数据键名
- 为「我的账号」补齐了主题画刷映射，修复命中后来源列文字显示空白的问题
- 新增购买账号搜索与「购买账号状态」高级筛选，支持解析 FairPlay `sinf.user`（DSID）
- 为资料库右键菜单添加了「将此包账号添加为我的账号」入口，并在设置页新增手动与自动关联 DSID 管理
- 新增解析版本自动检测，升级后会对旧版本记录在后台按行断点补扫

---

<a id="140-english"></a>
### English

This update brings major improvements to device maintenance, batch backups, and command-line workflows. Beyond managing local IPA libraries and installing apps concurrently, Legacy IPA Manager now supports app data backup and restore, device file browsing, one-click SSH terminals, on-device package management in CyDownload, and automation via the new unified `lim.exe` command-line tool. It also refines filtering and statistics, UI consistency, bilingual copy, and large-library responsiveness, with support for legacy devices running iOS 3.1.3 or later.

**Legacy IPA Manager (Main App)**

- Added app data backup and restore for third-party apps on jailbroken devices, including backup, restore, full backup, and IPA extraction
- Added a read-only file browsing and export view inside the This Device tab with AFC, AFC2, and `house_arrest` support, letting you switch between installed apps and device files
- Added a context menu to device tabs with a range of handy actions
- Added an environment check button inside More Device Info to report AFC2, OpenSSH, and AppSync status
- Detects and skips incompatible early iOS 1.x (Protocol v1) devices
- Improved detection and display of Origin Credential and Encryption Status, and added compact architecture display
- Added automatic highlighting for apps purchased with your Apple ID, with entered Apple ID information protected by DPAPI encryption
- The device apps view now displays more details, including library checkmarks and encryption status
- Rebuilt the quick filter controls
- Added Settings → Statistics to view library item counts and disk usage across filter dimensions
- Improved multi-select (`Ctrl`+Click enters multi-select mode and selects the item), added extra safeguards for high-risk actions, and removed the batch install-to-all-online-devices entry
- Rebuilt the bottom progress bar and optimized scroll previews and responsiveness on large lists
- Added 32-bit device architecture compatibility filtering along with iOS 11+ `arm64` checks and a relaxed 4-inch toggle for iPhone 6
- Added one-click export of installed device apps into a group for whole-group installation
- Added a standalone `devices.db` to cache device capacity and enclosure color, which now displays on device tabs
- Added sortable app and data size columns on the device apps view, along with empty-state and icon placeholders
- Support holding `Alt` to show shortcut badges, and added drag-to-reorder tabs, double-click switching for same-bundle packages, and a horizontal scrollbar toggle
- Added deferred scroll previews with a two-line bubble while dragging, plus configurable interval and speed thresholds
- Removed automatic UAC elevation when opening folders, and low-integrity warnings now include a "don't show again" option

**CyDownload**

- Added a Device tab for inspecting and managing installed packages with shared styling and group management
- Added a one-click standalone SSH terminal entry in the device tab context menu
- Added USB SSH bootstrap support for installing AFC2 and automatic AFC2/SSH fallback when pushing packages
- Added on-the-fly `sshdeb.tar` packaging for legacy restore/jailbreak automation workflows
- Renamed Cydia Downloader to CyDownload
- Added parallel multi-source sync and source-switch caching; dependency resolution prioritizes official repos with version-constraint fallback
- Added automatic downloads, list filtering, configurable double-click actions, and post-push actions

**`lim.exe`**

- Added `lim.exe`, covering device, app, library, deb, index, backup, and SHSH workflows with shared headless cores
- Added `--json` output, bilingual messages, dry-run previews, batch actions, history tracking, and the interactive `lim shell` session
- Synced common features from the main app and CyDownload, adding group management, library maintenance, statistics, multi-dimensional filters, encrypted Apple ID vault management, and package group exports

**IPA Browser, SHSH Checker, LAN Service & Update Checker**

- Simplified window titles and tooltips and unified component names (`IPA Browser`, `SHSH Checker`, `LAN Service`, `Update Checker`)
- Optimized `IPA Browser` hot paths including pagination indexing, duplicate-check preallocation, and incremental imports, and improved multi-select and scroll previews
- Added delta refresh to `IPA Browser` and direct launch of the downloader from the main app
- Optimized `LAN Service` indexing and count caching and refined remote download integration

**Shared & Performance**

- Removed the legacy theme
- Refined bilingual copy across all 7 projects
- Further optimized loading, scanning, startup, and icon access, and improved security
- Added 6 unversioned root launcher stubs and moved program binaries into the `bin` folder
- Bundled `usbmuxd` and enabled ReadyToRun compilation on the main app for faster startup
- Unified border radii, hover/selection/pressed contrast, and scrollbar styling across Fluent Light and Dark themes
- Optimized Chinese pinyin sort warmup, parallel device probing, and two-stage list readback to speed up first screen rendering and batch enqueueing
- Fixed crashes, race conditions, filter round-trips, menu positioning, launch-image parsing, and download cancellation issues found across audits
- Fixed purchaser Apple ID reading on certain iTunes-downloaded IPAs and added compatibility for additional metadata keys
- Added the missing theme brush mapping for matched accounts, fixing blank text in the Origin column
- Added purchaser account search, a purchaser account status advanced filter, and FairPlay `sinf.user` (DSID) parsing
- Added an "Add Package Account to My Accounts" context menu item and manual/auto-linked DSID management in Settings
- Added parser version tracking to automatically rescan outdated library entries in the background with row-by-row resume

---

## [1.3.0] - 2026-12-13

[简体中文](#130-zh) | [English](#130-english)

<a id="130-zh"></a>
### 简体中文

本更新新增了多个配套工具，并在性能、稳定性与安全性方面作出了不少改进。软件现在包含离线 Cydia `.deb` 管理、SHSH 备份查询、局域网 Web/OTA 服务与独立更新检查工具，同时也对 10 万行级资料库的启动与滚动体验以及图标存储方式进行了优化。

**新增组件**

- 新增离线 Cydia 源与 `.deb` 管理工具 `CyDownloadRefresh.exe`，支持源浏览、依赖求解、批量下载、自定义分组与 `AutoInstall` 导出，可从主界面工具栏直接打开
- 新增独立 SHSH 备份查询工具 `SHSHChecker.exe`，可从主程序工具栏带入选中设备的机型、架构与 ECID 自动查询，也支持无头 `--pipe` JSON 输出
- 新增局域网 Web 与 OTA 工具 `IdeviceWeb.exe`，支持只读资料库浏览、`itms-services://` 无线安装、局域网 Cydia 源 `/repo` 以及受 PIN 与 CSRF 保护的 `/remote` 远程下载
- 为便携版新增按需启动的更新检查工具 `IdeviceUpdater.exe`，空闲时会自动退出，商店打包版自动禁用站外自更新
- 抽离了全套件共用的 `IdeviceShared.Core` 与 `IdeviceShared.Wpf` 基础库，统一主题切换、双语资源与 `<程序目录>\data` / `logs` 隔离

**性能与存储**

- 为超过 500 行的资料库启用了两阶段渐进加载，先渲染前 200 行首屏，再在后台预构建全量行并平滑接管
- 将海量散列图标小文件迁移至单文件 SQLite 图标库 `data\icons.db`，配合 LRU 内存缓存与视口外自动释放，减少磁盘文件数与滚动占用
- 新增自适应搜索防抖、增量差分刷新、空闲期控件预热、启动偏好缓存 `data\startup-prefs.ini` 与 7 天过期日志自动清理

**安全与稳定性**

- `IdeviceIndex` 远程索引更新现在默认强制要求 HTTPS 与 `.db.sha256` 校验，并将 `aria2c` RPC 密钥改由配置文件传递
- 为 `IdeviceWeb` 资料库与 OTA 页面增加了明文 HTTP 风险提示与可选 PIN 保护，保持 `/repo*` 匿名访问，并为 `/remote` 登录加入 CSRF 校验、失败限流与本机回环 `/healthz` 限制
- 完善了 IPA 解析边界校验与 SHSH 请求重定向限制，补齐数据库损坏自动备份与重建流程，并修复了单实例、队列取消、原子写盘及重复报错等问题

**打包发布**

- 新版 `.tar.zst` 发布包（`Legacy-IPA-Manager-1.3.0.tar.zst` 与 `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst`）现在包含全部桌面组件、共享库、辅助进程、双语资源与 `SHA256SUMS.txt`

---

<a id="130-english"></a>
### English

This update adds several companion tools along with improvements to performance, stability, and security. It introduces offline Cydia `.deb` management, SHSH blob lookup, a LAN Web/OTA server, and a standalone update checker, while optimizing startup, scrolling, and icon storage for 100k-row libraries.

**New Components**

- Added `CyDownloadRefresh.exe` for offline Cydia APT browsing, dependency resolution, batch downloading, custom groups, and `AutoInstall` export, launchable directly from the main toolbar
- Added standalone `SHSHChecker.exe`, which prefills the selected device's model, architecture, and ECID from the main toolbar and also provides headless `--pipe` JSON output
- Added `IdeviceWeb.exe` for read-only LAN library browsing, `itms-services://` wireless installs, local Cydia APT `/repo` serving, and PIN + CSRF-protected `/remote` download triggers
- Added the on-demand `IdeviceUpdater.exe` update checker for portable builds; it exits automatically when idle and is disabled in Microsoft Store MSIX packages
- Extracted shared `IdeviceShared.Core` and `IdeviceShared.Wpf` libraries to unify live theme switching, bilingual resources, and portable `<program dir>\data` & `logs` isolation

**Performance & Storage**

- Enabled two-stage progressive loading for libraries over 500 rows, rendering the first 200 rows immediately while building and adopting the full list in the background
- Migrated loose icon files into a single SQLite store at `data\icons.db`, paired with a byte-bounded LRU memory cache and off-viewport icon release
- Added adaptive search debouncing, incremental delta refreshes, idle-time control warmup, `data\startup-prefs.ini` caching, and automatic 7-day log cleanup

**Security & Stability**

- `IdeviceIndex` remote updates now enforce HTTPS and `.db.sha256` verification by default, and move `aria2c` RPC secrets into an isolated config file
- Added a plaintext HTTP warning and optional PIN switch for `IdeviceWeb` library and remote routes while keeping `/repo*` anonymous, plus CSRF protection, failed-login limits, and loopback-only `/healthz`
- Added stricter IPA parsing bounds and SHSH redirect limits, completed corrupt-database backup and rebuild recovery, and fixed single-instance, queue cancellation, atomic write, and duplicate error-reporting issues

**Packaging**

- Updated `.tar.zst` bundles (`Legacy-IPA-Manager-1.3.0.tar.zst` and `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst`) now include all desktop components, shared libraries, helper processes, localized resources, and `SHA256SUMS.txt`

---

## [1.2.1] - 2026-12-01

[简体中文](#121-zh) | [English](#121-english)

<a id="121-zh"></a>
### 简体中文

本更新主要改进了性能与稳定性，并完善了商店打包支持与文档说明。

**新增与改进**

- 新增 Microsoft Store 打包目录隔离，独立便携版仍将数据、缓存与日志保留在程序目录内
- 改进了设备页签上的叠层进度显示，细化传输中、解压中与安装中阶段状态，并统一多选与右键菜单的单字母快捷键

**性能与修复**

- 优化 `IdeviceIndex` 在 20 万行以上索引下的搜索与排序速度，加入 60 ms 输入防抖并在中文输入法打字期间跳过中间过滤
- 将超过 2,000 个 IPA 的资料库筛选、分组与排序移至后台，避免主界面卡顿，并修复排序后列头箭头丢失的问题
- 优化索引更新后的自动重载判断，修复若干设置与许可窗口显示细节

**文档与下载**

- 更新了 [使用指南.md](使用指南.md) 与 [USER-GUIDE.md](USER-GUIDE.md)，补充主程序与 `IdeviceIndex` 界面截图
- 改用体积更小的 `.tar.zst` 发布包，提供框架依赖版 `Legacy-IPA-Manager-1.2.1.tar.zst` 与自带运行时版 `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst`

---

<a id="121-english"></a>
### English

This update focuses on performance and stability improvements, along with Store packaging support and updated documentation.

**Added & Improved**

- Added Microsoft Store storage isolation while keeping the portable version strictly inside the program folder
- Improved layered progress display on device tabs with clearer Transferring, Extracting, and Installing stages, and unified single-key shortcuts for multi-selection and context menus

**Performance & Fixes**

- Accelerated `IdeviceIndex` search and sorting across 200,000+ entries, with 60 ms debounce and pausing intermediate filtering during IME composition
- Moved filtering, grouping, and sorting for libraries over 2,000 IPAs to the background to keep the window responsive, and fixed missing column sort arrows
- Improved automatic reload detection after index updates and fixed minor settings and license dialog display details

**Docs & Downloads**

- Updated [USER-GUIDE.md](USER-GUIDE.md) and [使用指南.md](使用指南.md) with new screenshots of the main app and `IdeviceIndex`
- Switched release downloads to smaller `.tar.zst` archives: `Legacy-IPA-Manager-1.2.1.tar.zst` and `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst`

---

## [1.2.0] - 2026-11-29

[简体中文](#120-zh) | [English](#120-english)

<a id="120-zh"></a>
### 简体中文

本更新引入了全新的 Fluent 界面与主题实时切换，同时完善了数据库自恢复、许可说明、滚动性能与安全边界。

**新增与调整**

- 为 `IdeviceGui` 与 `IdeviceIndex` 添加了 Fluent 与经典双套主题、浅色深色模式、强调色与点击缩放开关，支持免重启实时切换，详见 [使用指南.md](使用指南.md)
- 为设备队列项添加了传输进度条与脉冲动画
- 为空资料库添加了居中引导提示，引导点击添加文件夹图标添加扫描根目录
- 启动时自动检测 `library.db` 完整性，损坏时自动备份为 `*.corrupt.<时间戳>` 并重建新库，同时在状态栏提示
- 新增共享双语许可弹窗 `LicenseDialogWindow`，并将全部第三方许可与源码声明归档至 `toolkit/LICENSES/`，详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- 新增供第三方接入 `IdeviceIndex` 的 JSON 格式规范与占位符示例，详见 [docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md) 与 [examples/index/](examples/index/)
- 统一双端「关于」页为 Legacy IPA Manager（`1.2.0`），并锁定 `win-x64` 构建输出
- 同步更新 [使用指南.md](使用指南.md) 与 [USER-GUIDE.md](USER-GUIDE.md)

**性能与修复**

- 优化列表虚拟化滚动、拖拽时图标节流加载、增量扫描以及主题切换时的可视区优先刷新
- 移除了不必要的启动 UAC 触发，修复在程序目录打开资源管理器或记事本时报错 `0xc0000142` 的问题，并修复选中行文字对比度
- 修复队列进度绑定、设置窗口确定关闭、分组下拉管理动作及启动导入扫描边界问题
- Release 构建默认禁用 `IDEVICEGUI_DATA` 与 `IDEVICEINDEX_DATA` 环境变量覆盖（需显式传入 `--allow-test-data-dir`），并加强 `aria2` 下载与路径校验

---

<a id="120-english"></a>
### English

This update introduces Fluent UI with live theme switching, along with database auto-recovery, consolidated license notices, scrolling optimizations, and tighter security boundaries.

**Added & Changed**

- Added Fluent and Classic themes, Light and Dark modes, accent color presets, and a click-spring toggle for both `IdeviceGui` and `IdeviceIndex` with live switching without restart; see [USER-GUIDE.md](USER-GUIDE.md)
- Added a shared transfer progress bar and pulse animation to device queue items
- Added an empty-library overlay prompting users to add a scan root from the folder button
- Added startup integrity checks for `library.db`; corrupted files are automatically backed up as `*.corrupt.<timestamp>` and recreated cleanly with status-bar notification
- Added a shared bilingual `LicenseDialogWindow` and consolidated third-party licenses and source notices under `toolkit/LICENSES/`; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- Added public JSON format documentation and placeholder examples for third-party `IdeviceIndex` integration; see [docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md) and [examples/index/](examples/index/)
- Unified both About pages under Legacy IPA Manager (`1.2.0`) and locked build outputs to `win-x64`
- Updated [USER-GUIDE.md](USER-GUIDE.md) and [使用指南.md](使用指南.md) to match these changes

**Performance & Fixes**

- Optimized virtualized list scrolling, throttled icon loading while dragging, incremental scanning, and visible-window-first theme refreshes
- Removed unnecessary startup UAC prompts, fixed `0xc0000142` errors when opening Explorer or Notepad from the program directory, and fixed selected-row text contrast
- Fixed queue progress binding, settings dialog OK close behavior, group dropdown manage actions, and startup, import, and scan edge cases
- Disabled `IDEVICEGUI_DATA` and `IDEVICEINDEX_DATA` overrides by default in Release builds unless `--allow-test-data-dir` is passed, and tightened `aria2` download and path validation
