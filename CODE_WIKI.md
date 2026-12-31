# FastGithub Code Wiki

> 项目版本：2.7.1 | 目标框架：.NET 7.0 | 许可证：MIT

---

## 1. 项目概述

FastGithub 是一个本地反向代理工具，用于加速 GitHub 访问。它通过拦截 DNS 查询、伪造 TLS 证书、重写 TCP 端口等手段，将用户对 GitHub 相关域名的请求透明地转发到最快的上游服务器，解决 DNS 污染、连接超速、HTTPS 证书不信任等网络问题。

**核心工作原理：**
1. DNS 拦截 —— 将 GitHub 域名的解析结果劫持为 `127.0.0.1`
2. TCP 端口重写 —— 将标准端口（80/443/22/9418）的本地流量重定向到自定义端口
3. HTTPS 反向代理 —— 用自签 CA 证书进行 MITM TLS 终结，然后用自定义 DNS 解析器连接真实上游服务器
4. IP 测速 —— 持续测量所有解析出的 IP 的连接延迟，自动选择最快线路

---

## 2. 解决方案结构

```
FastGithub.sln (8 个项目)
├── FastGithub/                    主程序入口 (exe)
├── FastGithub.Configuration/     配置管理 (class library)
├── FastGithub.DomainResolve/     DNS 解析引擎 (class library)
├── FastGithub.Http/              自定义 HTTP 客户端 (class library)
├── FastGithub.HttpServer/        Kestrel 反向代理服务器 (class library)
├── FastGithub.PacketIntercept/   数据包拦截层 [仅 Windows] (class library)
├── FastGithub.FlowAnalyze/       流量统计分析 (class library)
└── FastGithub.UI/                WPF 桌面界面 (exe, .NET Framework 4.5)
```

### 项目依赖关系

```
FastGithub (主程序)
├── FastGithub.DomainResolve
├── FastGithub.HttpServer
│   ├── FastGithub.Http
│   │   └── FastGithub.Configuration
│   ├── FastGithub.FlowAnalyze
│   │   └── FastGithub.Configuration
│   └── FastGithub.Configuration
├── FastGithub.PacketIntercept [仅 Windows]
│   └── FastGithub.Configuration
└── FastGithub.Configuration

FastGithub.UI (独立进程，通过 HTTP + UDP 与主程序通信)
```

---

## 3. 各模块职责详解

### 3.1 FastGithub — 主程序入口

**类型：** ASP.NET Core Web 应用 (exe)

负责应用启动、主机配置、中间件管道注册和服务生命周期管理。

#### 关键文件

| 文件 | 职责 |
|------|------|
| `Program.cs` | 入口点。设置工作目录、禁用 QuickEdit、构建 WebApplication |
| `Startup.cs` | 配置主机、Kestrel、依赖注入、中间件管道；PAC 降级模式跳过 `AddPacketIntercept()`，改为正向代理 + 反向代理监听 |
| `WindowsRuntimeMode.cs` | 判断是否进入 PAC 降级模式：Windows 且非管理员，或环境变量 `FASTGITHUB_PAC_FALLBACK=1` |
| `PacFallbackHostedService.cs` | PAC 降级模式后台服务：写入当前用户 `AutoConfigURL` 并暂存/恢复原代理设置（`pac-fallback.state`），通知 WinINet 刷新 |
| `ServiceExtensions.cs` | 单实例运行（全局 Mutex）、Windows 服务/Linux systemd 服务安装 |

#### 启动流程

```
Program.Main()
  → 设置工作目录 + 禁用 QuickEdit
  → Startup.ConfigureHost()        # Serilog、systemd/Windows 服务支持
  → Startup.ConfigureWebHost()     # Kestrel 监听器配置
  → Startup.ConfigureConfiguration() # 加载 appsettings/*.json
  → Startup.ConfigureServices()    # DI 注册所有服务
  → Startup.ConfigureApp()         # 中间件管道
  → Run(singleton: true)           # 全局 Mutex 检查 → 启动托管
```

#### 中间件管道

```
请求 → HttpProxyPacMiddleware (自动代理脚本)
     → RequestLoggingMiddleware (请求日志)
     → HttpReverseProxyMiddleware (YARP 反向代理)
     → /flowStatistics 端点 (流量统计)
     → /ping 端点 (UI 探测内部通信端口)
     → /proxy.pac 端点 (PAC 降级模式的自动代理脚本)
     → /refresh-ip 端点 (手动刷新 IP)
```

#### Kestrel 监听器配置

| 平台 / 模式 | 监听端口 | 用途 |
|------|---------|------|
| Windows 管理员模式 | 2000 起 (HTTP)、2001 起 (HTTPS) | HTTP / HTTPS 反向代理（透明拦截） |
| Windows 管理员模式 | 3000 起 (SSH) | SSH 反向代理（透明拦截） |
| Windows 管理员模式 | 9418 (Git) | Git 协议反向代理（透明拦截） |
| Windows 全模式 | 内部端口起（默认 45678） | UI 内部通信（`/ping`、`/flowStatistics`、`/refresh-ip`）与 `/proxy.pac` |
| Windows PAC 降级模式 | 38457 (HTTP，`HttpProxyPort`) | 本地 HTTP 正向代理；同时保留 HTTP/SSH/Git 反向监听 |
| Linux / macOS | 38457 (HTTP，`HttpProxyPort`) | 前向代理模式 |

---

### 3.2 FastGithub.Configuration — 配置管理

**类型：** Class Library

提供域匹配、TLS SNI 配置、端口分配等全局配置能力。

#### 核心类

| 类 | 职责 |
|----|------|
| `FastGithubOptions` | 原始配置 POCO，绑定自 `appsettings.json` |
| `FastGithubConfig` | 运行时配置门面，提供域名模式匹配和热重载 |
| `DomainConfig` | 每域名配置：TLS SNI 开关/模式、IP 覆盖、超时、目标重写、屏蔽响应 |
| `DomainPattern` | 通配符域名匹配（`*` 匹配除 `.` 外任意字符），按特异性排序 |
| `TlsSniPattern` | TLS SNI 模板引擎，支持 `@domain`/`@ipaddress`/`@random` 变量替换 |
| `ResponseConfig` | 预设 HTTP 响应配置（状态码、Content-Type、Body） |
| `GlobalListener` | 静态端口分配器，扫描系统已用端口，从默认值分配可用端口 |
| `TypeConverterBinder` | 为 `IPAddress`/`IPEndPoint` 注册 TypeConverter，支持 JSON 绑定 |
| `LoggerExtensions` | 基于 `FormattableString` 的延迟格式化日志扩展 |

#### 域名匹配优先级

`SortedDictionary<DomainPattern, DomainConfig>` 按特异性降序排列：
- 精确匹配 `github.com` 优先于通配符 `*.github.com`
- 段数更多的模式优先
- 同段数内，从 TLD 向左逐段比较，通配符排在后面

#### 配置文件示例

```json
{
  "FastGithub": {
    "HttpProxyPort": 38457,
    "FallbackDns": [
      "8.8.8.8:53",
      "1.1.1.1:53"
    ],
    "DomainConfigs": {
      "*.github.com": {
        "TlsSni": true,
        "TlsSniPattern": "@domain"
      },
      "*.googleapis.com": {
        "TlsSni": true,
        "IPAddress": "142.250.80.46"
      }
    }
  }
}
```

---

### 3.3 FastGithub.DomainResolve — DNS 解析引擎

**类型：** Class Library

核心职责：解析 GitHub 相关域名、选择最快 IP、通过持续后台测速保持 IP 列表新鲜。

#### 核心类

| 类 | 职责 |
|----|------|
| `DnscryptProxy` | 管理 dnscrypt-proxy 子进程（加密 DNS 代理） |
| `DnsClient` | DNS 查询客户端：优先本地 dnscrypt-proxy（1.5s 限时），无结果再并行查 FallbackDns（2.5s 限时）；DNS 结果只取 IPv4；同一 DNS 连续 3 次失败熔断 5 分钟。种子候选按 `HostFamilies` 分池：主站/API用固定种子与 `GitHubMetaService` 官方段；`*.githubusercontent.com` / `*.githubassets.com` / `*.github.io` 附加各自 Fastly 边缘 IP（185.199.108~111.x）；raw/用户内容与 Pages 族在 IPv6 路由可用时追加 `2606:50c0:8000~8003::154/153`；`uploads.github.com` 独立种子为 20.205.243.161 / 140.82.112.14 / 140.82.113.14；`codeload.github.com` 不走第三方 hosts 源，只用 DNS 与已验证边缘种子 20.205.243.165 / 20.6.7.16 / 57.155.223.241 / 20.247.166.65 |
| `HostFamilies` / `Ipv6Support` | 域名族分类（Web/UserContent/Assets/Pages/Uploads/Other）与 IPv6 路由闸门（UDP 路由探测，5分钟缓存） |
| `GitHubMetaService` | 每 6 小时直连 `https://api.github.com/meta` 同步官方网段，解析 /32 与 /24~/30 的可用 IPv4 候选，缓存到 `githubmeta.txt`，仅注入主站/API/Pages 族 |
| `DomainResolver` | 高层域名解析器，带缓存、测速与刷新互斥（同一时刻只跑一轮刷新/测速）；候选合并按域名族过滤 IPv6/假边缘/失败 IP；`ReportFailure(endPoint, address)` 只影响该域名候选池；缓存全部被过滤时回退 DnsClient 重新获取候选；按 `(endPoint, IP)` 记录请求阶段实测吞吐（`ReportThroughput`，10 分钟过期），有采样 IP 在 `ResolveAsync` 中按吞吐降序排前、无采样保持原序在后；失败时移除该 IP 吞吐采样 |
| `HostsService` | 在线 hosts 源（双源并行合并，单源超时 6s，原子替换映射）；仅对显式通配父域名（`github.io`）做向上覆盖（`github.io` 覆盖 `*.github.io`） |
| `IPAddressService` | 探测：TCP + TLS（共用 4s 超时）后按域名族做 HTTP 响应层校验（Web：`GET /` 2xx/3xx/429 通过；`api.github.com`：`GET /meta` 2xx/429 通过；`codeload.github.com`：`HEAD /octocat/Hello-World/zip/refs/heads/master` 仅 200/429 通过，301/302/404/5xx 判假边缘；Uploads：`POST /` 非301/非5xx 通过；raw/pages 只验TLS）；假边缘拉黑 15 分钟；探测缓存按「域名+IP」隔离；候选超 16 个按 /24（IPv6 /48）网段分散取样；请求失败 IP 按域名拉黑 30s；全局探测并发上限 16（`SemaphoreSlim`） |
| `PersistenceService` | 将已解析端点持久化到 `dnsendpoints.json`，已验证 IP 持久化到 `ipaddresses.json`（`ipaddresses.version` 为程序集版本加快照格式修订标记 `codeload-probe-1`，旧快照自动失效） |
| `DomainResolveHostedService` | 后台服务：每 60 秒执行一次 IP 测速，每 1 小时刷新一次在线 hosts 源，每 6 小时同步一次 GitHub 官方 IP 段 |
| `TomlUtil` | 读写 dnscrypt-proxy 的 TOML 配置文件 |

#### DNS 查询优先级

```
1. 本地 dnscrypt-proxy（加密 DNS，限时 1.5s；有结果即止，不等公共 DNS）
2. 无结果时并行查询所有可用的 FallbackDns（单次限时 2.5s，可用性探测同样并行）
3. 仅保留 IPv4 地址；IPv6 只允许 raw/用户内容与 Pages 族在 `Ipv6Support.IsAvailable()` 为真时作为种子候选进入，主站/上传入口与无 IPv6 路由主机统一剔除
```

#### 在线 hosts 源

- 双源并行拉取：`hellogithub`（JSON）与 `hosts.gitcdn.top`（hosts 文本），单源超时 6 秒，合并后按域名索引；全部失败时保留上次映射；刷新完成后整体替换映射引用，避免清空-填充期间读到空映射
- 匹配时先精确匹配；仅当域名以 `.github.io` 结尾时使用 `github.io` 条目（白名单 `WILDCARD_PARENT_HOSTS`）。不对任意父域名向上匹配，否则 `uploads.github.com` 会误用 `github.com` 的 IP 导致 301、发行版附件上传失败
- 刷新时 hosts 拉取与测速并行，最多等待 2.5 秒即开始测速，慢源超时不再占用刷新预算

#### IP 测速与刷新调度

```
DomainResolveHostedService（每 60 秒）
  → DomainResolver.TestSpeedAsync()           # 与刷新互斥，拿不到锁则跳过
    → TestSpeedCoreAsync(并发 12)
      → 对每个已知端点:
        → IPAddressService.GetAddressesAsync()
          → 合并历史 IP + 新解析 IP（hosts 源优先，未覆盖/不可用回退 DNS，合并时过滤假边缘与失败 IP）
          → TCP 连接 + TLS 握手（共用 4s 超时，受全局 16 并发信号量限制）
          → TLS 成功后按域名族做 HTTP 响应层校验（2.5s 超时；假边缘拉黑 15 分钟）
          → 按延迟排序，过滤不可达 IP
        → 更新内存缓存
```

刷新入口与预算：

| 入口 | 方法 | 预算 | 并发策略 |
|------|------|------|----------|
| 手动/启动/定时（`/refresh-ip`） | `RefreshHostsAsync` | 95 秒（Startup 端 `CancellationTokenSource`） | 最高优先级：先取消正在跑的自动刷新与后台测速，再获取互斥锁 |
| 请求全部失败自动触发 | `RefreshAsync` | 95 秒（`autoRefreshTimeout`） | 90 秒冷却（`autoRefreshCooldown`）；先取消后台周期测速，再最多等 5 秒拿锁，拿不到返回 `Skipped = true` 且不消耗冷却；已有自动刷新在跑时直接返回 `Skipped` |
| 后台周期测速 | `TestSpeedAsync` | 60 秒（`backgroundTestTimeout`） | 尝试无等待获取锁，拿不到则本轮跳过 |
| 请求阶段单域名失败定向恢复 | `RefreshDomainAsync` | 18 秒（`domainRefreshTimeout`） | 不占全局刷新锁；按域名 8 秒冷却（`domainRefreshCooldown`），清该域名 DNS 查询缓存后用 `recover: true` 强制复测候选，清除验证可用 IP 的失败标记并合并更新候选，日志「已自动切换候选IP」 |

刷新流程（手动/自动/后台）：`ClearCache()` → 启动 hosts 源刷新 → 最多等 hosts 2.5 秒 → `TestSpeedCoreAsync` → 等待 hosts 结果并汇总。测速超时采用软超时：预算用完立即返回已完成的结果（`timedOut: true`），后台任务随取消令牌结束。

定向恢复流程（`RefreshDomainAsync`）：`DnsClient.ClearHostCache(host)` → `IPAddressService.GetAddressesAsync(..., recover: true)`（忽略失败标记与已缓存不可用结果，强制重新 TCP+TLS+HTTP 校验，使用 12 个独立探测并发槽，不受全局 16 并发限制）→ `ClearFailures` 清除验证可用 IP 的失败标记 → `MergeAddresses` 合并并写回 `dnsEndPointAddress`。`ReportFailure(endPoint, address)` 在把 IP 从该域名候选移除并写入 30 秒失败标记的同时，会作废该 IP 的历史成功时延缓存并触发一次 `RefreshDomainAsync`。

#### 缓存策略

| 缓存 | TTL | 用途 |
|------|-----|------|
| DNS 查询结果 | 30s ~ 10min (取自 DNS 记录 TTL) | 避免重复查询 |
| DNS 服务器可用性 | 5 分钟 | 避免频繁检测 |
| IP 连接延迟 (成功) | 5 分钟 | 复用已测结果 |
| IP 连接延迟 (失败-本地) | 1 分钟 | 本地网络问题快速重试 |
| IP 连接延迟 (失败-远端) | 5 分钟 | 远端问题慢速重试 |
| 历史 IP 列表 | 10 分钟 | 保留已知 IP |

---

### 3.4 FastGithub.Http — 自定义 HTTP 客户端

**类型：** Class Library

提供绕过 GFW 的核心能力：自定义 DNS 解析、TLS SNI 欺骗、Handler 生命周期管理。

#### 核心类

| 类 | 职责 |
|----|------|
| `HttpClient` | 面向调用方的 HTTP 客户端，防循环转发，标记 User-Agent |
| `HttpClientFactory` | 按域名+配置创建和缓存 Handler，自动过期管理 |
| `HttpClientHandler` | 核心：DNS 解析 → 原始 TCP 连接 → TLS 握手 (可欺骗 SNI) → 证书验证；连接成功后用 `RequestWatchdogStream` 包装数据流并上报候选成败；出站连接池 60s 寿命 / 30s 空闲回收 / 允许按需多条 HTTP/2 连接 / 活动请求 25s 保活心跳；对 `HostFamilies.Assets`（githubassets）的 GET、200、Content-Length 1..8MB 响应在发出响应前完整读入内存（`ReadFullContentAsync`，短读抛 IOException）并替换为 `ByteArrayContent` 保留原响应头，中途超时/截断时在发出响应前捕获并最多重试 3 次（`CloneRequest` 克隆请求时复制 `request.Options` 以保留 `RequestContext`），避免流式转发中途被看门狗截断导致页面 JS 不完整无法水合 |
| `RequestWatchdogStream` | 请求阶段看门狗：首字节 10s、读取空闲 15s、20s 窗口吞吐低于 2KB、写入单次 20s 即中断连接并调用 `IDomainResolver.ReportFailure(endPoint, address)`，由 `DomainResolver` 触发该域名的定向恢复探测，同时让上层重试切换下一候选；连接 Dispose 时按累计字节/耗时向 `IDomainResolver.ReportThroughput` 上报真实吞吐（累计 ≥64KB 且非失败连接才上报） |
| `LifetimeHttpHandler` | 带定时器的自销毁 DelegatingHandler |
| `LifetimeHttpHandlerCleaner` | 通过 WeakReference 跟踪，仅在无引用时 Dispose 底层 Handler |
| `LifeTimeKey` | 缓存键 (domain + DomainConfig) |
| `RequestContext` | 请求级数据载体 (IsHttps + TlsSniValue) |

#### 请求处理流程

```
HttpClient.SendAsync()
  → 检查是否已有 FastGithub/1.0 标记 (防循环)
  → 添加 FastGithub/1.0 User-Agent
  → HttpClientHandler.SendAsync()
    → 生成 TlsSniValue (可能是伪造的 SNI)
    → 附加 RequestContext 到请求 Options
    → 将 URI 改写为 http:// (TLS 由 SslStream 手动处理)
    → SocketsHttpHandler.ConnectCallback
      → GetIPEndPointsAsync() (自定义 DNS 解析)
      → ConnectAsync() (在 14s 总预算内多轮重枚举候选重试，每轮间隔 250ms；单 IP 握手超时 4s；最多 4 个并发、错峰 250ms)
        → 创建 Socket → NetworkStream
        → 如果 HTTPS: SslStream.AuthenticateAsClient(targetHost=伪造SNI)
        → 自定义证书验证 (支持通配符匹配 + 名称不匹配忽略)
        → RequestWatchdogStream 包装 (首字节10s / 读空闲15s / 20s窗口吞吐2KB / 写入20s，超时上报该域名候选失败并作废其旧测速记录、触发该域名定向恢复)
```

请求阶段超时或连接失败后，`HttpReverseProxyMiddleware` 对 GET/HEAD/OPTIONS 安全方法自动重试最多 2 次（共 3 次尝试），重试时 `DomainResolver.ResolveAsync` 已排除失败候选，从而切换到下一个候选 IP。

#### Handler 生命周期管理

```
HttpClientFactory
  → 创建 LifetimeHttpHandler (首次 10s，后续 100s)
  → 定时器到期 → 替换缓存项，将旧 Handler 入队
  → LifetimeHttpHandlerCleaner (每 10s 轮询)
    → WeakReference.IsAlive == false → 所有引用释放 → Dispose SocketsHttpHandler
```

---

### 3.5 FastGithub.HttpServer — Kestrel 反向代理服务器

**类型：** Class Library

基于 Kestrel + YARP 的反向代理，支持 HTTPS、HTTP、SSH、Git 协议代理。

#### TCP 中间件（连接级）

| 类 | 职责 |
|----|------|
| `HttpProxyMiddleware` | TCP 级解析 HTTP CONNECT / 普通 HTTP 代理请求 |
| `TunnelMiddleware` | CONNECT 隧道双向 TCP 转发 |
| `TcpReverseProxyHandler` | 抽象基类：TCP 反向代理 (ConnectionHandler) |
| `GithubSshReverseProxyHandler` | SSH 代理 (→ github.com:22) |
| `GithubGitReverseProxyHandler` | Git 协议代理 (→ github.com:9418) |

#### TLS 中间件

| 类 | 职责 |
|----|------|
| `TlsInvadeMiddleware` | 检查连接前 2 字节，非 TLS 则设置 FakeTlsConnectionFeature |
| `TlsRestoreMiddleware` | TLS 握手后清理 FakeTlsConnectionFeature |
| `FakeTlsConnectionFeature` | 哨兵对象，绕过 Kestrel HTTPS 中间件 |

**TLS 三明治模式：** Invade → UseHttps (动态证书) → Restore

这使得 HTTPS 端口可以同时处理 TLS 和非 TLS 连接。

#### HTTP 中间件

| 类 | 职责 |
|----|------|
| `HttpProxyPacMiddleware` | 为浏览器提供 PAC 自动代理配置脚本（脚本生成抽到 `ProxyPac`，主程序 `/proxy.pac` 也复用） |
| `ProxyPac` | 按配置的域名模式生成 `FindProxyForURL`，仅 GitHub 相关域名走 `PROXY 127.0.0.1:<HttpProxyPort>`，其余 DIRECT |
| `RequestLoggingMiddleware` | 记录请求方法、URL、状态码、耗时 |
| `HttpReverseProxyMiddleware` | 核心：使用 YARP `IHttpForwarder` 转发请求到上游；安全方法失败时自动重试切换候选 |

#### 证书系统

| 类 | 职责 |
|----|------|
| `CertService` | CA 证书生命周期 + 服务器证书生成和缓存 |
| `CertGenerator` | X509 证书创建（RSA 2048, SHA256） |
| `ICaCertInstaller` | 平台相关 CA 证书安装接口 |
| `CaCertInstallerOfWindows` | Windows 证书存储安装；无权限写入本机受信任根时退回到当前用户受信任根 |
| `CaCertInstallerOfLinuxDebian` | Debian/Ubuntu 证书安装 |
| `CaCertInstallerOfLinuxRedHat` | RHEL/CentOS 证书安装 |
| `CaCertInstallerOfMacOS` | macOS (需手动安装) |

---

### 3.6 FastGithub.PacketIntercept — 数据包拦截层

**类型：** Class Library (仅 Windows)

基于 **WinDivert** 内核级数据包驱动，拦截和修改网络数据包。

**Windows 运行模式：**

- 管理员模式（默认）：注册 `AddPacketIntercept()`，使用 DNS/TCP 数据包拦截透明加速。
- 无管理员 PAC 降级模式（`WindowsRuntimeMode.PacFallback`，非管理员自动启用；管理员下可用环境变量 `FASTGITHUB_PAC_FALLBACK=1` 验证）：跳过 `AddPacketIntercept()`，Kestrel 监听本地 HTTP 正向代理（`FastGithub:HttpProxyPort`，默认 38457），主程序提供 `/proxy.pac`（内部端口 45678）；`PacFallbackHostedService` 写入当前用户 `AutoConfigURL=http://127.0.0.1:45678/proxy.pac` 并把 `ProxyEnable` 置 0，退出时按 `pac-fallback.state` 恢复原值并通知 WinINet 刷新。

#### DNS 拦截

| 类 | 职责 |
|----|------|
| `DnsInterceptor` | 拦截所有出站 UDP:53 DNS 查询，伪造响应指向 127.0.0.1 |
| `DnsInterceptHostedService` | DNS 拦截后台服务编排器 |
| `HostsConflictSolver` | 注释掉 hosts 文件中冲突的 GitHub 域名条目 |
| `ProxyConflictSolver` | 将 GitHub 域名加入系统代理绕过列表 |

**DNS 拦截流程：**
```
应用发起 DNS 查询 (github.com)
  → WinDivert 捕获 UDP:53 数据包
  → DnsInterceptor 解析 DNS 请求
  → 如果匹配配置的域名 → 伪造响应: 127.0.0.1 (TTL 5min)
  → 注入伪造数据包，原始查询被丢弃
  → 刷新系统 DNS 缓存
```

#### TCP 端口重写

| 类 | 重写规则 |
|----|---------|
| `HttpInterceptor` | 端口 80 → `GlobalListener.HttpPort` |
| `HttpsInterceptor` | 端口 443 → `GlobalListener.HttpsPort` |
| `SshInterceptor` | 端口 22 → `GlobalListener.SshPort` |
| `GitInterceptor` | 端口 9418 → `GlobalListener.GitPort` |

**TCP 拦截流程：**
```
应用连接 127.0.0.1:443
  → WinDivert 捕获 loopback TCP 数据包
  → HttpsInterceptor 重写 DstPort: 443 → GlobalListener.HttpsPort
  → 数据包到达 FastGithub 的本地 HTTPS 监听器
  → 响应包: 重写 SrcPort 回 443
```

---

### 3.7 FastGithub.FlowAnalyze — 流量统计

**类型：** Class Library

拦截 Kestrel 传输层 I/O，跟踪字节流动，计算吞吐率。

#### 核心类

| 类 | 职责 |
|----|------|
| `FlowAnalyzer` | 滚动 5 秒窗口的流量统计（ConcurrentQueue + Interlocked） |
| `FlowAnalyzeStream` | Stream 装饰器，每次 Read/Write 回调 OnFlow |
| `FlowAnalyzeDuplexPipe` | IDuplexPipe 装饰器，双向包装 |
| `ListenOptionsExtensions` | Kestrel 中间件：注入传输层流量分析 |
| `FlowStatistics` | DTO：TotalRead/TotalWrite/ReadRate/WriteRate |

#### 流量数据格式

```json
{
  "TotalRead": 1234567,
  "TotalWrite": 890123,
  "ReadRate": 12345.6,
  "WriteRate": 8901.2
}
```

---

### 3.8 FastGithub.UI — WPF 桌面界面

**类型：** WPF 应用 (.NET Framework 4.5)

系统托盘应用，提供三个功能标签页：

| 标签页 | 功能 |
|--------|------|
| 流量 | 实时上下行速率图表 (LiveCharts) |
| 日志 | UDP 接收后端日志 (最多 100 条) |
| 问答 | SSL 证书问题 FAQ (嵌入 HTML) |

#### 通信机制

```
FastGithub.UI
  │ 启动 fastgithub.exe (子进程)
  │
  ├─ HTTP 轮询 → http://localhost/flowStatistics (每秒)
  │   → 获取 FlowStatistics JSON
  │   → LiveCharts 绘制实时图表 (60 秒滚动窗口)
  │
  └─ UDP 接收 → localhost:动态端口
      → 接收 UdpLog JSON 数据报
      → 显示到日志列表
```

#### 托盘行为

- 最小化和关闭按钮均隐藏到托盘
- 左键点击托盘图标恢复窗口
- 右键菜单：更新IP / 检查更新 / 设置 / 关闭应用（「检查更新」不打开浏览器）
- `UpdateService`：读取本仓库根目录 `latest.json`（`https://raw.githubusercontent.com/yuan71058/FastGithub/master/latest.json`，Release 兜底，国内镜像候选，35 秒清单预算），比较当前 `InformationalVersion` 与清单版本；严格匹配 `win-x64` 资产，校验 `size` 与 SHA-256，支持 `.part` Range 续传；下载后解压，启动随程序集内嵌的 `UpdateApply.ps1` 等待 UI/后端/dnscrypt 退出、备份并覆盖文件（跳过根目录 `appsettings*`）、失败回滚并重启。自动检查默认开启，启动约 30 秒后首次执行，之后每 12 小时一次，受设置项 `AutoUpdate` 控制；日志写入 `logs/update.log`。可用 `FASTGITHUB_UPDATE_MANIFEST_URL` 覆盖清单地址
- 原 `UpdateVerifier` 与托盘「校验升级包」菜单已移除；发布签名仍通过 `tools/sign-release.ps1` 用本地私钥 `tools/release-signing.key.xml`（已加入 `.gitignore`，不入库）生成 `SHA256SUMS.txt` 与 `.sig`，`tools/verify-release.ps1` 使用公钥文件做发布前复核

---

## 4. 整体数据流

```
┌─────────────────────────────────────────────────────────────────┐
│                        用户应用 / 浏览器                          │
└────────────────────────────────┬────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  [PacketIntercept - DNS]                                         │
│  WinDivert 拦截 UDP:53                                          │
│  → 匹配的域名返回 127.0.0.1                                      │
└────────────────────────────────┬────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  [PacketIntercept - TCP] (仅 Windows)                           │
│  WinDivert 重写 loopback TCP 端口                               │
│  → 80/443/22/9418 → FastGithub 本地监听端口                      │
└────────────────────────────────┬────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  Kestrel 监听器                                                  │
│                                                                  │
│  ┌─ TLS 三明治 ──────────────────────────────────────────────┐  │
│  │ TlsInvadeMiddleware → UseHttps (动态证书) → TlsRestore    │  │
│  └────────────────────────────────────────────────────────────┘  │
│                                                                  │
│  ┌─ HTTP 中间件 ─────────────────────────────────────────────┐  │
│  │ HttpProxyPacMiddleware (PAC 脚本)                         │  │
│  │ RequestLoggingMiddleware (请求日志)                        │  │
│  │ HttpReverseProxyMiddleware (YARP 转发)                    │  │
│  └────────────────────────────────────────────────────────────┘  │
│                                                                  │
│  ┌─ TCP 中间件 ──────────────────────────────────────────────┐  │
│  │ TunnelMiddleware (CONNECT 隧道)                           │  │
│  │ GithubSshReverseProxyHandler (SSH)                        │  │
│  │ GithubGitReverseProxyHandler (Git)                        │  │
│  └────────────────────────────────────────────────────────────┘  │
└────────────────────────────────┬────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  FastGithub.Http (自定义 HTTP 客户端)                           │
│  → DNS 解析 (DomainResolver → DnsClient → DnscryptProxy)       │
│  → TLS SNI 欺骗 (可能使用伪造 SNI)                              │
│  → SslStream 连接到上游                                         │
└────────────────────────────────┬────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  上游服务器 (github.com, 最快 IP)                                │
└─────────────────────────────────────────────────────────────────┘
```

---

## 5. 运行方式

### 5.1 Windows 桌面模式

```bash
# 双击运行
FastGithub.UI.exe

# 或命令行
fastgithub.exe
```

### 5.2 Windows 服务模式

```bash
fastgithub.exe start    # 安装并启动 Windows 服务
fastgithub.exe stop     # 卸载并删除 Windows 服务
```

### 5.3 Linux 终端模式

```bash
sudo ./fastgithub
# 设置系统代理为 http://127.0.0.1:38457
```

### 5.4 Linux 服务模式

```bash
sudo ./fastgithub start    # 安装 systemd 服务
sudo ./fastgithub stop     # 卸载 systemd 服务
```

### 5.5 Docker 部署

```bash
docker-compose up -d
```

### 5.6 构建与发布

```bash
# Windows：后端单文件 + UI
dotnet publish FastGithub/FastGithub.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -o publish/fastgithub_win-x64
dotnet publish FastGithub.UI/FastGithub.UI.csproj -c Release -o publish/fastgithub_win-x64

# Linux / macOS：分别指定 FastGithub/FastGithub.csproj 与 -r linux-x64 / linux-arm64 / osx-x64 / osx-arm64
dotnet publish FastGithub/FastGithub.csproj -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -o publish/fastgithub_linux-x64

# 发布包校验和签名（Windows PowerShell；签名后生成 SHA256SUMS.txt 与 .sig）
powershell -ExecutionPolicy Bypass -File tools/sign-release.ps1 -Directory publish
powershell -ExecutionPolicy Bypass -File tools/verify-release.ps1 -Directory publish
```

完整五平台发布步骤与打包说明见 `README.md` 的「构建与开发」章节；`FastGithub.UI` 仅支持在 Windows 上构建。

---

## 6. 依赖项

### NuGet 包 (主程序)

| 包名 | 版本 | 用途 |
|------|------|------|
| `Yarp.ReverseProxy` | 1.1.1 | HTTP 反向代理核心 |
| `DNS` | 7.0.0 | DNS 协议解析 |
| `Tommy` | - | TOML 配置读写 |
| `WindivertDotnet` | - | WinDivert 驱动封装 (仅 Windows) |
| `Serilog.*` | - | 结构化日志 |
| `Microsoft.Extensions.Hosting.Systemd` | 7.0.0-rc | Linux systemd 服务支持 |
| `Microsoft.Extensions.Hosting.WindowsServices` | 7.0.0-rc | Windows 服务支持 |

### NuGet 包 (UI)

| 包名 | 版本 | 用途 |
|------|------|------|
| `LiveCharts.Wpf` | 0.9.7 | 实时图表控件 |
| `Newtonsoft.Json` | 13.0.1 | JSON 反序列化 |

---

## 7. 关键设计决策

### 7.1 TLS SNI 欺骗

请求在 Socket 层以 HTTP 发送，TLS 由 `SslStream` 手动处理。`TargetHost` 使用 `TlsSniPattern` 生成的伪造值（如 `github.com` → `github.com.cdnprovider.com`），绕过基于 SNI 的审查。

### 7.2 Handler 自动过期

`HttpClientFactory` 为每个域名维护 `LifetimeHttpHandler`。首次创建的 Handler 10 秒后过期（快速 DNS 重评估），之后的 Handler 100 秒过期。过期后通过 `WeakReference` 跟踪确保所有引用释放后才真正 Dispose 底层 `SocketsHttpHandler`。

### 7.3 Windows vs Linux 差异

| 特性 | Windows | Linux |
|------|---------|-------|
| DNS 拦截 | WinDivert 内核级 | dnscrypt-proxy |
| TCP 重写 | WinDivert 内核级 | 系统代理配置 |
| 默认监听端口 | 管理员模式 2000 起（HTTP/HTTPS）、3000 起（SSH）；PAC 降级模式 38457（HTTP 正向代理）+ 45678（`/proxy.pac` 与 UI 通信） | 38457 |
| 证书安装 | 自动 (证书存储) | 自动 (update-ca-certificates) |

### 7.4 全局端口管理

`GlobalListener` 在静态初始化时扫描系统所有已用 TCP/UDP 端口，然后从默认值（Windows: HTTP/HTTPS 2000 起、SSH 3000 起，Linux: 3880/38443）向上递增分配可用端口；已分配的端口会被预留，被占用跳过的端口会记录并在启动日志中提示。

---

## 8. 安全说明

- 每台主机生成独立的自签 CA 证书（10 年有效期），保存在 `cacert/` 目录
- 服务器证书按域名动态生成（1 年有效期）
- 证书私钥不应泄露给他人
- DNS 查询通过 dnscrypt-proxy 加密
- 代理过程完全在国内完成，不涉及额外流量加密
- 发布升级包保留 RSA-2048/SHA-256 签名：`SHA256SUMS.txt` 与 `.sig` 随包发布，用于发布前用 `tools/verify-release.ps1` 复核；签名私钥 `tools/release-signing.key.xml` 仅保存在本地且已加入 `.gitignore`。客户端自动升级不再使用该签名，而是强制校验仓库根 `latest.json` 中的 `size` 与 SHA-256，并在替换前校验资产名非法字符、下载完成后再校验一次
