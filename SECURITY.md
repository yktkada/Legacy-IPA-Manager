# Security Policy / 安全策略

[简体中文](#zh) | [English](#english)

<a id="zh"></a>
## 简体中文

### 支持版本

| 版本 | 支持状态 |
|---|---|
| `1.4.x` | 正在维护 |
| `< 1.4.0` | 不再提供安全更新，请升级至最新 Release |

### 隐私与数据安全模型

- **本地优先与目录隔离**：便携版所有数据库、图标缓存、加密容器与日志均保存于 `<程序目录>\data` 与 `<程序目录>\logs`，不写入 `%APPDATA%` 或 `%TEMP%`；MSIX 商店版隔离至商店 `LocalState`。
- **购买者信息加密**：IPA 中的购买者 Apple ID、购买日期与 FairPlay `sinf.user`（DSID）仅存储于经 Windows DPAPI 加密的 `data\appleid.vault` 中，不写入 `library.db`、日志或设置文件。
- **校验与完整性**：内置 `aria2c.exe` 启动时对照 `aria2.manifest.json` 校验版本与 SHA-256；每个发布包附带 `SHA256SUMS.txt` 供下载后核对。

### 漏洞反馈方式

如果发现安全漏洞（例如敏感信息泄漏、本地提权、路径穿越、命令注入、发布包异常等）：

1. **优先使用私密渠道**：在 GitHub 仓库的 **Security → Advisories → Report a vulnerability** 提交私密报告。
2. 如无法使用私密渠道，请先提一个不包含细节与 PoC 的简短 Issue 请求联系。
3. **请勿**在公开 Issue 中上传 `appleid.vault`、`library.db`、真实 Apple ID、DSID、UDID、ECID、序列号、SSH 密码或未脱敏的日志。

### 不在安全修复范围内的事项

- 爱思助手（i4）非公开第三方接口的可用性、限流或变更；
- 用户自行越狱、安装第三方插件或使用非官方源导致的设备风险；
- 未签名可执行文件在首次运行时触发的 Windows SmartScreen 提示。

---

<a id="english"></a>
## English

### Supported Versions

| Version | Status |
|---|---|
| `1.4.x` | Supported |
| `< 1.4.0` | Unsupported — please upgrade to the latest release |

### Privacy & Security Model

- **Local-first isolation**: Portable builds store databases, icon caches, encrypted vaults, and logs strictly under `<app dir>\data` and `<app dir>\logs` (never `%APPDATA%` or `%TEMP%`). Store/MSIX builds isolate state to `LocalState`.
- **Encrypted purchaser metadata**: Purchaser Apple IDs, purchase dates, and FairPlay `sinf.user` (DSID) values are stored exclusively in DPAPI-encrypted `data\appleid.vault` — never in `library.db`, logs, or settings.
- **Artifact integrity**: Bundled `aria2c.exe` is verified against `aria2.manifest.json` (version and SHA-256), and every release archive includes `SHA256SUMS.txt`.

### Reporting a Vulnerability

If you discover a security issue (such as credential/metadata leakage, local privilege escalation, path traversal, command injection, or tampered release artifacts):

1. **Prefer private disclosure**: use **Security → Advisories → Report a vulnerability** on GitHub.
2. If private advisories are unavailable, open a brief Issue without exploit details or PoCs asking for a private contact path.
3. **Never** attach `appleid.vault`, `library.db`, real Apple IDs, DSIDs, UDIDs, ECIDs, serial numbers, SSH passwords, or unsanitized logs in a public Issue.

### Out of Scope

- Availability, rate limits, or breaking changes of the unofficial third-party i4 SHSH API.
- Device risks introduced by jailbreaking, third-party tweaks, or unofficial APT repositories.
- Windows SmartScreen warnings on unsigned release binaries.
