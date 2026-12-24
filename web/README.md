# CyDownload Web

纯静态、零后端的旧版 iOS Cydia 软件源检索与依赖求解工具，托管于 GitHub Pages（`/Legacy-IPA-Manager/`）。

## 功能

- **内置 5 源冻结快照**：`saurik` / `bigboss` / `aptgs` / `julioverne` / `cokepokes`（约 1.1 万个包，紧凑数组 JSON，gzip 约 1.13 MB；索引产物不提交到 `main`，由 `pages.yml` 构建时生成）。
- **依赖闭包求解 + 拓扑排序**：TypeScript 移植桌面端 `CyDownloadRefresh` 核心求解器（`dpkg` 版本比较、`Depends`/`Pre-Depends`/`Provides`、回溯 DFS、`firmware` 伪包隔离、Tarjan 环检测）。
- **一键复制下载清单**：纯 URL 列表、`aria2c`（含 `SHA256` 与 `Telesphoreo` UA）、`curl`、`PowerShell` 脚本（规避 HTTPS 页面拦截 HTTP 老源直链）。
- **临时添加软件源 / 导入导出**：支持 URL 直拉（遇 CORS/HTTP 拦截时给出 `curl` 兜底）及本地 `Packages` / `.gz`（原生 `DecompressionStream`）/ `.bz2`（按需动态加载解码器）/ `.json` 导入，支持导出单源或全量合并索引。
- **设备预设管理**：内置 4 台实测机型参数，支持编辑、新建、复制、删除、导入 `dpkg/status` 及恢复默认（`localStorage` 持久化）。
- **双语（简中默认 / English）+ 浅色/暗色主题** + **固定行高虚拟滚动**。

## 本地开发

```bash
# 生成本地测试索引（可从本地 archive.db 或在线抓源）
python scripts/build_index.py --from-db <path-to-archive.db>
# 或
python scripts/build_index.py --live --allow-partial

# 测试 / 类型检查 / 构建
npm install
npm test
npm run build
npm run preview
```

## 部署

使用仓库根目录 `.github/workflows/pages.yml` 通过 `actions/deploy-pages` 部署到 GitHub Pages。**无定时更新**，如需刷新冻结源索引，在 GitHub Actions 手动点击 **Run workflow** 即可。
