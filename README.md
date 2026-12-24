# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="92" alt="Legacy IPA Manager 图标" />
  <img src="assets/index-icon.png" width="92" alt="IdeviceIndex 图标" />
</p>

**适用于旧版 iOS 设备的离线 IPA 资料库、兼容性筛选与多设备安装工具**

**简体中文** | [English](README.en.md) · **v1.3.0** · **[下载 Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases)** · **[CyDownload Web 在线版](https://yktkada.github.io/Legacy-IPA-Manager/)**

**文档：** [使用指南](使用指南.md) · [User Guide](USER-GUIDE.md) · [IdeviceIndex 说明](IdeviceGui/prototype/IdeviceIndex/README.md) · [更新日志](CHANGELOG.md) · [发布说明](RELEASE_NOTES.md)

> 基于 C# / WPF (.NET 10) 的 Windows 桌面工具，用于管理本地 `.ipa` 资料库并通过 USB 向已越狱的旧版 iOS 设备安装应用。非官方第三方工具，与 Apple Inc. 无关。
>
> 免责声明：`SHSHChecker` 调用的爱思助手（i4）接口为非公开第三方接口，本项目与爱思助手无关；接口可能随时变更或失效，请仅用于查询与备份本人设备的 SHSH 数据。
>
> 商标声明：“Cydia” 为 SaurikIT, LLC 的注册商标，本项目与其无关。

| Fluent 深色 | Fluent 浅色 |
|---|---|
| ![Legacy IPA Manager Fluent 深色主界面](assets/screenshots/main-zh-dark.png) | ![Legacy IPA Manager Fluent 浅色主界面](assets/screenshots/main-zh-light.png) |

---

## 下载与运行前提

- 从 [Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases) 下载 `.tar.zst` 压缩包（**框架依赖版**需系统预装 .NET 10 桌面运行时；**自包含版**内置运行时，解压即用）。
- 解压到可写目录后运行 `IdeviceGui.exe`；数据、图标库与日志均保存在程序目录内（不写入 `%APPDATA%` 或 `%TEMP%`）。
- 电脑需安装 **Apple iTunes**（提供 Apple Mobile Device Service 驱动，无需登录 Apple ID）；目标设备需**已越狱并安装 AppSync Unified**。未签名程序首次启动可能触发 Windows SmartScreen，手动允许即可。

---

## 组件一览

主程序与各辅助工具均作为独立进程运行，共享 Fluent / 经典主题、中英双语界面与便携数据目录；主程序自身不联网，联网功能均拆分在对应组件中：

| 组件 | 功能简介 | 联网 |
|---|---|---|
| **`IdeviceGui.exe`** | 主程序：本地 IPA 资料库扫描、离线兼容性/屏幕适配筛选、多设备独立队列安装与卸载 | 不联网 |
| **`IdeviceIndex.exe`** | 离线 IPA 索引浏览（支持 30 万+ 行）、内置 `aria2c` 校验下载并自动通知主程序入库 | 是（索引更新默认 HTTPS） |
| **`CyDownloadRefresh.exe`** | Cydia APT 软件源同步、Debian 依赖闭包解析、`.deb` 去重缓存池与 `AutoInstall` 导出；另提供纯静态 [CyDownload Web 在线版](https://yktkada.github.io/Legacy-IPA-Manager/) | 是 |
| **`SHSHChecker.exe`** | 爱思 + Cydia SHSH 备份查询、批量下载与无头 `--pipe` JSON 输出 | 是 |
| **`IdeviceWeb.exe`** | 局域网 Web 服务：只读资料库浏览、OTA 无线安装、`/repo` 软件源与 `/remote` 远程下载 | 仅局域网（私网 IP） |
| **`IdeviceUpdater.exe`** | 独立更新检查与设置窗口（空闲自动退出；Microsoft Store MSIX 版自动禁用） | 是（HTTPS） |

| IdeviceIndex Fluent 深色 | IdeviceIndex Fluent 浅色 |
|---|---|
| ![IdeviceIndex Fluent 深色界面](assets/screenshots/index-zh-dark.png) | ![IdeviceIndex Fluent 浅色界面](assets/screenshots/index-zh-light.png) |

---

## 主要特性

- **离线资料库与大列表优化**：增量扫描解析 `Info.plist`、解压体积、Mach-O 架构（`armv6`–`arm64`）与来源标识；图标还原后统一存入单文件 SQLite `data\icons.db`；面向 10 万行级资料库支持启动先出首屏、后台无缝加载与流畅虚拟化滚动。
- **离线兼容性与屏幕适配筛选**：本地解析启动图、Storyboard 与图标尺寸，区分「可安装」与「已适配当前设备屏幕」，支持同 `BundleId` 三态展示（相邻 / 折叠 / 关）、拼音首字母跳转与多条件组合筛选。
- **多设备独立安装队列**：每台设备独立队列并发执行；安装前通过子进程 `AfcHelper.exe` 清理 `/PublicStaging` 并检测剩余空间，安装/卸载后结合退出码与 `ideviceinstaller list --xml` 回读确认结果，支持断连自动恢复。
- **双语、双主题与便携隔离**：内置中英双语、Fluent（含 Win11 Mica）与经典 Legacy 实时主题；所有状态隔离在程序目录内（MSIX 打包版隔离至商店 `LocalState`）。

---

## 支持范围与构建

| 项目 | 说明 |
|---|---|
| **系统** | Windows 10 / 11 (x64) |
| **运行与构建环境** | .NET 10 Desktop Runtime（运行）/ .NET 10 SDK（构建）+ Apple iTunes（Apple Mobile Device Service） |
| **已实测设备** | iPhone 4 (iOS 4.1)、iPad 2 (iOS 6.1.3)、iPhone 4S (iOS 7.1.1)、iPhone 5 (iOS 8.1.2)、iPod touch 5 (iOS 8.4.1) |
| **系统支持口径** | **iOS 4 / 6 / 7 / 8 + iPad** 真机验证；**iOS 9 / 10 目标支持，尚未实测** |

```powershell
# Release 构建（自动打包主程序、各伴生组件与 toolkit/ 工具链，无需 MSYS2）
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# 快速单元测试门禁（排除 Integration 与 WPF UI 窗口测试）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# WPF UI 冒烟测试（需桌面会话）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui
```

---

## 许可证与说明

- 主程序及配套组件（`1.1.0+`）采用 **PolyForm Noncommercial License 1.0.0**（见 [LICENSE](LICENSE) 与 [COPYRIGHT](COPYRIGHT)）；`v1.0.0` / `v1.0.1` 保持 `GPL-3.0-only`。
- 随附 `aria2c.exe` (1.37.0) 采用 **GPL-2.0**（`toolkit/aria2-LICENSE.txt`）；`libimobiledevice` / `ideviceinstaller` 及其他第三方组件声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `toolkit/LICENSES/`。
- 应用图标由项目作者使用 Gemini 与 ChatGPT 生成。
