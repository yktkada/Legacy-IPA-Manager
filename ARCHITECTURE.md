# Architecture & Change Map / 架构与常见改动导航

[简体中文](#zh) | [English](#english)

<a id="zh"></a>
## 简体中文

本文档面向希望理解、二次开发或独立维护 **Legacy IPA Manager** 的开发者，概述整体进程边界、共享层分层、数据与隐私边界，以及常见改动对应的源码入口。

### 1. 进程边界与构建结构

解决方案入口为根目录 [LegacyIpaManager.slnx](LegacyIpaManager.slnx)，包含 15 个产品工程与 1 个测试工程（统一 `win-x64`、.NET 10）。

```text
根目录 6 个预编译启动壳 (IdeviceGui/launcher/prebuilt/*.exe)
  ├─ Legacy IPA Manager.exe ──► bin/IdeviceGui.exe         (WPF 主程序)
  ├─ IPA Browser.exe        ──► bin/IdeviceIndex.exe       (WPF 离线索引浏览 + aria2c)
  ├─ CyDownload.exe         ──► bin/CyDownloadRefresh.exe  (WPF Cydia APT 源与 deb 工具)
  ├─ SHSH Checker.exe       ──► bin/SHSHChecker.exe        (WinForms SHSH 查询 + --pipe)
  ├─ LAN Service.exe        ──► bin/IdeviceWeb.exe         (局域网只读 Web / OTA / repo)
  └─ Update Checker.exe     ──► bin/IdeviceUpdater.exe     (GitHub Releases 更新检查)

独立 CLI 与隔离辅助进程 (bin/)
  ├─ lim.exe                统一命令行与交互式 shell（复用各 *.Core）
  ├─ AfcHelper.exe          AFC / AFC2 / house_arrest 隔离进程（防止原生崩溃拖垮主界面）
  ├─ IdeviceIconHelper.exe  图标提取与 CgBI PNG 解码隔离进程
  ├─ idevice*.exe + 11 DLL  libimobiledevice 工具链（独立子进程调用）
  └─ aria2c.exe             下载引擎（受 aria2.manifest.json 校验）
```

> 原则：主程序与 UI 进程不直接 P/Invoke `libimobiledevice` 做文件传输或图标解码；全部原生调用收敛至 `AfcHelper.exe` / `IdeviceIconHelper.exe` 或 `idevice*.exe` 子进程，并通过输出空闲超时与杀进程树防止挂死。

### 2. 分层与共享层

- **`IdeviceShared.Core`**：跨组件无头工具（如 `ITunesMetadataReader.cs`、`SinfMetadataReader.cs`、`SharedAdvancedFilter.cs`、`QueueProgressHelper.cs`）。
- **`IdeviceShared.Wpf`**：跨组件 WPF 控件与筛选宿主（如 `AdvancedFilterEditorHost.cs`、`SharedAdvancedFilterDialog.cs`）。
- **`Shared/`**：以源码链接方式编入多个 WPF 工程（如 `AppTheme.cs`、窗口对话框、Shell 打开目录辅助）。
- **`*.Core`**（`IdeviceGui.Core` / `IdeviceIndex.Core` / `CyDownload.Core` / `SHSHChecker.Core`）：无头业务逻辑与 SQLite 仓储，同时被桌面 UI 与 `LimCli`（`lim.exe`）复用。

动工前先检查目标逻辑能否下沉至共享层或对应 `*.Core`，避免在 GUI 与 CLI 间复制两份实现。

### 3. 数据与隐私边界

| 文件（位于便携版 `<程序目录>\data\`） | 内容 | 规则 |
|---|---|---|
| `library.db` | IPA 元数据缓存（SQLite WAL，`PRAGMA user_version = 3`） | 禁存明文 Apple ID、购买日期与 DSID |
| `appleid.vault` | DPAPI 加密容器（购买者账号、购买日期、FairPlay `sinf.user` DSID、`MyDsids`） | 解密失败（`DecryptFailed`）时禁止静默覆盖 |
| `icons/` | 解码后的 PNG 图标缓存 | 设上限，不阻塞 UI 线程 |
| `logs/` | 运行日志与 `crash.log` | 日志保持中文，严禁记录账号或设备敏感凭据 |

解析字段规则升级时，优先提升 `IpaScanner.cs` 中的 `CurrentParseVersion` 目标常量，由启动阶段在后台按行断点补扫，无需破坏现有 `library.db` 表结构。

### 4. 常见改动入口速查

| 你想修改什么 | 主要入口文件 |
|---|---|
| IPA 扫描、字段解析、增量补扫版本 | `IdeviceGui/prototype/IdeviceGui.Core/Services/Scanning/IpaScanner.cs`、`IdeviceGui/prototype/IdeviceGui.Core/Services/Parsing/IpaDeepReader.cs` |
| SQLite 仓储、表结构与查询 | `IdeviceGui/prototype/IdeviceGui.Core/Services/Data/Repositories.cs` |
| FairPlay `sinf.user`（DSID）与 `iTunesMetadata.plist` | `IdeviceGui/prototype/IdeviceShared.Core/SinfMetadataReader.cs`、`IdeviceGui/prototype/IdeviceShared.Core/ITunesMetadataReader.cs` |
| 购买账号加密库与脱敏匹配 | `IdeviceGui/prototype/IdeviceGui.Core/Services/Security/AppleIdVault.cs` |
| 资料库搜索范围、高级筛选与列表视图 | `IdeviceGui/prototype/IdeviceGui/ViewModels/Library/SearchScope.cs`、`AdvancedFilter.cs`、`LibraryView.cs`（及 `OffUi` 分部）、`LibraryRow.cs` |
| 每设备独立队列、安装/卸载与空间检查 | `IdeviceGui/prototype/IdeviceGui.Core/Services/QueueService.cs`、`QueueSpaceProjection.cs`、`AfcHelperRunner.cs`、`IdeviceGui/prototype/IdeviceGui/ViewModels/DeviceQueueViewModel.cs` |
| AFC / AFC2 / `house_arrest` 原生操作 | `IdeviceGui/AfcHelper/Program.cs`、`AfcSession.cs`、`Native.cs` |
| 主程序状态编排、设置与设备列表 | `IdeviceGui/prototype/IdeviceGui/ViewModels/MainViewModel.cs`（及 `Settings` / `DeviceApps` / `Enqueue` / `Groups` / `Ipc` 分部） |
| 主题配色与画刷键 | `IdeviceGui/prototype/Shared/AppTheme.cs`（新增键须同步登记于 `ResolveThemeBrush()`） |
| 中英双语 UI 文案 | 各组件 `Resources/Strings.resx`、`Strings.zh-CN.resx` 与 `Strings.cs` |
| 统一 CLI 命令（`lim.exe`） | `IdeviceGui/prototype/LimCli/Cli/LimCommandRunner.cs` |
| CyDownload 源同步、依赖解析与设备页 | `IdeviceGui/prototype/CyDownload.Core/`、`IdeviceGui/prototype/CyDownloadRefresh/ViewModels/CyDownloadMainViewModel.cs` |
| 测试与公开守卫 | `tests/IdeviceGui.Tests/`、`probe/l10n_check.py`、`probe/static_safety_guard.py`、`probe/theme_state_guard.py` |

> 相关文档：[CONTRIBUTING.md](CONTRIBUTING.md) · [SECURITY.md](SECURITY.md) · [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) · [README.md](README.md)

---

<a id="english"></a>
## English

This document gives contributors and fork maintainers a concise map of **Legacy IPA Manager**'s process boundaries, shared layers, privacy/data boundaries, and entry points for common changes.

### 1. Process Boundaries & Solution Layout

Open [LegacyIpaManager.slnx](LegacyIpaManager.slnx) at the repository root. It contains 15 product projects and 1 test project (all targeting `win-x64` on .NET 10).

```text
6 prebuilt root launcher stubs (IdeviceGui/launcher/prebuilt/*.exe)
  ├─ Legacy IPA Manager.exe ──► bin/IdeviceGui.exe         (WPF main app)
  ├─ IPA Browser.exe        ──► bin/IdeviceIndex.exe       (WPF offline index + aria2c)
  ├─ CyDownload.exe         ──► bin/CyDownloadRefresh.exe  (WPF Cydia APT & deb tool)
  ├─ SHSH Checker.exe       ──► bin/SHSHChecker.exe        (WinForms SHSH lookup + --pipe)
  ├─ LAN Service.exe        ──► bin/IdeviceWeb.exe         (read-only LAN Web / OTA / repo)
  └─ Update Checker.exe     ──► bin/IdeviceUpdater.exe     (GitHub Releases checker)

CLI & isolated helper processes (bin/)
  ├─ lim.exe                Unified CLI and interactive shell (reuses *.Core libraries)
  ├─ AfcHelper.exe          Isolated AFC / AFC2 / house_arrest helper process
  ├─ IdeviceIconHelper.exe  Isolated icon extraction & CgBI PNG decoder process
  ├─ idevice*.exe + 11 DLLs libimobiledevice toolchain (invoked as child processes)
  └─ aria2c.exe             Download engine (validated against aria2.manifest.json)
```

> Design rule: UI processes do not call native `libimobiledevice` file-transfer or icon-decoding APIs directly. All native calls are isolated in `AfcHelper.exe`, `IdeviceIconHelper.exe`, or `idevice*.exe` subprocesses with idle-output timeouts and process-tree termination.

### 2. Layering & Shared Code

- **`IdeviceShared.Core`**: Cross-app headless helpers (`ITunesMetadataReader.cs`, `SinfMetadataReader.cs`, `SharedAdvancedFilter.cs`, `QueueProgressHelper.cs`).
- **`IdeviceShared.Wpf`**: Cross-app WPF controls and filter hosts (`AdvancedFilterEditorHost.cs`, `SharedAdvancedFilterDialog.cs`).
- **`Shared/`**: Source files linked directly into multiple WPF projects (`AppTheme.cs`, dialogs, shell folder opener).
- **`*.Core`** (`IdeviceGui.Core`, `IdeviceIndex.Core`, `CyDownload.Core`, `SHSHChecker.Core`): Headless business logic and SQLite stores shared between desktop UIs and `LimCli` (`lim.exe`).

Before adding or modifying behavior, check whether it can live in a shared layer or `*.Core` instead of being duplicated across GUI and CLI.

### 3. Data & Privacy Boundaries

| File (portable `<app dir>\data\`) | Contents | Rule |
|---|---|---|
| `library.db` | IPA metadata cache (SQLite WAL, `PRAGMA user_version = 3`) | Never store plaintext Apple IDs, purchase dates, or DSIDs |
| `appleid.vault` | DPAPI-encrypted store (purchaser accounts, dates, FairPlay `sinf.user` DSIDs, `MyDsids`) | Never silently overwrite when `DecryptFailed` is true |
| `icons/` | Decoded PNG icon cache | Bounded size; never decode synchronously on the UI thread |
| `logs/` | Diagnostic logs and `crash.log` | Logs stay in Chinese; never write account or device secrets |

When adding new parsed metadata fields, bump `CurrentParseVersion` in `IpaScanner.cs` so outdated rows are rescanned incrementally in the background without breaking the `library.db` schema.

### 4. Common Change Map

| Change area | Primary files |
|---|---|
| IPA scanning, parsing, auto-rescan version | `IdeviceGui/prototype/IdeviceGui.Core/Services/Scanning/IpaScanner.cs`, `IdeviceGui/prototype/IdeviceGui.Core/Services/Parsing/IpaDeepReader.cs` |
| SQLite stores, schema & queries | `IdeviceGui/prototype/IdeviceGui.Core/Services/Data/Repositories.cs` |
| FairPlay `sinf.user` (DSID) & `iTunesMetadata.plist` | `IdeviceGui/prototype/IdeviceShared.Core/SinfMetadataReader.cs`, `IdeviceGui/prototype/IdeviceShared.Core/ITunesMetadataReader.cs` |
| Encrypted purchaser vault & matching | `IdeviceGui/prototype/IdeviceGui.Core/Services/Security/AppleIdVault.cs` |
| Search scope, advanced filters & list view | `IdeviceGui/prototype/IdeviceGui/ViewModels/Library/SearchScope.cs`, `AdvancedFilter.cs`, `LibraryView.cs` (and `OffUi` partial), `LibraryRow.cs` |
| Per-device queue, install/uninstall & space checks | `IdeviceGui/prototype/IdeviceGui.Core/Services/QueueService.cs`, `QueueSpaceProjection.cs`, `AfcHelperRunner.cs`, `IdeviceGui/prototype/IdeviceGui/ViewModels/DeviceQueueViewModel.cs` |
| AFC / AFC2 / `house_arrest` native helper | `IdeviceGui/AfcHelper/Program.cs`, `AfcSession.cs`, `Native.cs` |
| Main VM orchestration, settings & devices | `IdeviceGui/prototype/IdeviceGui/ViewModels/MainViewModel.cs` (plus `Settings`, `DeviceApps`, `Enqueue`, `Groups`, `Ipc` partials) |
| Theme palettes & brush keys | `IdeviceGui/prototype/Shared/AppTheme.cs` (register every new key in `ResolveThemeBrush()`) |
| Bilingual UI strings | `Resources/Strings.resx`, `Strings.zh-CN.resx`, and `Strings.cs` per component |
| Unified CLI (`lim.exe`) | `IdeviceGui/prototype/LimCli/Cli/LimCommandRunner.cs` |
| CyDownload sync, solver & device tab | `IdeviceGui/prototype/CyDownload.Core/`, `IdeviceGui/prototype/CyDownloadRefresh/ViewModels/CyDownloadMainViewModel.cs` |
| Tests & public guards | `tests/IdeviceGui.Tests/`, `probe/l10n_check.py`, `probe/static_safety_guard.py`, `probe/theme_state_guard.py` |

> Related docs: [CONTRIBUTING.md](CONTRIBUTING.md) · [SECURITY.md](SECURITY.md) · [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) · [README.md](README.md)
