# Legacy IPA Manager for Windows

<p>
  <img src="assets/manager-icon.png" width="96" alt="Legacy IPA Manager 图标" />
  <img src="assets/index-icon.png" width="96" alt="IdeviceIndex 图标" />
</p>

**适用于旧版 iOS 设备的 IPA 资料库、兼容性分析与多设备安装管理器**

**简体中文** | [English](README.en.md)

**文档：** [使用指南](使用指南.md) · [User Guide](USER-GUIDE.md) · [IdeviceIndex 组件说明](IdeviceGui/prototype/IdeviceIndex/README.md) · [更新日志](CHANGELOG.md) · [发布说明](RELEASE_NOTES.md)

> 使用 C# / WPF (.NET 10) 开发的 Windows 桌面工具，用于管理大规模本地 `.ipa` 资料库，并通过 USB 向已越狱的旧版 iOS 设备（需安装 AppSync Unified）安装应用。
>
> 非官方第三方工具，与 Apple Inc. 无关联。

| Fluent 深色 | Fluent 浅色 |
|---|---|
| ![Legacy IPA Manager Fluent 深色主界面](assets/screenshots/main-zh-dark.png) | ![Legacy IPA Manager Fluent 浅色主界面](assets/screenshots/main-zh-light.png) |

---

## 核心能力

### 1. 多设备独立并发队列
- **每设备独立串行泵，零全局锁**：已实测 4 台真机同时并发安装互不阻塞。
- **瞬间入队与智能排序**：双击即入队，自动按 **卸载优先 -> `PeakBytes`（压缩 + 解压估算）由大到小 -> 入队先后** 排序。
- **传输前空间预检与清理**：通过独立子进程 `AfcHelper.exe` 清理 `/PublicStaging` 并探测实时可用空间，空间不足自动安全挂起。
- **三段式严格成功判定**：结合 CLI 退出码、`stderr` 扫描与最多 3 次 `ideviceinstaller list --xml` 回读，杜绝 iOS 6/7 假成功。
- **断连自动恢复与安全取消**：USB 拔线自动暂停，重连稳定后恢复；上传阶段取消立即杀进程树，安装阶段取消等待完成并自动清理卸载。

### 2. 超大规模资料库（100,000+ IPA）与离线深解析
- **增量对账与单文件图标库**：SQLite (`WAL`) + NTFS `FileId`/体积/时间追踪；解析 `Info.plist`、解压体积、Mach-O 架构（`armv6`–`arm64`）、来源分类（官方原版 / 重签名 / 砸壳），并将还原后的 CgBI PNG 图标统一存入单文件 SQLite `data\icons.db`（配合字节上限 LRU 内存缓存与视口外自动释放，告别海量散列小文件）。
- **两阶段渐进上屏与快速定位**：超过 500 行时先快速渲染 200 行首屏，同时后台预构建全量行并以 3 ms 时间片渐进接管，消除全表 `Reset` 闪断；支持自适应搜索防抖、同 BundleId 三态显示（主程序默认「相邻」/ 折叠 / 关）、**0–9 / A–Z / #** 字母拼音跳转条、`Shift + 滚轮` 横向滚动、自定义用户分组（`data\groups.json`）、分设备滚动记忆、缺失文件自动识别置灰。

### 3. 硬件级兼容性分析与多维筛选
- **纯离线屏幕适配识别**：从启动图、Storyboard 与图标尺寸提取最高支持设备族（`OG 3.5"` / `3.5"` / `4"` / `4.7"` / `iPad Retina`）。
- **三态兼容性 & 组合高级筛选**：支持 **关闭 / 可装当前 / 已适配该设备** 快速切换，并支持按版本、体积、架构、解析状态与来源进行 AND/OR 组合筛选。
- **已装应用匹配高亮**：独立勾列精准标记当前设备已装的同版本包（绿底 `✓`），平铺模式（同 ID：关）下同时对同 ID 异版本标以白底 `✓`。

### 4. 双语资源与便携零污染
- **统一双语界面（`Strings.resx`）与双套主题**：内置英文与简体中文切换（设置 -> 外观），支持 Fluent（默认，含 Win11 Mica 云母）与经典 Legacy 主题、同 `BundleId` 三态显示（默认相邻 / 折叠 / 关），以及关窗步骤进度显示。
- **零用户目录写入**：数据库、缓存与日志严格写入程序目录下的 `data`、`cydownload`、`web`、`index` 与 `logs`，不污染 `%APPDATA%` 或 `%TEMP%`（Microsoft Store 打包版使用商店隔离目录 `LocalState`）。

---

## 配套组件套件

程序目录随附以下独立伴生桌面程序，共用 `IdeviceShared.Core` / `IdeviceShared.Wpf` 基础设施、同一套 Fluent/经典实时换肤、中英双语界面与便携目录隔离机制，均可在主界面启动：

- **`IdeviceIndex.exe`（离线 IPA 索引与下载器）**：支持 30 万行以上索引极速检索、同 ID 分组与 93 个历史 iOS 版本比较筛选；远程索引更新默认强制 HTTPS 与 `.db.sha256` 校验，`aria2c` RPC 密钥改由独立配置文件隔离，下载完成后通过本地命名管道直接导入主程序资料库，详见 [IdeviceIndex 说明](IdeviceGui/prototype/IdeviceIndex/README.md)。
- **`CyDownloadRefresh.exe`（离线 Cydia 源与 `.deb` 管理器）**：支持离线浏览 Cydia APT 软件源、Debian 依赖闭包求解、内容寻址 `.deb` 下载池、整源批量归档下载、自定义分组与 `AutoInstall` 拓扑导出。
- **`SHSHChecker.exe`（SHSH 备份查询伴侣）**：支持带入当前选中设备的机型、架构与 ECID 自动查询 Cydia TSS 与爱思接口的 SHSH 记录，并提供无头 `--pipe` 单行 JSON 模式。
- **`IdeviceWeb.exe`（局域网 Web 与 OTA 伴侣）**：在局域网提供只读资料库浏览与 `itms-services://` OTA 无线安装（带明文 HTTP 风险提示与可选只读 PIN 开关）、本地 Cydia APT 源 `/repo` 以及受 PIN + CSRF 保护的 `/remote` 远程索引下载触发，支持按目录隔离的局域网防火墙放行与关窗清理。
- **`IdeviceUpdater.exe`（独立更新检查组件）**：为便携版/非商店版提供按需启动、空闲自退的 GitHub Releases 新版本检查与配置窗口（Microsoft Store MSIX 打包版自动禁用站外自更新）。

| IdeviceIndex Fluent 深色 | IdeviceIndex Fluent 浅色 |
|---|---|
| ![IdeviceIndex Fluent 深色界面](assets/screenshots/index-zh-dark.png) | ![IdeviceIndex Fluent 浅色界面](assets/screenshots/index-zh-light.png) |

---

## 运行与构建要求

| 项目 | 说明 |
|---|---|
| **系统** | Windows 10 / 11 (x64) |
| **运行环境** | .NET 10 Desktop Runtime（运行）/ .NET 10 SDK（编译）+ Apple iTunes（提供 Apple Mobile Device Service，无需登录 Apple ID） |
| **已实测设备** | iPhone 4 (iOS 4.1)、iPad 2 (iOS 6.1.3)、iPhone 4S (iOS 7.1.1)、iPhone 5 (iOS 8.1.2)、iPod touch 5 (iOS 8.4.1) |
| **系统支持口径** | **iOS 4 / 6 / 7 / 8 + iPad** 真机验证；**iOS 9 / 10 目标支持但尚未实测** |

```powershell
# Release 构建（自动打包 AfcHelper、IdeviceIconHelper、IdeviceIndex、CyDownloadRefresh、SHSHChecker、IdeviceWeb、IdeviceUpdater 与 toolkit/ 工具链）
dotnet build .\IdeviceGui\prototype\IdeviceGui\IdeviceGui.csproj -c Release

# 运行快速单元测试（排除 Integration 与 WPF UI 窗口用例）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release -- --filter-not-trait Category=Integration --filter-not-trait Category=Ui

# 运行 WPF UI 冒烟测试（需桌面会话）
dotnet test .\tests\IdeviceGui.Tests\IdeviceGui.Tests.csproj -c Release -- --filter-trait Category=Ui
```

构建系统会自动回落使用仓库内 `toolkit/`（亦可通过 `-p:ToolkitDir=...` 覆盖），无需额外配置 MSYS2；工具链源码快照见 `third_party/`。

---

## 许可证与图标

- 主程序源码与自制图标（`1.1.0+`）：**PolyForm Noncommercial License 1.0.0**（非商用许可，见 [LICENSE](LICENSE) 与 [COPYRIGHT](COPYRIGHT)）。历史版本（`v1.0.0` / `v1.0.1`）仍保持 `GPL-3.0-only`。
- 内置 `aria2c.exe` (1.37.0)：**GPL-2.0**（`toolkit/aria2-LICENSE.txt`、`toolkit/aria2-SOURCE.txt`）。
- 第三方组件与 `AfcHelper` LGPL-2.1 兼容声明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 与 `toolkit/LICENSES/`。
- 应用图标由项目作者使用 Gemini 与 ChatGPT 绘制生成。
