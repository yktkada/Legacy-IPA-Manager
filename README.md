# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="76" alt="Legacy IPA Manager 图标" />
  <img src="assets/index-icon.png" width="76" alt="IPA Browser 图标" />
  <img src="assets/cydownload-icon.png" width="76" alt="CyDownload 图标" />
  <img src="assets/shsh-icon.png" width="76" alt="SHSH Checker 图标" />
</p>

**适用于旧版 iOS 设备的软件包资料库管理器与实用工具合集**

**简体中文** | [English](README.en.md) · **v1.4.0** · **[下载 Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases)** · **[CyDownload Web 在线版](https://yktkada.github.io/Legacy-IPA-Manager/)** · [快速上手](快速上手.md) · [Quick Start](QUICK-START.md) · [使用指南](使用指南.md) · [User Guide](USER-GUIDE.md) · [IdeviceIndex 说明](IdeviceGui/prototype/IdeviceIndex/README.md) · [更新日志](CHANGELOG.md) · [接手与 Fork 指南](CONTRIBUTING.md) · [架构导航](ARCHITECTURE.md) · [安全策略](SECURITY.md) · [发布说明](RELEASE_NOTES.md)

> 基于 C# / WPF 的 Windows 桌面工具，用于管理本地iOS软件包资料库并通过 USB 向已越狱的旧版 iOS 设备安装应用。与 Apple Inc. 无关。
>
> 免责声明：`SHSHChecker` 调用的爱思助手（i4）接口为非公开第三方接口，本项目与爱思助手无关；接口可能随时变更或失效，请仅用于查询与备份本人设备的 SHSH 数据。
>
> 商标声明：“Cydia” 为 SaurikIT, LLC 的注册商标，本项目与其无关。

| Fluent 深色 | Fluent 浅色 |
|---|---|
| ![Legacy IPA Manager Fluent 深色主界面](assets/screenshots/main-zh-dark.png) | ![Legacy IPA Manager Fluent 浅色主界面](assets/screenshots/main-zh-light.png) |

---

## 下载与运行前提

- 从 [Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases) 下载 `.zip` 压缩包（**框架依赖版**需系统预装 .NET 10 桌面运行时；**自包含版**内置运行时，解压即用）。
- 解压到可写目录后运行 `Legacy IPA Manager.exe`（实际程序位于 `bin\`）；数据、图标库与日志均保存在程序目录内。
- 电脑需安装 **Apple iTunes**（提供 Apple Mobile Device Service 驱动，无需登录 Apple ID）；目标设备需**已越狱并安装 AppSync Unified**。未签名程序首次启动可能触发 Windows SmartScreen，手动允许即可。

---

## 组件一览

各程序均作为独立进程运行并共享目录。如需更新，请手动下载新版本并覆盖解压至原目录：

| 组件 | 功能简介 | 联网 |
|---|---|---|
| <img src="assets/manager-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`Legacy IPA Manager.exe`** | 主程序（内部 `bin\IdeviceGui.exe`）：本地资料库扫描、兼容性/屏幕适配筛选、为设备安装与卸载应用 | 否 |
| <img src="assets/index-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`IPA Browser.exe`** | 离线 IPA 索引浏览（支持 30 万+ 行）、使用内置 `aria2c` 下载入库（内部 `bin\IdeviceIndex.exe`） | 是 |
| <img src="assets/cydownload-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`CyDownload.exe`** | Cydia APT 软件源同步、Debian 依赖闭包解析、`.deb` 去重缓存池与 `AutoInstall` 导出（内部 `bin\CyDownloadRefresh.exe`）；另提供纯静态 [CyDownload Web 在线版](https://yktkada.github.io/Legacy-IPA-Manager/) | 是 |
| <img src="assets/shsh-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`SHSH Checker.exe`** | 爱思 + Cydia SHSH 备份查询与下载（内部 `bin\SHSHChecker.exe`） | 是 |
| <img src="assets/manager-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`LAN Service.exe`** | 局域网 Web 服务：资料库浏览、无线安装、`/repo` 局域网软件源与 `/remote` 远程下载（内部 `bin\IdeviceWeb.exe`） | 仅局域网 |
| <img src="assets/manager-icon.png" width="20" height="20" align="absmiddle" alt="" /> **`Update Checker.exe`** | 仅检查更新（内部 `bin\IdeviceUpdater.exe`） | 是 |
| **`bin\lim.exe`** | 统一命令行工具与交互式 `shell`（设备/应用/资料库/插件/索引/备份/SHSH，支持 `--json`） | 按子命令 |

| IPA Browser Fluent 深色 | IPA Browser Fluent 浅色 |
|---|---|
| ![IPA Browser Fluent 深色界面](assets/screenshots/index-zh-dark.png) | ![IPA Browser Fluent 浅色界面](assets/screenshots/index-zh-light.png) |

| CyDownload Fluent 深色 | CyDownload Fluent 浅色 |
|---|---|
| ![CyDownload Fluent 深色界面](assets/screenshots/cydownload-zh-dark.png) | ![CyDownload Fluent 浅色界面](assets/screenshots/cydownload-zh-light.png) |

---

## 主要特性

- **离线资料库与大列表优化**：增量扫描解析 `Info.plist`、解压体积、Mach-O 架构（`armv6`–`arm64`）与解密标识；面向大型资料库优化。
- **离线兼容性与屏幕适配筛选**：解析启动图、Storyboard 与图标尺寸，区分「可安装」与「已适配当前设备屏幕」，支持同 `BundleId` 展示为 [相邻 / 折叠 / 关]、首字母跳转与筛选。
- **多设备独立安装队列**：每台设备独立队列并发执行；安装前通过子进程 `AfcHelper.exe` 清理 `/PublicStaging` 并检测剩余空间，安装/卸载后结合退出码与 `ideviceinstaller list --xml` 回读确认结果，支持断连自动恢复。
- **备份、文件浏览与终端工具**：支持已越狱设备的应用数据备份/恢复、IPA 提取、只读文件浏览与导出（AFC / AFC2 / `house_arrest`）、一键打开 SSH 终端与设备环境检测（AFC2 / OpenSSH / AppSync）。
- **双语、Fluent 主题与便携隔离**：内置中英双语、Fluent 实时浅/深色主题（含 Win11 Mica）；所有状态隔离在程序目录内（MSIX 打包版隔离至商店 `LocalState`）。

---

## 支持范围与构建

| 项目 | 说明 |
|---|---|
| **系统** | 64-bit 并与 .NET 10 Desktop Runtime 兼容 |
| **运行与构建环境** | .NET 10 Desktop Runtime（运行）/ .NET 10 SDK（构建）+ Apple iTunes（Apple Mobile Device Service） |
| **发布打包** | 直接复用仓库 `IdeviceGui\launcher\prebuilt\` 预编译壳，无需 C 编译器（仅改 `launcher.c`/图标时重编） |
| **已实测设备** | iOS 3.1.3+（含 iPad）；已实测 `iPhone 4 / iOS 4.0` 上 `idevicediagnostics restart` 返回 `ERROR: Failed to restart device.`（该系统不支持远程重启） |


```powershell
# Release 构建（也可直接用 Visual Studio / Rider 打开 LegacyIpaManager.slnx）
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# 快速单元测试门禁
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# WPF UI 冒烟测试
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui
```

---

## 许可证与说明

- 主程序及配套组件（`1.1.0+`）采用 **PolyForm Noncommercial License 1.0.0**（见 [LICENSE](LICENSE)）；早期版本（`v1.0.0` / `v1.0.1`）保持 **GPL-3.0-only**。
- 随附 `aria2c.exe` (1.37.0) 采用 **GPL-2.0**；`ideviceinstaller` 等第三方组件声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
