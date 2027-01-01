# Contributing & Fork Guide / 维护接手与 Fork 指南

[简体中文](#zh) | [English](#english)

<a id="zh"></a>
## 简体中文

感谢你关注 **Legacy IPA Manager**！本文件面向维护接手者与希望 Fork 本项目的开发者，说明工程结构、工具链准备、构建与测试方式、核心约束以及独立发布注意事项。

> **协作说明**：本仓库在 GitHub 上设置了**仅限协作者提交 Pull Request**，不接受外部 PR；问题反馈与功能建议请通过 Issue 提交，定制改动欢迎遵循 [LICENSE](LICENSE) Fork 后独立维护。

### 1. 仓库结构与组件一览

全部桌面组件均基于 **C# / WPF / MVVM（.NET 10，仅 `win-x64`）**，统一构建后输出至 `bin\` 并通过根目录 6 个无版本启动壳拉起：

| 路径 | 角色 / 产物 | 说明 |
|---|---|---|
| `IdeviceGui/prototype/IdeviceGui/` | 主程序（`Legacy IPA Manager.exe` / `bin\IdeviceGui.exe`） | 本地 IPA 资料库、兼容性筛选、多设备并发队列、备份/恢复与只读文件浏览 |
| `IdeviceGui/prototype/IdeviceGui.Core/` | 主程序无头核心 | 扫描、解析、SQLite 仓储、队列引擎、分组、安全与 `AppleIdVault` |
| `IdeviceGui/prototype/IdeviceIndex/` & `IdeviceIndex.Core/` | `IPA Browser.exe` | 离线索引浏览（30 万+ 行）与内置 `aria2c` 下载入库 |
| `IdeviceGui/prototype/CyDownloadRefresh/` & `CyDownload.Core/` | `CyDownload.exe` | Cydia APT 源同步、依赖闭包求解、`.deb` 缓存池、设备插件页与 `sshdeb.tar` 生成 |
| `IdeviceGui/prototype/SHSHCheckerWin/` & `SHSHChecker.Core/` | `SHSH Checker.exe` | 爱思 + Cydia SHSH 备份查询与无头 `--pipe` JSON 模式 |
| `IdeviceGui/prototype/IdeviceWeb/` | `LAN Service.exe` | 局域网只读资料库、`itms-services://` OTA、`/repo` 与 `/remote` |
| `IdeviceGui/prototype/IdeviceUpdater/` | `Update Checker.exe` | 便携版按需启动的 GitHub Releases 更新检查工具 |
| `IdeviceGui/prototype/LimCli/` | `bin\lim.exe` | 统一命令行工具与交互式 `lim shell`（支持 `--json` 与中英双语） |
| `IdeviceGui/prototype/IdeviceShared.Core/` | 跨组件无头共享层 | `SinfMetadataReader`、`ITunesMetadataReader`、安全状态格式化、设备电源与环境探测等 |
| `IdeviceGui/prototype/IdeviceShared.Wpf/` | 跨组件 WPF 共享层 | 共享主题基础设施、控件样式、筛选宿主与可视树助手 |
| `IdeviceGui/prototype/Shared/` | 源码链接共享文件 | 主题画刷解析（`AppTheme.cs`）等直接链接进多端 WPF 工程的源码 |
| `IdeviceGui/AfcHelper/` | `AfcHelper.exe` | AFC / AFC2 / `house_arrest` 独立辅助进程（隔离原生崩溃与阻塞） |
| `IdeviceGui/prototype/IdeviceIconHelper/` | `IdeviceIconHelper.exe` | 图标提取与 CgBI PNG 解码辅助进程 |
| `IdeviceGui/launcher/prebuilt/` | 6 个预编译根目录启动壳 | 日常构建/打包直接复用，无需 C 编译器 |
| `web/` | CyDownload Web 静态站点 | 纯浏览器端依赖求解静态页面 |
| `tests/IdeviceGui.Tests/` | xUnit v3 + MTP 测试工程 | 涵盖单元测试、WPF UI 冒烟与集成测试 |

> 相关文档：[快速上手.md](快速上手.md) · [使用指南.md](使用指南.md) · [架构导航](ARCHITECTURE.md) · [安全策略](SECURITY.md) · [更新日志](CHANGELOG.md) · [索引规范](docs/INDEX-SCHEMA.md) · [第三方声明](THIRD_PARTY_NOTICES.md)

### 2. 开发、构建与工具链准备

- **解决方案入口**：根目录 [LegacyIpaManager.slnx](LegacyIpaManager.slnx)（可直接用 Visual Studio / Rider 打开，包含 15 个产品工程与 1 个测试工程）。
- **操作系统**：Windows 64-bit（兼容 .NET 10 Desktop Runtime）。
- **必备工具**：
  - **.NET 10 SDK**（用于构建与运行测试）；
  - **Apple iTunes**（提供 Apple Mobile Device Service 驱动，真机调试时使用，无需登录 Apple ID）；
  - **Python 3.11+**（运行 `probe/` 下的测试门禁、本地化、文档与发布校验脚本）。
- **无需 msys2 或 C 编译器**：仅在修改 `IdeviceGui/launcher/` 源码或图标时才需要重新运行 `probe/build_launchers.py`。
- **工具链目录（`ToolkitDir`）**：构建时 `IdeviceGui.csproj` 会依次检测 `-p:ToolkitDir=<目录>`、`./idevice-toolkit` 与 `./toolkit`。缺少工具链时 Release 构建会直接报错。必备文件清单如下（来源与许可证见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)）：
  - 6 个可执行文件：`ideviceinstaller.exe`、`idevice_id.exe`、`ideviceinfo.exe`、`idevicediagnostics.exe`、`idevicename.exe`、`aria2c.exe`；
  - 1 个清单：`aria2.manifest.json`（版本与 SHA-256 校验）；
  - 11 个运行库：`libbz2-1.dll`、`libcrypto-3-x64.dll`、`libimobiledevice-1.0.dll`、`libimobiledevice-glue-1.0.dll`、`liblzma-5.dll`、`libplist-2.0.dll`、`libssl-3-x64.dll`、`libusbmuxd-2.0.dll`、`libzip.dll`、`libzstd.dll`、`zlib1.dll`；
  - 许可证目录：`LICENSES/`。
- **快速校验或从 Release 包填充工具链**：

```powershell
# 检查当前工具链是否齐全
python scripts/setup_toolkit.py --check

# 若从无工具链的副本构建，可从已下载的 Release .zip 抽取至 idevice-toolkit/
python scripts/setup_toolkit.py --from-zip Legacy-IPA-Manager-1.4.0.zip
```

### 3. 常用构建与校验命令

在仓库根目录执行（PowerShell）：

```powershell
# 1. 关闭正在运行的进程，防止文件占用导致 MSB3027
Get-Process IdeviceGui, IdeviceIndex -ErrorAction SilentlyContinue | Stop-Process -Force

# 2. Release 构建（启用 TreatWarningsAsErrors，须保持 0 警告 0 错误）
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# 3. 快速单元测试（跳过慢速集成与 UI 测试）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# 4. WPF UI 冒烟测试
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui

# 5. 随仓公开的守卫与检查脚本
python probe/l10n_check.py --scan-ui
python probe/static_safety_guard.py
python probe/theme_state_guard.py
```

### 4. 核心架构与硬性约束

提交代码前请确认符合以下设计底线：

1. **操作前校验设备**：刷新设备列表与每项任务启动前校验设备仍在 `idevice_id -l` 中且 `ProductType` / `ProductVersion` 一致；异常只暂停对应设备队列。
2. **UI 线程零阻塞**：同步 IO、子进程、P/Invoke 与 SQLite 查询一律放在 `Task.Run`；async 方法直接 `await`，禁止 `.Result` / `.Wait()` / `Thread.Sleep` / `Dispatcher.Invoke`。
3. **每设备独立队列**：每台设备拥有独立泵任务，无全局锁；外部命令须带无输出超时并清理子进程树；AFC 操作走 `AfcHelper.exe`。
4. **仅使用 WPF 控件**：禁止引入 UWP、WinUI 或 Windows App SDK 依赖。
5. **便携目录隔离**：便携版所有数据库、图标库、加密容器与日志仅写入 `<程序目录>\data` 与 `<程序目录>\logs`，不可写时提示退出，禁止回退到 AppData / Temp；MSIX 商店版隔离至商店 `LocalState`。
6. **共享层优先**：新增或修改跨组件逻辑前，先检查能否复用或下沉至 `IdeviceShared.Core`、`IdeviceShared.Wpf` 或 `Shared/`，避免复制多份实现。
7. **中英双语与主题一致性**：面向用户的 UI 文案一律进入 `Resources/Strings.resx`（默认英文）与 `Strings.zh-CN.resx`（简体中文），运行 `probe/l10n_check.py --scan-ui` 确认无未引用键与英文泄漏；新增主题画刷键须同时在字典与 `Shared/AppTheme.cs` 的 `ResolveThemeBrush()` 中登记。
8. **隐私与安全边界**：购买者 Apple ID、购买日期与 FairPlay `sinf.user`（DSID）仅存于 DPAPI 加密文件 `data\appleid.vault`，**严禁**写入 `library.db`、日志、错误提示或设置文件；解密失败（`DecryptFailed == true`）时必须拒绝静默覆盖旧文件。
9. **零警告编译**：全仓库保持 `TreatWarningsAsErrors` 为 `0 警告 0 错误`。

### 5. 提交与自维护规范

- **提交信息**：统一使用 `type(scope): 简短说明`（常用 `type`：`feat` / `fix` / `refactor` / `perf` / `docs` / `test` / `chore` / `release`）。
- **版本号**：遵循 SemVer 2.0.0；抬升版本需同步核对 `Directory.Build.props`、`CHANGELOG.md` 与文档。
- **自维护与发布前检查清单**：
  - 变更范围聚焦，无顺手夹带的无关文件；
  - 涉及 UI 改动已同步更新中英 `.resx` 并通过 `l10n_check.py --scan-ui`；
  - 涉及核心逻辑或修复 bug 已补充对应回归单测，并通过 `Release` 构建与 `unit` / `ui` 测试；
  - **严禁提交**任何测试 IPA、本地数据库（`.db` / `.db-wal` / `.db-shm`）、加密库（`appleid.vault`）、日志（`.log`）、构建产物（`bin/` / `obj/`）、本机绝对路径、真实 Apple ID、DSID、UDID、ECID、序列号或 SSH 密码。

### 6. Fork、CI 与独立发布指南

如果你打算 Fork 本项目并自行维护或发布：

1. **替换标识与更新源**：
   - 检查 `IdeviceGui/prototype/IdeviceUpdater/` 与 `IdeviceGui/msix/` 中的仓库地址、应用名称、包标识与商店说明；
   - 如需替换程序图标或启动壳显示名，修改 `IdeviceGui/launcher/` 下对应图标与源码后重跑 `probe/build_launchers.py`。
2. **GitHub Actions 工作流说明**：
   - `.github/workflows/build.yml`：构建、单测门禁与双版本 `.zip` 打包（支持手动触发）；
   - `.github/workflows/ui.yml` / `integration.yml`：UI 冒烟与集成测试（定时与手动触发）；
   - `.github/workflows/release.yml`：推送 `v*` 标签或手动触发时创建 Draft Release 并上传双版本 `.zip`；
   - `.github/workflows/pages.yml`：构建并部署 `web/`（CyDownload Web 静态站）。Fork 若启用 Pages，请在仓库设置中将 Source 设为 **GitHub Actions**；
   - CI 默认从仓库 `toolkit/`（或 `idevice-toolkit/`）读取工具链，Fork 须确保该目录包含第 2 节所列必备文件。
3. **本地打包与脱敏校验**：
   - 执行 `python probe/release_package.py` 生成框架依赖版与自包含版 `.zip` 发布包及 `SHA256SUMS.txt`（自动拦截运行数据目录、本地数据库与调试符号）；
   - 如需构建 Microsoft Store MSIX，可参考 `python probe/package_msix.py --stage-only`；
   - 仅在修改启动壳 C 源码或图标时才需运行 `python probe/build_launchers.py`（需 MinGW-w64）。
4. **开源许可证与合规提示**：
   - 本项目 `v1.1.0+` 采用 **PolyForm Noncommercial License 1.0.0**（非商业用途授权，详见 [LICENSE](LICENSE)）；早期版本（`v1.0.0` / `v1.0.1`）保持 **GPL-3.0-only**；
   - 随附 `aria2c.exe`（1.37.0）采用 **GPL-2.0**，`ideviceinstaller` 等第三方组件须遵守各自许可证并保留 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)；
   - 请在你的 README 与发布说明中保留与 Apple Inc.、SaurikIT（“Cydia”）及爱思助手（i4）无关联的免责声明。

---

<a id="english"></a>
## English

Thank you for your interest in **Legacy IPA Manager**! This guide is written for maintainers and developers who want to fork or build on this project. It covers repository structure, toolkit setup, build and test workflows, core engineering constraints, and independent fork/release instructions.

> **Collaboration note**: Pull requests on GitHub are **restricted to collaborators only**. External PRs are not accepted; please open an Issue for bug reports or feature suggestions, or fork the repository under [LICENSE](LICENSE) to maintain custom changes independently.

### 1. Repository Layout & Components

All desktop components are built with **C# / WPF / MVVM (.NET 10, `win-x64` only)**, output to `bin\`, and launched via 6 unversioned root launcher stubs:

| Path | Role / Output | Description |
|---|---|---|
| `IdeviceGui/prototype/IdeviceGui/` | Main app (`Legacy IPA Manager.exe` / `bin\IdeviceGui.exe`) | Local IPA library, compatibility filtering, per-device concurrent queues, app backup/restore, and read-only file browser |
| `IdeviceGui/prototype/IdeviceGui.Core/` | Main headless core | Scanning, parsing, SQLite stores, queue engine, grouping, security, and `AppleIdVault` |
| `IdeviceGui/prototype/IdeviceIndex/` & `IdeviceIndex.Core/` | `IPA Browser.exe` | Offline index browsing (300k+ rows) and bundled `aria2c` downloading |
| `IdeviceGui/prototype/CyDownloadRefresh/` & `CyDownload.Core/` | `CyDownload.exe` | Cydia APT repo sync, dependency closure resolution, `.deb` pool, device packages tab, and `sshdeb.tar` generation |
| `IdeviceGui/prototype/SHSHCheckerWin/` & `SHSHChecker.Core/` | `SHSH Checker.exe` | SHSH blob lookup and headless `--pipe` JSON mode |
| `IdeviceGui/prototype/IdeviceWeb/` | `LAN Service.exe` | Read-only LAN library, `itms-services://` OTA, `/repo`, and `/remote` |
| `IdeviceGui/prototype/IdeviceUpdater/` | `Update Checker.exe` | On-demand GitHub Releases update checker for portable builds |
| `IdeviceGui/prototype/LimCli/` | `bin\lim.exe` | Unified CLI and interactive `lim shell` with `--json` and bilingual output |
| `IdeviceGui/prototype/IdeviceShared.Core/` | Shared headless core | `SinfMetadataReader`, `ITunesMetadataReader`, security status formatting, device power & environment probes |
| `IdeviceGui/prototype/IdeviceShared.Wpf/` | Shared WPF library | Shared theme infrastructure, control styles, filter host, and visual tree helpers |
| `IdeviceGui/prototype/Shared/` | Linked shared source | Theme brush lookup (`AppTheme.cs`) and helpers linked directly into WPF projects |
| `IdeviceGui/AfcHelper/` | `AfcHelper.exe` | Isolated helper process for AFC / AFC2 / `house_arrest` operations |
| `IdeviceGui/prototype/IdeviceIconHelper/` | `IdeviceIconHelper.exe` | Isolated helper process for icon extraction and CgBI PNG decoding |
| `IdeviceGui/launcher/prebuilt/` | 6 prebuilt root launcher stubs | Reused directly during builds and packaging (no C compiler required) |
| `web/` | CyDownload Web static site | Browser-only static dependency solver |
| `tests/IdeviceGui.Tests/` | xUnit v3 + MTP test suite | Unit tests, WPF UI smoke tests, and integration tests |

> Related docs: [QUICK-START.md](QUICK-START.md) · [USER-GUIDE.md](USER-GUIDE.md) · [ARCHITECTURE.md](ARCHITECTURE.md) · [SECURITY.md](SECURITY.md) · [CHANGELOG.md](CHANGELOG.md) · [docs/INDEX-SCHEMA.md](docs/INDEX-SCHEMA.md) · [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)

### 2. Development, Build & Toolkit Setup

- **Solution file**: Open [LegacyIpaManager.slnx](LegacyIpaManager.slnx) at the repository root in Visual Studio or Rider (15 product projects + 1 test project).
- **OS**: 64-bit Windows (compatible with .NET 10 Desktop Runtime).
- **Required tools**:
  - **.NET 10 SDK** (build and test);
  - **Apple iTunes** (provides Apple Mobile Device Service drivers for real-device testing; no Apple ID sign-in required);
  - **Python 3.11+** (runs verification, localization, docs, and packaging scripts under `probe/`).
- **No msys2 or C compiler required**: You only need to rerun `probe/build_launchers.py` if you edit launcher C sources or icons under `IdeviceGui/launcher/`.
- **Toolchain (`ToolkitDir`)**: `IdeviceGui.csproj` checks `-p:ToolkitDir=<dir>`, `./idevice-toolkit`, and `./toolkit` in order. Release builds fail fast if required files are missing (see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)):
  - 6 executables: `ideviceinstaller.exe`, `idevice_id.exe`, `ideviceinfo.exe`, `idevicediagnostics.exe`, `idevicename.exe`, `aria2c.exe`;
  - 1 manifest: `aria2.manifest.json` (version and SHA-256 verification);
  - 11 DLLs: `libbz2-1.dll`, `libcrypto-3-x64.dll`, `libimobiledevice-1.0.dll`, `libimobiledevice-glue-1.0.dll`, `liblzma-5.dll`, `libplist-2.0.dll`, `libssl-3-x64.dll`, `libusbmuxd-2.0.dll`, `libzip.dll`, `libzstd.dll`, `zlib1.dll`;
  - License folder: `LICENSES/`.
- **Verify or populate from a Release archive**:

```powershell
# Check an existing toolkit directory
python scripts/setup_toolkit.py --check

# Populate idevice-toolkit/ from a downloaded Release .zip archive
python scripts/setup_toolkit.py --from-zip Legacy-IPA-Manager-1.4.0.zip
```

### 3. Common Build & Verification Commands

Run from the repository root in PowerShell:

```powershell
# 1. Stop running processes to prevent MSB3027 file locks
Get-Process IdeviceGui, IdeviceIndex -ErrorAction SilentlyContinue | Stop-Process -Force

# 2. Release build (TreatWarningsAsErrors is enabled; must be 0 warnings / 0 errors)
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# 3. Fast unit test tier
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# 4. WPF UI smoke tests
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui

# 5. Public guard & validation scripts
python probe/l10n_check.py --scan-ui
python probe/static_safety_guard.py
python probe/theme_state_guard.py
```

### 4. Core Architecture & Hard Constraints

Please keep these invariants intact when contributing:

1. **Verify target device before acting**: Re-check `idevice_id -l`, `ProductType`, and `ProductVersion` on refresh and before each job starts; on mismatch, pause only that device's queue.
2. **Never block the UI thread**: Run sync IO, child processes, P/Invoke, and SQLite work via `Task.Run`. Always `await` async calls directly; avoid `.Result`, `.Wait()`, `Thread.Sleep`, and `Dispatcher.Invoke`.
3. **One independent queue per device**: No global lock across devices; external processes require output-idle timeouts and process-tree termination; AFC calls go through `AfcHelper.exe`.
4. **WPF only**: Do not introduce UWP, WinUI, or Windows App SDK dependencies.
5. **Portable directory isolation**: Portable builds write databases, icons, encrypted vaults, and logs strictly inside `<program dir>\data` and `<program dir>\logs` (never fall back to AppData or Temp). Store/MSIX builds isolate state to `LocalState`.
6. **Shared layer first**: Before adding or fixing logic across apps, check whether it belongs in `IdeviceShared.Core`, `IdeviceShared.Wpf`, or `Shared/` instead of duplicating code.
7. **Bilingual resources & theme parity**: Put all user-facing strings in `Resources/Strings.resx` (default English) and `Strings.zh-CN.resx` (Simplified Chinese) and verify with `probe/l10n_check.py --scan-ui`. Any new theme brush key must be added to both the theme dictionaries and `ResolveThemeBrush()` in `Shared/AppTheme.cs`.
8. **Privacy & vault safety**: Purchaser Apple IDs, purchase dates, and FairPlay `sinf.user` (DSID) live strictly in DPAPI-encrypted `data\appleid.vault` — **never** in `library.db`, logs, error messages, or settings. When `DecryptFailed` is true, refuse to silently overwrite the existing vault file.
9. **Zero warnings**: Keep Release builds at `0 warnings / 0 errors` under `TreatWarningsAsErrors`.

### 5. Commit & Self-Maintenance Guidelines

- **Commit format**: Use `type(scope): short summary` (common types: `feat`, `fix`, `refactor`, `perf`, `docs`, `test`, `chore`, `release`).
- **Versioning**: SemVer 2.0.0; keep `Directory.Build.props`, `CHANGELOG.md`, and docs in sync on version bumps.
- **Pre-release / Fork checklist**:
  - Keep changes focused and minimal.
  - Update both English and Simplified Chinese `.resx` files for UI changes and pass `l10n_check.py --scan-ui`.
  - Add regression unit tests for core behavior and bug fixes; pass Release build plus `unit` and `ui` suites.
  - **Never commit** test IPAs, local databases (`.db` / `.db-wal` / `.db-shm`), `appleid.vault`, logs (`.log`), build outputs (`bin/` / `obj/`), local absolute paths, real Apple IDs, DSIDs, UDIDs, ECIDs, serial numbers, or SSH passwords.

### 6. Forking, CI & Publishing Independently

If you fork this project to maintain or publish your own build:

1. **Update branding & update endpoints**:
   - Update repository URLs, app names, package identifiers, and Store metadata under `IdeviceGui/prototype/IdeviceUpdater/` and `IdeviceGui/msix/`.
   - If you change launcher icons or executable names, rebuild the 6 launcher stubs via `probe/build_launchers.py`.
2. **GitHub Actions CI notes**:
   - `.github/workflows/build.yml`: builds, runs unit tests, and packages both `.zip` archives (`workflow_dispatch` supported);
   - `.github/workflows/ui.yml` / `integration.yml`: UI smoke and integration suites (scheduled and manual);
   - `.github/workflows/release.yml`: creates a Draft Release and uploads both `.zip` archives on `v*` tags or manual dispatch;
   - `.github/workflows/pages.yml`: builds and deploys `web/` (CyDownload Web static site). Set Pages Source to **GitHub Actions** in your fork settings;
   - Workflows expect the required toolchain files under `toolkit/` or `idevice-toolkit/`.
3. **Verify & package locally**:
   - Run `python probe/release_package.py` to build framework-dependent and self-contained `.zip` archives with `SHA256SUMS.txt` (runtime data, local databases, and debug symbols are blocked automatically);
   - For Microsoft Store MSIX staging, see `python probe/package_msix.py --stage-only`;
   - Only run `python probe/build_launchers.py` (requires MinGW-w64) if you edit the root launcher C sources or icons.
4. **Licensing & attribution**:
   - Versions `v1.1.0+` are licensed under the **PolyForm Noncommercial License 1.0.0** (see [LICENSE](LICENSE)). Earlier versions (`v1.0.0` / `v1.0.1`) remain **GPL-3.0-only**.
   - Bundled `aria2c.exe` (1.37.0) is **GPL-2.0**, and third-party components such as `ideviceinstaller` retain their respective licenses; keep [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) intact.
   - Preserve the non-affiliation disclaimers for Apple Inc., SaurikIT ("Cydia"), and i4 (爱思助手) in your README and release notes.
