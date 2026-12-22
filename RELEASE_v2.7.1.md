# FastGithub v2.7.1 发布说明（累计 v2.7 + v2.7.1）

发布日期：2026-12-22

本版本为 **累计发布版**，包含 v2.7 的全部更新与 v2.7.1 的自动升级改造：

- **v2.7**：完成 P0/P1/P2 三组能力——HTTP 响应层校验与假边缘拉黑、候选池按域名族隔离、GitHub 官方 IP 段同步、网段分散取样、请求阶段首字节/吞吐超时切换候选、IPv6 路由闸门与 raw/pages IPv6 候选、无管理员 PAC 降级模式、发布包签名校验；同时修复「下载源码为 zip 跳转 404」的问题。
- **v2.7.1**：移除「校验升级包」菜单，托盘与设置页「检查更新」改为直接读取本仓库根目录 `latest.json` 更新清单并在程序内完成下载、校验、替换与重启；新增「自动检查并安装更新」开关，不跳转浏览器。

## 一、v2.7.1 本版更新（自动升级改造）

### 自动升级（基于仓库根 latest.json）

- **更新清单**：仓库根目录 `latest.json`，默认清单地址 `https://raw.githubusercontent.com/yuan71058/FastGithub/master/latest.json`（兜底 `releases/latest/download/latest.json`），GitHub 域名自动尝试国内镜像后回退直连；清单读取总预算 35 秒，避免线路异常时长时间卡住。
- **检查入口**：托盘右键与设置页按钮统一为「检查更新」，点击后直接检查并在程序内提示升级，不再打开 Gitee/GitHub 页面；设置页新增「自动检查并安装更新」（默认开启：启动约 30 秒后首次检查，之后每 12 小时）。
- **资产选择与下载**：严格匹配 `win-x64` 资产，要求文件名合法、`size` 为正整数、`sha256` 为 64 位十六进制；支持 `.part` 断点续传，下载后校验大小与 SHA-256，失败自动尝试下一个候选地址。
- **替换与回滚**：校验通过后解压并启动独立 PowerShell 升级脚本，等待 FastGithub UI、后端与 dnscrypt-proxy 退出，备份旧文件后覆盖，跳过根目录 `appsettings*` 配置；失败时从备份回滚并重新启动旧版本；过程写入程序目录 `logs/update.log`。可通过环境变量 `FASTGITHUB_UPDATE_MANIFEST_URL` 覆盖清单地址用于测试。
- **移除旧校验菜单**：删除托盘「校验升级包」与 `UpdateVerifier` 实现；发布目录仍保留 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig` 供发布前用 `tools/verify-release.ps1` 复核，程序内自动升级改为直接校验仓库根 `latest.json` 声明的 `size` 与 SHA-256。

### 文档同步

- README、CODE_WIKI 与本发布说明已同步自动升级、设置项、日志位置及版本号说明。

## 二、v2.7 更新（累计包含）

### P0：探测校验与候选池隔离

- **HTTP 响应层校验**：TCP+TLS 握手成功后按域名族继续校验 HTTP 响应：
  - GitHub 网页族（`github.com`、`www.github.com`、`gist.github.com`、`githubstatus.com`）：`GET /` 返回 2xx/3xx/429 视为正常，其余 4xx/5xx 判定为假边缘。
  - `api.github.com`：`GET /meta` 返回 2xx/429 视为正常，3xx/4xx/5xx 判定为假边缘，避免错误边缘把 `/meta` 301 跳转到 `github.com/meta`。
  - `codeload.github.com`：`HEAD /octocat/Hello-World/zip/refs/heads/master` 仅 200/429 视为正常，301/302/404/5xx 判定为假边缘，避免源码 zip 请求被 301 到 `github.com/.../zip/` 后返回 404。
  - `uploads.github.com`：`POST /` 返回 301 或 5xx 判定为假边缘，2xx/3xx/4xx（非 301）视为正常。
  - `raw.githubusercontent.com` 等用户内容、`githubassets` 与 Pages 族只做 TLS 校验，不因根路径状态码误杀。
  - HTTP 校验超时只降级为 TLS 可用，不拉黑。
- **假边缘短期拉黑 15 分钟**：按「域名+IP」记录，不随手动刷新清空。
- **候选池按域名族隔离**：新增 `HostFamilies` 分类，主站、`*.githubusercontent.com`、`*.githubassets.com`、`*.github.io`、`uploads.github.com` 各自使用独立种子；`codeload.github.com` 不使用会混入主站 IP 的第三方 hosts 源；探测缓存与失败拉黑也按域名隔离，避免同一 IP 在不同域名族间互相污染。

### P1：官方 IP 段、网段分散与请求阶段超时

- **同步 `api.github.com/meta`**：后台服务启动后立即同步、之后每 6 小时同步一次；解析官方 `/32` 及 `/24~/30` 网段的可用 IPv4 候选，仅注入主站/API 与 Pages 族，缓存到 `githubmeta.txt`，失败保留旧数据。
- **探测取样按网段分散**：单域名候选超过 16 个时按 /24（IPv6 按 /48）网段轮流取样，避免集中在同一网段。
- **请求阶段首字节/吞吐看门狗**：新增 `RequestWatchdogStream`，首字节超过 10 秒、读取空闲超过 12 秒或 10 秒窗口内吞吐不足 4KB 即中断连接，并按域名上报该候选失败；GET/HEAD/OPTIONS 安全方法由反向代理自动切换下一个候选重试（最多 3 次尝试）。

### P2：IPv6、PAC 降级与签名校验

- **IPv6 路由闸门**：通过 UDP 路由探测判断本机是否有 IPv6 出网能力（5 分钟缓存）；只有 raw/用户内容与 Pages 族且在具备 IPv6 路由时才加入 `2606:50c0:8000~8003::154/153` IPv6 候选，主站与上传入口保持 IPv4。
- **无管理员 PAC 降级模式**：Windows 未以管理员运行时不再加载 WinDivert 驱动，改为监听本地 HTTP 代理（默认 `127.0.0.1:38457`）并通过 `http://127.0.0.1:45678/proxy.pac` 提供 PAC；后台自动写入当前用户 `AutoConfigURL` 并暂存/恢复原代理设置；CA 证书在无法写入本机受信任根时退回当前用户受信任根。管理员环境可通过 `FASTGITHUB_PAC_FALLBACK=1` 强制验证该模式。
- **升级包签名校验（发布产物）**：发布目录附带 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig`（RSA-2048 + SHA-256），用于发布前复核。
  - 项目内提供 `tools/sign-release.ps1`（签名，使用本地私钥 `tools/release-signing.key.xml`，已加入 `.gitignore` 不提交）与 `tools/verify-release.ps1`（使用公钥复核）。

### 源码 zip 下载 404 修复

GitHub 源码 zip 的真实下载链路为：`github.com/<owner>/<repo>/archive/refs/heads/<branch>.zip` 返回 302 跳转到 `codeload.github.com/<owner>/<repo>/zip/refs/heads/<branch>`；`codeload.github.com` 只有专用边缘 IP 能提供归档下载，若请求落到 `github.com` 主站边缘 IP，会被 301 到 `github.com/<owner>/<repo>/zip/refs/heads/<branch>`，该地址不存在，最终返回 404。

- **原因**：`codeload.github.com` 的正确边缘与错误边缘对根路径 `GET /` 都返回 301 到 `github.com`，无法用 Web 族根路径判据区分；同时第三方 hosts 源会把主站 IP 填到 codeload 下。
- **修复**：codeload 改用真实归档路径 `HEAD /octocat/Hello-World/zip/refs/heads/master` 探测（仅 200/429 通过，301/302/404/5xx 判假边缘并拉黑 15 分钟）；不再使用第三方 hosts 源，候选改为 DNS 加已验证边缘种子 `20.205.243.165`、`20.6.7.16`、`57.155.223.241`、`20.247.166.65`，并移除错误主站种子 `20.27.177.113`、`20.26.156.215`。
- **实测**：修复前 `https://github.com/yuan71058/update-channel/archive/refs/heads/main.zip` 经代理最终 404；修复后最终 200，落在 `https://codeload.github.com/yuan71058/update-channel/zip/refs/heads/main`，真实归档可正常下载。
- **注意**：`https://github.com/<owner>/<repo>/zip/refs/heads/<branch>` 不是 GitHub 的合法地址（始终 404），正确入口是 `https://github.com/<owner>/<repo>/archive/refs/heads/<branch>.zip`；如果之前访问过错误边缘，浏览器可能缓存了 codeload 的 301 跳转，升级后清除 `codeload.github.com` 缓存或使用无痕窗口重试即可。

### 候选快照失效

- `ipaddresses.json` 增加版本与快照格式修订标记，旧快照会自动失效并重新解析，避免旧 codeload 错误候选残留。

## 升级说明

- 版本号：2.6.3 → 2.7 → **2.7.1**；`ipaddresses.json` 带版本与快照格式修订标记，旧快照会自动失效并重新解析。
- 已在 2.7 的用户：可直接使用托盘右键或设置页「检查更新」，程序会从本仓库 `latest.json`（`yuan71058/FastGithub`）获取 2.7.1 并自动完成下载、校验、替换与重启；也可直接覆盖运行目录下的 `fastgithub.exe`、`FastGithub.UI.exe` 与 `README.md` 后重启 `FastGithub.UI.exe`。
- 2.6.3 及更早版本：需先手动下载并覆盖升级到 2.7.1。
- 管理员模式继续使用 DNS/TCP 透明拦截；非管理员模式自动切换为本地 HTTP 代理 + PAC，无需安装驱动。
- 下载升级包后可用发布目录附带的 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig` 手动复核；程序内「检查更新」会直接按仓库根 `latest.json` 校验 `size` 与 SHA-256 后完成升级，无需手动覆盖。

## 下载

- Gitee 发行版（推荐国内使用）：<https://gitee.com/yuan71058/fast-github/releases>
- GitHub Releases：<https://github.com/yuan71058/FastGithub/releases>
- 自动更新通道：仓库根 <https://github.com/yuan71058/FastGithub/blob/master/latest.json>（对应 Release v2.7.1）

| 平台 | 文件 | 大小 |
|---|---|---|
| Windows x64（含 UI） | `fastgithub_win-x64.zip` | 17.40 MB |
| Linux x64 | `fastgithub_linux-x64.zip` | 16.76 MB |
| Linux arm64 | `fastgithub_linux-arm64.zip` | 16.03 MB |
| macOS x64 | `fastgithub_osx-x64.zip` | 16.78 MB |
| macOS arm64 | `fastgithub_osx-arm64.zip` | 16.14 MB |

校验文件：`SHA256SUMS.txt`、`SHA256SUMS.txt.sig`

## 已知问题

- 部分网络出口到 Fastly 网段（`151.101.x`、`185.199.x`）仍存在严重丢包或端口超时；本版本请求看门狗会在慢连接时中断并切换候选，但线路完全不通时仍需更换网络出口或稍后重试。
- 无管理员 PAC 降级模式依赖当前用户 WinINet 代理设置（`AutoConfigURL`），仅对使用系统代理设置的浏览器/组件生效；Firefox 等独立代理实现需手动将代理设为 `127.0.0.1:38457` 或使用系统代理。
- 公共 DNS/线路短时抖动时浏览器可能停留在 `ERR_CONNECTION_TIMED_OUT` 或旧的源码 zip 404 错误页；网络恢复后需刷新页面，旧的 codeload 301 需清除缓存或使用无痕窗口重试。关闭 `FastGithub.UI.exe` 窗口会同时结束后端进程，重新打开 UI 即可。