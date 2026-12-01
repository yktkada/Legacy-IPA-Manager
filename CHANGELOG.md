# Changelog / 更新日志

All notable user-facing changes after **v1.1.0** are documented in this file.  
本文件记录 **v1.1.0** 之后所有面向用户与贡献者的主要变更。

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).  
For **v1.1.0** release notes, see [GitHub Releases (v1.1.0)](https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.1.0)（v1.1.0 发布说明请见 [GitHub Releases (v1.1.0)](https://github.com/yktkada/Legacy-IPA-Manager/releases/tag/v1.1.0)）。

---

## [1.2.1] - 2026-12-01

[English](#121-english) | [简体中文](#121-zh)

<a id="121-english"></a>
### English

#### Added
- **MSIX / Microsoft Store Packaging Adaptation**: Added `MsixRuntime` detection so packaged Store builds isolate writable `data/`, `logs/`, and `library/` under `LocalState` while keeping unpackaged portable builds strictly inside `<program dir>`.
- **Refined Device Tab Progress & Queue Stages**: Added layered progress fill on device tabs, explicit queue stages (`Transferring` / `Extracting` / `Installing`), and unified single-key multi-select menu shortcuts.

#### Performance
- **In-Memory Index Snapshot & Short Debounce (`IdeviceIndex`)**: Added `IndexMemorySnapshot` for instant 200k-row search/sort, `60 ms` search debounce, and IME composition skip so intermediate Pinyin/IME keystrokes do not trigger redundant filtering.
- **Off-UI Library Rebuild (`IdeviceGui`)**: Moved large-library (> 2,000 rows) filtering, BundleId grouping, and sorting to background tasks (`LibraryView.OffUi`) with version cancellation while preserving column sort direction arrows.

#### Fixed
- **Index Snapshot & Settings Polish**: Included `-wal` timestamp/size checks in `IndexDatabase` snapshot freshness detection, and refined `LicenseDialogWindow` / `SettingsWindow` edge cases.

#### Docs & Release
- **Updated Guides & Screenshots**: Refreshed [USER-GUIDE.md](USER-GUIDE.md) and [使用指南.md](使用指南.md) with 12 sanitized screenshots (`assets/screenshots/`).
- **`.tar.zst` (`zstd --ultra -22`) Dual Packages**: Switched release archives to `Legacy-IPA-Manager-1.2.1.tar.zst` (Framework-dependent, Recommended) and `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst` (Self-contained).

---

<a id="121-zh"></a>
### 简体中文

#### 新增（Added）
- **Microsoft Store / MSIX 沙箱路径适配**：新增 `MsixRuntime` 运行态识别，Store 打包版自动将可写 `data/`、`logs/` 与 `library/` 隔离到 `LocalState`，非打包便携版仍严格保持在 `<程序目录>` 内。
- **设备页签叠层进度与队列阶段**：精细化设备页签叠层进度显示，细化队列阶段（`传输中` / `解压中` / `安装中`），并统一多选与菜单单字母快捷键。

#### 性能（Performance）
- **`IdeviceIndex` 全量内存快照与短防抖**：引入 `IndexMemorySnapshot` 提速 20 万行索引搜索与排序，默认开启 `60 ms` 搜索防抖并在中文输入法合成期跳过中间过滤。
- **主程序资料库后台构建（`IdeviceGui`）**：超过 2,000 行的筛选、同 ID 分组与排序移至后台异步构建（`LibraryView.OffUi`），同时修复后台构建后列头排序方向箭头丢失的问题。

#### 修复（Fixed）
- **快照新鲜度与窗口细节修复**：在 `IndexDatabase` 文件戳检测中纳入 `-wal` 变化判断，并完善许可弹窗与设置窗口细节。

#### 文档与打包（Docs & Release）
- **使用指南与脱敏截图更新**：重写 [USER-GUIDE.md](USER-GUIDE.md) 与 [使用指南.md](使用指南.md)，补充 12 张主程序与 `IdeviceIndex` 脱敏截图（`assets/screenshots/`）。
- **`.tar.zst`（`zstd --ultra -22`）双变体打包**：发布产物升级为 `Legacy-IPA-Manager-1.2.1.tar.zst`（框架依赖，推荐）与 `Legacy-IPA-Manager-1.2.1--self-contained.tar.zst`（独立包含 .NET 10 运行时）。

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
