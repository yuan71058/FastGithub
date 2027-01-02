# FastGithub v2.7.5 发布说明（维护发布版）

发布日期：2027-01-02

本版本为维护发布版：版本号更新至 2.7.5，沿用 v2.7.3 的静态资源完整缓冲、按请求阶段实测吞吐排序候选 IP 等修复，并新增浏览器旧 IP 直连提示与「更新 IP 时刷新系统 DNS 缓存」可选开关，重新编译五平台发布包并更新自动更新清单。

## 一、更新内容

### 1. 浏览器旧 IP 直连提示（不结束浏览器）

- 后端新增 `/browserBypass` 检测接口：通过系统 TCP 连接表检查浏览器进程（Chrome、Edge、Firefox 等）是否绕过 FastGithub 直连 GitHub/Fastly 真实 IP。
- UI 每 10 秒检查一次；发现浏览器使用缓存的旧 IP 直连 GitHub 时，只更新状态栏并在托盘弹出气泡提醒「请完全关闭并重新打开浏览器」，5 分钟内不重复打扰，**不会结束或重启浏览器**。

### 2. 更新 IP 时可选刷新系统 DNS 缓存

- 设置页「IP 更新」新增「更新 IP 时同时刷新 Windows 系统 DNS 缓存」开关，默认关闭。
- 开启后，每次更新 IP 成功时会一并调用系统 `DnsFlushResolverCache` 清理系统 DNS 缓存，并在完成提示中显示「已刷新系统DNS缓存」。
- 浏览器自身的旧 IP/连接缓存无法由系统接口清理，仍建议按提示完全重启浏览器。

### 3. 界面设置跨版本保留

- 新版本首次启动且当前版本尚无配置时，自动调用 `Settings.Default.Upgrade()` 迁移旧版本 `user.config` 并保存。
- 「在托盘弹出气泡提醒」「更新 IP 时同时刷新 Windows 系统 DNS 缓存」等勾选状态在重启与后续升级后保持原状态。

### 4. 版本号

- 2.7.3 → **2.7.5**（`Directory.Build.props`、UI 与后端可执行文件统一为 2.7.5）。

### 5. 发布包与自动更新

- 重新编译五个平台自包含单文件发布包：
  - Windows x64（含 UI，`FastGithub.UI.exe` 使用 Costura.Fody 合并依赖）
  - Linux x64
  - Linux arm64
  - macOS x64
  - macOS arm64
- 更新仓库根 `latest.json`（版本号 2.7.5、tag `v2.7.5`、五平台资产大小与 SHA-256）。
- 重新生成 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig` 并校验通过。
- 同步更新 README 版本徽章、更新日志与发布说明。

## 二、升级说明

- 版本号：2.7.3 → **2.7.5**；配置与 `ipaddresses.json` / `dnsendpoints.json` 快照格式未变，旧快照可直接复用。
- 已在 2.7.x 的用户：可直接使用托盘右键或设置页「检查更新」，程序会从本仓库 `latest.json`（`yuan71058/FastGithub`）获取 2.7.5 并自动完成下载、校验、替换与重启（只替换程序文件，保留 `appsettings*` 配置）；也可手动下载 `fastgithub_win-x64.zip` 解压覆盖运行目录后重启 `FastGithub.UI.exe`。
- 2.7 及更早版本：请先升级到 2.7.1，或直接下载 2.7.5 完整包覆盖。

## 三、下载

- Gitee 发行版（推荐国内使用）：<https://gitee.com/yuan71058/fast-github/releases>
- GitHub Releases：<https://github.com/yuan71058/FastGithub/releases>
- 自动更新通道：仓库根 <https://github.com/yuan71058/FastGithub/blob/master/latest.json>（对应 Release v2.7.5）

| 平台 | 文件 | 大小 |
|---|---|---|
| Windows x64（含 UI） | `fastgithub_win-x64.zip` | 17.20 MB |
| Linux x64 | `fastgithub_linux-x64.zip` | 16.58 MB |
| Linux arm64 | `fastgithub_linux-arm64.zip` | 15.81 MB |
| macOS x64 | `fastgithub_osx-x64.zip` | 16.65 MB |
| macOS arm64 | `fastgithub_osx-arm64.zip` | 15.97 MB |

校验文件：`SHA256SUMS.txt`、`SHA256SUMS.txt.sig`

## 四、已知问题

- 部分网络出口到 Fastly 网段（`151.101.x`、`185.199.x`）仍可能存在丢包/限速，较大静态资源加载会偏慢；本版本已包含 v2.7.3 的完整缓冲、重试与按吞吐选入口逻辑。
- 无管理员 PAC 降级模式、自动升级等既有说明见 `RELEASE_v2.7.1.md` 与 `README.md`，本次未改动。
