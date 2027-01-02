# FastGithub v2.7.6 发布说明（旧 IP 提示修复版）

发布日期：2027-01-02

本版本为修复发布版：版本号更新至 2.7.6，修复浏览器旧 IP 直连提示被微软 Azure 大网段误触发而反复弹出的问题，并将该提示并入「在托盘弹出气泡提醒」开关，重新编译五平台发布包并更新自动更新清单。

## 一、更新内容

### 1. 修复旧 IP 提示反复误报

- 根因：浏览器直连检测此前遍历 GitHub meta 的全部网段字段，其中 `actions` 等字段包含微软 Azure 大网段（如 `4.207.44.0/25`、`74.151.128.0/17`、`104.208.0.0/19`），Edge 连接 `*.events.data.microsoft.com` 等微软遥测服务时被误判为浏览器直连 GitHub 旧 IP。
- 修复：`GitHubMetaService.ParseCidrs` 只解析 `web` / `api` / `git` / `pages` 四个精确列表，不再纳入 `actions` / `codespaces` / `copilot` 等字段的大网段。

### 2. 旧 IP 提示归入气泡提醒开关

- 「设置 → 提醒 → 在托盘弹出气泡提醒」关闭后，不再检测也不再提示浏览器直连 GitHub 旧 IP（主窗口状态栏和托盘气泡都不会出现）；开启时照常提示。
- 不再新增独立的旧 IP 提示复选框。

### 3. 版本号

- 2.7.5 → **2.7.6**（`Directory.Build.props`、UI 与后端可执行文件统一为 2.7.6）。

### 4. 发布包与自动更新

- 重新编译五个平台自包含单文件发布包：
  - Windows x64（含 UI，`FastGithub.UI.exe` 使用 Costura.Fody 合并依赖）
  - Linux x64
  - Linux arm64
  - macOS x64
  - macOS arm64
- 更新仓库根 `latest.json`（版本号 2.7.6、tag `v2.7.6`、五平台资产大小与 SHA-256）。
- 重新生成 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig` 并校验通过。
- 同步更新 README 版本徽章与更新日志。

## 二、升级说明

- 版本号：2.7.5 → **2.7.6**；配置与 `ipaddresses.json` / `dnsendpoints.json` 快照格式未变，旧快照可直接复用。
- 已在 2.7.x 的用户：可直接使用托盘右键或设置页「检查更新」，程序会从本仓库 `latest.json`（`yuan71058/FastGithub`）获取 2.7.6 并自动完成下载、校验、替换与重启（只替换程序文件，保留 `appsettings*` 配置）；也可手动下载 `fastgithub_win-x64.zip` 解压覆盖运行目录后重启 `FastGithub.UI.exe`。

## 三、下载

- Gitee 发行版（推荐国内使用）：<https://gitee.com/yuan71058/fast-github/releases>
- GitHub Releases：<https://github.com/yuan71058/FastGithub/releases>
- 自动更新通道：仓库根 <https://github.com/yuan71058/FastGithub/blob/master/latest.json>（对应 Release v2.7.6）

| 平台 | 文件 | 大小 |
|---|---|---|
| Windows x64（含 UI） | `fastgithub_win-x64.zip` | 17.17 MB |
| Linux x64 | `fastgithub_linux-x64.zip` | 16.55 MB |
| Linux arm64 | `fastgithub_linux-arm64.zip` | 15.79 MB |
| macOS x64 | `fastgithub_osx-x64.zip` | 16.62 MB |
| macOS arm64 | `fastgithub_osx-arm64.zip` | 15.96 MB |

校验文件：`SHA256SUMS.txt`、`SHA256SUMS.txt.sig`

## 四、已知问题

- 部分网络出口到 Fastly 网段（`151.101.x`、`185.199.x`）仍可能存在丢包/限速，较大静态资源加载会偏慢；已包含 v2.7.3 的完整缓冲、重试与按吞吐选入口逻辑。
- 无管理员 PAC 降级模式、自动升级等既有说明见 `RELEASE_v2.7.1.md` 与 `README.md`，本次未改动。
