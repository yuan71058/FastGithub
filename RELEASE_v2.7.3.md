# FastGithub v2.7.3 发布说明（仓库页刷新修复）

发布日期：2026-12-31

本版本针对用户反馈「打开 GitHub 仓库页时 Releases / Sponsor this project / Packages / Contributors / Languages 一直显示骨架屏、刷新不出来」做根因修复。

## 一、根因（来自日志、抓包与无头浏览器验证）

| # | 根因 | 现象 |
|---|------|------|
| 1 | 仓库首页是 React 流式页面，HTML 正常返回后侧栏与文件提交信息等延迟请求（`/_sidebar`、`/tree-commit-info`、`/_sidebar/sponsors`、`/recently-touched-branches` 等）只在浏览器端 JS 水合后才发起；首页 JS 来自 `github.githubassets.com`（Fastly），本机到 Fastly 段限速严重（2~30KB/s） | HTML 能正常打开，但延迟请求从未发起（日志里连 `/tree-commit-info` 都没有），骨架一直存在 |
| 2 | 旧实现流式转发时响应头先发，看门狗 15 秒空闲超时会中断连接 | 浏览器收到被截断的 200 JS（实测 461197 字节只下到 113816 就 reset），页面脚本失败无法水合 |
| 3 | 候选 IP 只按握手时延排序，握手快但吞吐极低的 IP（如 185.199.111.215）会被反复选中 | 大体积 JS/CSS 总是传到一半被截断，刷新多次也不恢复 |

## 二、修复内容

### 1. 静态资源完整缓冲后再转发（`FastGithub.Http/HttpClientHandler.cs`）

- 对 `HostFamilies.Assets`（githubassets）的 GET、200、Content-Length 1..8MB 响应，先完整读入内存（`ReadFullContentAsync`，短读抛 `IOException`），替换为 `ByteArrayContent` 并保留原响应头再交给 YARP。
- 中途超时/截断在发出响应前即被捕获，最多重试 3 次；每次失败已 `ReportFailure`，下次连接换候选 IP。
- 重试使用 `CloneRequest` 克隆请求（GET 无 body），并复制 `request.Options`（含 `RequestContext`），避免报「请先调用 SetRequestContext」。

### 2. 按真实吞吐排序候选 IP（`FastGithub.DomainResolve`）

- `IDomainResolver` 新增 `ReportThroughput(DnsEndPoint, IPAddress, long bytes, TimeSpan elapsed)`。
- `DomainResolver` 按 `(endPoint, IP)` 记录请求阶段实测吞吐（10 分钟过期，`ThroughputSample`）；`ResolveAsync` 把有采样 IP 按吞吐降序排前、无采样保持原序在后；`ReportFailure(endPoint, address)` 时移除该 IP 的吞吐采样。
- `RequestWatchdogStream` 在连接 Dispose 时按累计字节/耗时上报真实吞吐（累计 ≥64KB 且非失败连接才上报），新增 `ReportThroughput()`。
- `FastGithub.DomainResolve.csproj` 增加 `<InternalsVisibleTo Include="FastGithub.Http" />` 以复用 `HostFamilies`。

### 3. 版本号

- 2.7.2 → **2.7.3**。

## 三、验证

- 经 FastGithub 直连 `https://github.githubassets.com/assets/core-ecc944df721024a4.js` 两次均 200，大小 = 461197 字节，SHA-256 一致。
- 无头 Chrome（CDP）加载 `https://github.com/Niko1221/Strata`：最终 `.Skeleton` 数量为 0，侧栏完整显示 Releases 101、Sponsor this project、Packages、Contributors 580、Languages（C++ 48.5% / Cuda 18.5% / Python 17.3% / JavaScript 8.5% / Metal 2.3% / TypeScript 2% / Other 2.9%），文件列表提交信息与日期补齐；第二次加载时 `tree-commit-info`、`_sidebar/sponsors`、`recently-touched-branches` 等延迟端点均 200。
- 构建：`dotnet publish` 五个平台均 0 错误；UI 2.7.3 构建 0 错误；`tools/sign-release.ps1` 生成 `SHA256SUMS.txt` 与 `.sig`，`tools/verify-release.ps1` 复核全部 zip 的 SHA-256 与签名通过。

## 四、升级说明

- 版本号：2.7.2 → **2.7.3**；配置与 `ipaddresses.json` / `dnsendpoints.json` 快照格式未变，旧快照可直接复用。
- 已在 2.7.x 的用户：可直接使用托盘右键或设置页「检查更新」，程序会从本仓库 `latest.json`（`yuan71058/FastGithub`）获取 2.7.3 并自动完成下载、校验、替换与重启（只替换程序文件，保留 `appsettings*` 配置）；也可手动下载 `fastgithub_win-x64.zip` 解压覆盖运行目录后重启 `FastGithub.UI.exe`。
- 2.7 及更早版本：请先升级到 2.7.1，或直接下载 2.7.3 完整包覆盖。

## 五、下载

- Gitee 发行版（推荐国内使用）：<https://gitee.com/yuan71058/fast-github/releases>
- GitHub Releases：<https://github.com/yuan71058/FastGithub/releases>
- 自动更新通道：仓库根 <https://github.com/yuan71058/FastGithub/blob/master/latest.json>（对应 Release v2.7.3）

| 平台 | 文件 | 大小 |
|---|---|---|
| Windows x64（含 UI） | `fastgithub_win-x64.zip` | 17.18 MB |
| Linux x64 | `fastgithub_linux-x64.zip` | 16.54 MB |
| Linux arm64 | `fastgithub_linux-arm64.zip` | 15.79 MB |
| macOS x64 | `fastgithub_osx-x64.zip` | 16.62 MB |
| macOS arm64 | `fastgithub_osx-arm64.zip` | 15.95 MB |

校验文件：`SHA256SUMS.txt`、`SHA256SUMS.txt.sig`

## 六、已知问题

- 部分网络出口到 Fastly 网段（`151.101.x`、`185.199.x`）丢包/限速严重，较大资源仍可能较慢；本版本已按实测吞吐优先选择较快的入口 IP，并保证 8MB 以内的 githubassets 静态资源在完整下载后才返回给浏览器或切换候选重试。
- 无管理员 PAC 降级模式、自动升级等既有说明见 `RELEASE_v2.7.1.md` 与 `README.md`，本次未改动。
