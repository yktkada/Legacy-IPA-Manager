# Legacy IPA Manager v1.3.0

## 简体中文

本更新带来了多项重要的新功能，同时包含大量性能优化，bug修复与其他改进。

此版本将 Legacy IPA Manager 扩展为完整的伴生工具套件——新增离线 Cydia `.deb` 管理、SHSH 备份查询、局域网 Web/OTA 服务与独立更新检查工具，同时完成 10 万行级资料库性能专项优化、单文件 SQLite 图标库迁移以及全套件安全与稳定性加固。

### 更新亮点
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

## English

This update brings several major new features, along with extensive performance optimizations, bug fixes, and other improvements.

It expands Legacy IPA Manager into a complete desktop suite with offline Cydia `.deb` management, SHSH blob lookup, a local LAN Web/OTA server, and an opt-in standalone update checker, alongside a full 100k-row performance overhaul, single-file SQLite icon storage, and broad security/reliability hardening.

### Highlights
- **New Companion Suite**: Added **`CyDownloadRefresh.exe`** (offline Cydia APT browser, Debian dependency resolver & `.deb` downloader), **`SHSHChecker.exe`** (prefilled SHSH blob lookup + `--pipe` JSON mode), **`IdeviceWeb.exe`** (LAN read-only library/OTA server, local `/repo`, and `/remote` trigger), and **`IdeviceUpdater.exe`** (on-demand GitHub Releases update checker; disabled in MSIX Store builds).
- **100k-Row Performance & Single-File `icons.db`**: Added two-stage progressive startup rendering (immediate 200-row first screen + 3 ms time-sliced background takeover without `Reset` stalls), migrated loose icon files into single-file SQLite `data\icons.db` with byte-bounded LRU memory caching and off-viewport release, plus adaptive search debounce, incremental delta updates, idle control warmup, `data\startup-prefs.ini` startup caching, and 7-day log cleanup.
- **Safer Remote Updates & LAN Controls**: Enforced HTTPS + `.db.sha256` index verification by default in `IdeviceIndex`, isolated `aria2c` RPC secrets into config files, and added plaintext HTTP notices, optional read-only PIN gating, CSRF protection on `/remote`, and isolated LAN firewall rules in `IdeviceWeb`.
- **Stability, Shared Architecture & Portability**: Extracted `IdeviceShared.Core` / `IdeviceShared.Wpf`, capped Mach-O fat header counts during IPA parsing, disabled HTTP auto-redirects on SHSH clients, added automatic corrupt-DB backup & rebuild on deferred `quick_check` failure, unified Fluent/Classic live theme switching and portable storage across all tools, and switched `SHA256SUMS.txt` to UTF-8.
- **Updated `.tar.zst` Downloads**:
  - `Legacy-IPA-Manager-1.3.0.tar.zst` — **Recommended** (requires .NET 10 Desktop Runtime)
  - `Legacy-IPA-Manager-1.3.0--self-contained.tar.zst` — Self-contained (includes .NET 10 runtime)

- **Full Changelog**: [CHANGELOG.md](CHANGELOG.md)
- **User Guide**: [USER-GUIDE.md](USER-GUIDE.md)
