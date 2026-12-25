# FastGithub v2.7.2 发布说明（连接稳定性修复）

发布日期：2026-12-25

本版本针对用户反馈「**偶尔出现连接不稳定，需要手动更新 IP 才能继续访问**」做根因修复，并吸收同类工具（Steam++ / Steamcommunity 302 / dev-sidecar 等）中可落地的做法。

## 一、根因（来自 log20261224 / log20261225 与源码核对）

| # | 根因 | 现象 |
|---|------|------|
| 1 | 请求失败触发的 `RefreshAsync` 只做无等待拿锁，而后台周期测速每轮最长占锁 60 秒；`RefreshAsync` 被跳过仍返回结果，调用方已消耗 90 秒冷却 | 请求失败后自动刷新经常根本没执行，只能手动「立即更新 IP」（手动刷新会取消后台测速并抢占锁） |
| 2 | 自动刷新预算只有 60 秒，实测整轮刷新需要 60~90 秒 | 自动刷新总在预算边界超时（`IP刷新超时结束：51/52个域名`），只剩最后一个域名的旧 IP |
| 3 | 请求阶段失败后只能靠整轮全局刷新恢复，缺少单域名定向快速恢复；全部候选处于 30 秒失败标记内时直接返回空列表 | 失败后长时间空转，日志反复出现「找不到任何可成功连接」「请求失败…切换到下一个候选IP重试」 |
| 4 | 看门狗吞吐判据过严（10 秒窗口至少 4KB，约 400B/s） | 被限速但仍能完成的 Release 附件下载被误杀，该入口 IP 被误判失败并移出候选池，候选池越删越少 |
| 5 | 后台周期测速会凭 5 分钟内的旧成功时延记录重写候选顺序，而请求阶段已确认该 IP 不可用 | 刚定向恢复好的候选顺序被覆盖，请求继续踩在坏 IP 上 |
| 6 | `SocketsHttpHandler` 默认连接池无寿命限制、HTTP/2 共享单连接、无保活心跳 | Wi-Fi/网络抖动后残留的半开连接或卡死的单条 h2 连接让整个域名持续失败 |
| 7 | `TcpReverseProxyHandler` 的 `NetworkStream` 未接管 socket（`ownsSocket: false`）导致句柄泄漏；SSH/Git/Tunnel 隧道不上报候选成败，连接超时 10 秒 | 隧道/SSH 失败后不触发恢复，异常连接偶发泄漏 |

## 二、修复内容

### 1. 刷新调度与预算（`DomainResolver`、`HttpClientHandler`、`RefreshIpResult`）

- `RefreshAsync` 先取消后台周期测速（`backgroundTestCancelSource?.Cancel()`），再最多等 5 秒拿刷新锁；拿不到返回 `RefreshIpResult { Skipped = true }`，`HttpClientHandler.RefreshIpAsync` 对 `Skipped` 不写入冷却时间戳（稍后可重试）；已有自动刷新在跑时直接返回 `Skipped`。
- 自动刷新预算 60 秒 → **95 秒**（与手动刷新对齐）；后台周期测速单独使用 **60 秒** 预算（`backgroundTestTimeout`）。
- `TestSpeedAsync` 与 `RefreshHostsAsync` 仍为抢占优先。

### 2. 单域名定向快速恢复（`DomainResolver`、`IPAddressService`、`DnsClient`、`IDomainResolver`）

- 新增 `IDomainResolver.RefreshDomainAsync(DnsEndPoint, CancellationToken)`：
  - 按域名 8 秒冷却 + 抢占窗口，并发失败请求只触发一次探测；
  - 清该域名的 DNS 查询缓存（`DnsClient.ClearHostCache`，新增 DNS 查询缓存键集合）；
  - 以 `recover: true` 调 `IPAddressService.GetAddressesAsync`：忽略 30 秒失败标记、不依赖域名 IP 缓存、不信任已缓存的不可用时延结果，强制重新 TCP+TLS+HTTP 校验；探测全部失败时返回空，不清失败标记；
  - 探测使用独立的 12 并发槽 `recoverProbeSemaphore`，避免被整轮测速占满 16 并发槽而饿死；
  - 18 秒预算；验证可用的 IP 清除失败标记，经 `MergeAddresses` 合并后写回候选并记录日志 `域名:端口 已自动切换候选IP->[...]`。
- `ReportFailure(endPoint, address)` 在移除失败 IP、写入 30 秒失败标记后，立即触发一次 `RefreshDomainAsync`；`ConnectCallback` 总预算耗尽时同样先触发定向恢复，再按冷却触发整轮自动刷新。
- `IPAddressService.ReportFailure(host, address)` 同时作废该 IP 的历史时延缓存（`AddressProbeKey` 改为 `(Host, IPAddress)`），后台周期测速不再用旧成功记录把它排回首位。
- `IPAddressService.GetAddressesCoreAsync`：非恢复探测下，当候选全部被 30 秒失败标记过滤时放开失败标记重新探测，避免返回空列表；恢复探测下不放开。
- `DomainResolver.ResolveAsync`：缓存和 DNS 回退都没有可用候选时，把非假边缘候选兜底交给请求阶段验证。

### 3. 请求看门狗（`RequestWatchdogStream`）

- 读取空闲：12 秒 → **15 秒**；
- 吞吐窗口：10 秒至少 4KB（≈400B/s）→ **20 秒至少 2KB（≈100B/s）**；
- 首字节 10 秒、写入 20 秒不变。既能容忍限速下载和 CDN 短暂停顿，也不会让真正卡死的连接拖到 30 秒才切换。

### 4. 连接池卫生（`HttpClientHandler.CreateSocketsHttpHandler`）

- `PooledConnectionLifetime = 60s`、`PooledConnectionIdleTimeout = 30s`；
- `EnableMultipleHttp2Connections = true`；
- `KeepAlivePingDelay = 25s`、`KeepAlivePingTimeout = 10s`、`KeepAlivePingPolicy = WithActiveRequests`。

### 5. 隧道链路（`TcpReverseProxyHandler`、`TunnelMiddleware`）

- 连接超时 10 秒 → 4 秒；
- `new NetworkStream(socket, ownsSocket: true)`，修复 socket 泄漏；
- 成功后 `ReportSuccess`，失败后 `ReportFailure`（含域名 + IP），隧道失败同样参与候选剔除与定向恢复。

### 6. 版本号

- 2.7.1 → **2.7.2**。

## 三、借鉴点（ghx / steamcommunity 调研）

- `ghx`：未检索到与用户描述相符的知名 GitHub 加速器（同名开源项目 `BrunoBorges/ghx` 是 GitHub CLI 缓存代理，并非线路加速工具），因此未做代码级借鉴。
- 同类可借鉴做法与本次落地情况：

| 来源 | 可借鉴做法 | 本次落地 |
|------|-----------|----------|
| Steam++ / Watt Toolkit | 本地反代 + 多模式代理；选择前先确认候选可用 | 定向恢复探测确认可用后才入候选并清失败标记 |
| Steamcommunity 302 | 多上游线路自动切换、CDN 优选 | 单域名失败立即摘除 + 秒级定向复测重新排序；放宽看门狗阈值 |
| dev-sidecar | 访问失败或超时后自动切换备用站点/线路 | `ReportFailure` 触发 `RefreshDomainAsync`；连接池 60s 轮换 + h2 多连接 + 保活 |
| easy-keepalive-github | 探测后确认可用再切换、熔断退避 | 8 秒域名冷却、90 秒整轮刷新冷却、失败时延缓存作废 |

未落地的可选方向：按域名配置自动镜像回退（dev-sidecar 思路，对 Release 附件等可加镜像候选）、多上游并发竞速（首包竞速）、按实际吞吐而不只是握手时延排序候选。

## 四、验证

- 构建：`dotnet publish FastGithub.csproj -c Release /p:PublishSingleFile=true /p:PublishTrimmed=true --self-contained -r <rid>` 五个平台均 0 错误；UI 2.7.2 构建 0 错误；`tools/verify-release.ps1` 复核全部 zip 的 SHA-256 与签名通过。
- 本机部署验证（2.7.2，2026-12-25 17:53）：启动后连续 5 轮测试（间隔 10 秒），`https://github.com`、`https://api.github.com/meta`、`https://raw.githubusercontent.com/yuan71058/FastGithub/master/latest.json`、`https://codeload.github.com/yuan71058/FastGithub/zip/refs/heads/master` 全部 200，末轮耗时约 0.15s / 0.10s / 1.6s / 3.2s；启动刷新尚未结束时也能直接 200。
- 日志对比：`找不到任何可成功连接` 由 2.7.1 当日 12 次降为 0 次；`跳过本次自动刷新` 0 次；`已自动切换候选IP` 正常触发，raw 不再被后台测速反复覆盖回坏 IP。
- 说明：本机到 Fastly 段（185.199.x / 151.101.x）仍存在严重限速，`release-assets.githubusercontent.com` 大文件下载较慢属线路问题，但看门狗不再把慢速下载误杀，候选切换能持续进行。

## 五、升级说明

- 版本号：2.7.1 → **2.7.2**；`ipaddresses.json` 快照格式未变，旧快照可直接复用。
- 已在 2.7.1 的用户：可直接使用托盘右键或设置页「检查更新」，程序会从本仓库 `latest.json`（`yuan71058/FastGithub`）获取 2.7.2 并自动完成下载、校验、替换与重启（只替换程序文件，保留 `appsettings*` 配置）；也可手动下载 `fastgithub_win-x64.zip` 解压覆盖运行目录后重启 `FastGithub.UI.exe`。
- 2.7 及更早版本：请先升级到 2.7.1，或直接下载 2.7.2 完整包覆盖。

## 六、下载

- Gitee 发行版（推荐国内使用）：<https://gitee.com/yuan71058/fast-github/releases>
- GitHub Releases：<https://github.com/yuan71058/FastGithub/releases>
- 自动更新通道：仓库根 <https://github.com/yuan71058/FastGithub/blob/master/latest.json>（对应 Release v2.7.2）

| 平台 | 文件 | 大小 |
|---|---|---|
| Windows x64（含 UI） | `fastgithub_win-x64.zip` | 17.41 MB |
| Linux x64 | `fastgithub_linux-x64.zip` | 16.76 MB |
| Linux arm64 | `fastgithub_linux-arm64.zip` | 16.04 MB |
| macOS x64 | `fastgithub_osx-x64.zip` | 16.78 MB |
| macOS arm64 | `fastgithub_osx-arm64.zip` | 16.15 MB |

校验文件：`SHA256SUMS.txt`、`SHA256SUMS.txt.sig`

## 七、已知问题

- 部分网络出口到 Fastly 网段（`151.101.x`、`185.199.x`）丢包/限速严重，`release-assets.githubusercontent.com` 大文件仍可能很慢或失败，属线路环境问题。
- 无管理员 PAC 降级模式、自动升级等既有说明见 `RELEASE_v2.7.1.md` 与 `README.md`，本次未改动。