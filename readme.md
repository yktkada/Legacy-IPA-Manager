# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="92" alt="Legacy IPA Manager 图标" />
  <img src="assets/index-icon.png" width="92" alt="IdeviceIndex 图标" />
</p>

**适用于旧版 iOS 设备的离线 IPA 资料库、屏幕适配筛选与多设备安装工具**

**当前版本 1.3.0** · **[下载 Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases)** · [更新日志](CHANGELOG.md)

基于 C#、WPF 与 .NET 10 开发的 Windows 桌面工具，用于整理本地 `.ipa` 资料库，并通过 USB 向已越狱且安装 AppSync Unified 的旧版 iOS 设备安装应用；配套的四个辅助工具分别提供离线索引下载、Cydia 软件源管理、SHSH 查询与局域网 Web 安装能力。

非官方第三方工具，与 Apple Inc. 无关。详细用法见 [简体中文使用指南](使用指南.md)、[English User Guide](USER-GUIDE.md)、[更新日志](CHANGELOG.md) 与 [IdeviceIndex 说明](IdeviceGui/prototype/IdeviceIndex/README.md)。

| Fluent 深色 | Fluent 浅色 |
|---|---|
| ![Legacy IPA Manager Fluent 深色主界面](assets/screenshots/main-zh-dark.png) | ![Legacy IPA Manager Fluent 浅色主界面](assets/screenshots/main-zh-light.png) |

---

## 下载与安装

从 [Releases](https://github.com/yktkada/Legacy-IPA-Manager/releases) 下载最新压缩包（提供需系统预装 .NET 10 桌面运行时的轻量版，以及自带运行时的自包含版）。解压到可写目录后运行 `IdeviceGui.exe`，数据库、图标缓存与日志都会保存在程序目录内部。

使用前电脑需安装 Apple iTunes（提供 Apple Mobile Device Service 驱动）；目标设备需已越狱并安装 AppSync Unified。未签名的可执行文件首次运行可能会触发 Windows SmartScreen 拦截，手动允许运行即可。

---

## 套件组成

主程序与配套工具各自作为独立进程运行，共用 `IdeviceShared.Core` / `IdeviceShared.Wpf` 基础设施、同一套主题、中英双语界面与便携数据目录。主程序自身不发起网络请求，需要联网的功能均拆分在对应的配套工具中。

| 工具 | 定位 | 主要用途 | 联网行为 |
|---|---|---|---|
| **`IdeviceGui.exe`** | 主程序 | 本地资料库、屏幕适配筛选、多设备独立队列安装与卸载 | 不联网 |
| **`IdeviceIndex.exe`** | 索引与下载 | 浏览大型离线索引（实测 30 万行以上）、`aria2c` 校验下载并自动入库 | 是（索引更新默认 HTTPS） |
| **`CyDownloadRefresh.exe`** | Cydia 软件源 | APT 源索引同步、Debian 依赖闭包求解、`.deb` 去重缓存池与 `AutoInstall` 导出 | 是 |
| **`SHSHChecker.exe`** | SHSH 查询 | 爱思 + Cydia 联合查询、批量下载与无头 `--pipe` JSON 输出 | 是 |
| **`IdeviceWeb.exe`** | 局域网 Web | 只读资料库浏览、OTA 安装、`/repo` 软件源与 `/remote` 远程触发下载 | 仅局域网（私网 IP） |
| **`IdeviceUpdater.exe`** | 更新检查 | 检查 GitHub Releases 新版本与更新设置（按需常驻/空闲自退；MSIX 商店版自动禁用） | 是（HTTPS） |

---

## 主要功能

- **增量离线扫描**：扫描时记录路径、NTFS `FileId`、文件大小与修改时间做增量对账，未变动的文件不会重复解包读取；仅对新增或修改的 `.ipa` 解析 `Info.plist`、解压体积、Mach-O 架构、CgBI PNG 图标以及原版 / 重签名 / 砸壳来源标识。列表默认按**安装后体积**降序排列，方便在老设备有限存储空间下筛选取舍。
- **屏幕适配与兼容性筛选**：除核对 `MinimumOSVersion` 与设备类别外，还会离线提取安装包内的启动图、Storyboard 与图标尺寸，结合已连接设备的 `HardwareModel` 与 `ProductType` 判断最高支持的屏幕档位（覆盖 3.5 寸、3.5 寸 Retina、4 寸、4.7 寸、iPad 及 iPad Retina），将「可安装」与「已适配当前设备屏幕」拆开筛选，并支持多条件组合高级筛选。
- **多设备并发安装队列**：每台连接的设备拥有独立的串行任务队列，多台同时安装互不阻塞；双击行即可后台入队，按卸载优先、安装峰值占用从大到小排序；传输前调用独立子进程 `AfcHelper.exe` 清理 `/PublicStaging` 并检测剩余存储空间，空间不足时挂起该设备队列；安装与卸载后结合退出码、`stderr` 与最多 3 次 `ideviceinstaller list --xml` 回读核对结果，支持 USB 断开重连后自动恢复。
- **同 BundleId 展示与自定义分组**：提供「相邻」「折叠」「关」三种同 ID 排列模式；最左侧勾列标记当前设备已安装的同版本包（平铺模式下亦标记同 ID 异版本）；支持跨盘自定义分组，文件从磁盘移除后列表会置灰保留记录。
- **快捷键与字母定位**：右键菜单与列表支持单字母及 `Ctrl + Alt + 字母` 快捷键，覆盖字段复制、定位文件、强制安装、分组管理、缺失处理与 `Ctrl + L` 开关日志栏；列表上方配有 `0–9`、`A–Z`、`#` 拼音首字母定位条，横向被裁切的列可用 `Shift + 滚轮` 滚动查看。

---

## 性能与存储设计

- **10 万行级大列表与两阶段启动上屏**：针对 10 万行资料库与 `IdeviceIndex` 30 万行索引做过专项优化。主程序超过 500 行时启用两阶段启动上屏（先快速呈现前 200 行首屏，随后后台预构建全量行并以时间片渐进接管，避免全表 `Reset` 重建导致的闪断卡顿）；超过 2,000 行的筛选、排序与同 ID 重组自动在后台执行，配合自适应搜索防抖、中文输入法合成期间跳过中间过滤、增量差分刷新与空闲期控件预热，保障列表大拖滚动条与多选操作流畅。
- **单文件图标库与目录隔离**：表格启用行列按项虚拟化、容器复用与悬停提示懒加载；图标缓存采用单文件 SQLite `data\icons.db`（取代海量散列小文件，显著提升迁移速度与磁盘利用率），内存侧配合字节上限 LRU 缓存与视口外自动释放；启动偏好通过 `data\startup-prefs.ini` 加速建窗，历史日志自动保留最近 7 天。便携模式下所有数据库、缓存与日志统一写入程序目录下的 `data`、`cydownload`、`web`、`index` 与 `logs`，不写入 `%APPDATA%` 或 `%TEMP%`（Microsoft Store 打包版会自动隔离至商店 `LocalState` 目录）。

---

## 配套工具说明

以下四个独立程序随主程序一同分发，均可从主界面工具栏直接启动，沿用相同的 Fluent/经典主题与中英双语界面：

- **`IdeviceIndex.exe`**：与主程序共用虚拟化表格、拼音定位、同 ID 三态及快捷键方案，用于浏览离线 IPA 索引（实测 30 万行以上）并下载入库；远程索引更新默认强制使用 HTTPS 并核对 `.db.sha256`，每次启动内置 `aria2c` 1.37.0 前会验证文件版本与 SHA-256，RPC 密钥通过独立临时配置文件传递；下载完成后经命名管道 `IdeviceGui.Import.v1` 通知主程序对账入库，内置设备族与 93 个历史 iOS 版本比较筛选。
- **`CyDownloadRefresh.exe`**：Cydia APT 软件源管理与 `.deb` 下载工具，支持刷新源索引、求解 Debian 依赖闭包、通过 SHA-256 内容寻址缓存池去重保存 `.deb`、自定义分组、整源批量归档以及按拓扑顺序导出 `AutoInstall` 目录。
- **`SHSHChecker.exe`**：SHSH 备份查询工具，从主程序打开时自动带入选中设备的机型、架构与 ECID（通过 stdin 传入，不在命令行暴露参数）发起爱思与 Cydia 联合查询，另支持无头 `--pipe` 单行 JSON 输出。
- **`IdeviceWeb.exe`**：局域网 Web 服务，提供只读资料库浏览、iOS 7.1+ HTTPS `itms-services://` OTA 安装（含明文 HTTP 风险提示与可选只读 PIN 开关）、本地 `/repo` Cydia APT 软件源以及受 PIN + CSRF 保护的 `/remote` 远程索引下载触发，支持按程序目录隔离添加与清理局域网防火墙规则。

| IdeviceIndex Fluent 深色 | IdeviceIndex Fluent 浅色 |
|---|---|
| ![IdeviceIndex Fluent 深色界面](assets/screenshots/index-zh-dark.png) | ![IdeviceIndex Fluent 浅色界面](assets/screenshots/index-zh-light.png) |

---

## 界面细节

- **主题与双语**：提供 Fluent 深色、浅色与 Windows 11 Mica 外观，同时保留经典 Legacy 主题与中英双语切换，外观修改可实时预览。
- **布局与状态提示**：左侧 7 px 分组色带与勾列保留独立底色，不被整行选中背景或队列状态色遮挡；隐藏常规粗横向滚动条并在窄窗下自适应收缩，通过 `Shift + 滚轮` 横向滚动；设备页签用背景填充比例表示队列进度，关闭窗口等待后台任务收尾时标题栏会显示当前收尾步骤。

---

## 支持范围与构建校验

| 项目 | 说明 |
|---|---|
| 操作系统 | Windows 10 / 11，64 位 |
| 运行与构建环境 | .NET 10 桌面运行时 / .NET 10 SDK，以及提供 Apple Mobile Device Service 的 Apple iTunes（无需登录 Apple ID） |
| 实测设备（部分） | iPhone 4 (iOS 4.1)、iPad 2 (iOS 6.1.3)、iPhone 4S (iOS 7.1.1)、iPhone 5 (iOS 8.1.2)、iPod touch 5 (iOS 8.4.1) |
| 覆盖系统 | iOS 4–10 均已真机验证（上表为部分已测试机型） |

```powershell
# 构建主程序 Release，自动捆绑 AfcHelper、IdeviceIconHelper、IdeviceIndex、CyDownloadRefresh、SHSHChecker、IdeviceWeb、IdeviceUpdater 与 idevice-toolkit
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release --nologo

# 运行快速单元测试门禁（排除 Integration 与 WPF UI 窗口测试）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# 运行 WPF UI 冒烟测试门禁（需桌面会话）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release --nologo -- --filter-trait Category=Ui
```

## 许可与资产说明

- 主程序及配套组件 1.1.0 及以上版本采用 **PolyForm Noncommercial License 1.0.0**，完整条款见 [LICENSE](LICENSE)。
- 随附 `aria2c.exe` 1.37.0 采用 **GPL-2.0**，声明与源码信息见 `idevice-toolkit/aria2-LICENSE.txt` 与 `idevice-toolkit/aria2-SOURCE.txt`；其他第三方组件声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
- 自定义应用图标由项目作者使用 Gemini 与 ChatGPT 生成。
