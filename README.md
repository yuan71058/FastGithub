# FastGithub

![Version](https://img.shields.io/badge/version-2.7.6-blue)
![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-informational)
![Framework](https://img.shields.io/badge/.NET-7.0-512BD4)
![UI](https://img.shields.io/badge/UI-WPF%20(net45)-9E9E9E)
![License](https://img.shields.io/badge/license-MIT-green)

GitHub 加速神器：解决 GitHub 打不开、头像与 Releases 无法加载、`git clone` / `pull` / `push` 失败等问题。

无需在浏览器里手动设置代理，Windows 下通过内核级数据包拦截实现**透明加速**（无管理员权限时自动降级为本地 HTTP 正向代理 + PAC），Linux / macOS 下以本地正向代理方式工作。

---

## 仓库与下载

本项目在 Gitee 与 GitHub 双仓库同步维护，代码、发行版内容完全一致：

| 平台 | 仓库地址 | 发行版下载 |
|------|----------|-----------|
| **Gitee**（国内可直连，推荐） | <https://gitee.com/yuan71058/fast-github> | <https://gitee.com/yuan71058/fast-github/releases> |
| **GitHub**（原仓库） | <https://github.com/yuan71058/FastGithub> | <https://github.com/yuan71058/FastGithub/releases> |

问题反馈与提交 Issue：<https://gitee.com/yuan71058/fast-github/issues> · <https://github.com/yuan71058/FastGithub/issues>

> [!TIP]
> 国内网络访问 GitHub 页面经常超时，**首次下载请优先用 Gitee 发行版**。安装后，托盘右键「检查更新」会直接读取 `yuan71058/FastGithub` 仓库根目录的 `latest.json` 并在程序内完成下载、校验与升级，不再跳转浏览器，也不依赖 GitHub 页面能否打开。

---

## 目录

- [仓库与下载](#仓库与下载)
- [解决的问题](#解决的问题)
- [工作原理](#工作原理)
- [功能特性](#功能特性)
- [快速开始](#快速开始)
- [端口与路径速查](#端口与路径速查)
- [配置说明](#配置说明)
- [桌面界面](#桌面界面)
- [注意事项（重要）](#注意事项重要)
  - [Windows 驱动加载](#windows-驱动加载-windivert)
  - [CA 证书与流量安全](#ca-证书与流量安全)
  - [系统代理与 hosts 冲突](#系统代理与-hosts-冲突)
- [常见问题](#常见问题)
- [构建与开发](#构建与开发)
- [请作者喝可乐](#请作者喝可乐)
- [免责声明与许可证](#免责声明与许可证)
- [更新日志](#更新日志)

---

## 解决的问题

| 症状 | 原因 | FastGithub 的处理 |
|------|------|------------------|
| github.com 打不开、超时 | DNS 污染 / 解析到不可达 IP | 加密 DNS + 多 IP 测速，自动选最快线路 |
| 头像、js/css 加载不出 | raw / assets 域名被干扰 | 域名级代理 + Google CDN 资源替换 |
| Releases 上传下载失败 | 大文件连接被重置 | 连接级隧道转发 + 持续 IP 测速切换 |
| `git clone` 慢或失败 | HTTPS / SSH / Git 协议受阻 | 同时代理 443 / 22 / 9418 |
| 证书不受信任 | 本地自签 CA | 首次运行生成 CA 并自动安装到系统信任库 |

---

## 工作原理

```
应用 / 浏览器
   │
   ├─[Windows] DNS 拦截：WinDivert 捕获 UDP:53，匹配域名 → 伪造 127.0.0.1 响应
   ├─[Windows] TCP 重写：WinDivert 改写 loopback 端口 80/443/22/9418 → 本地监听端口
   │
   ▼
Kestrel 反向代理（TLS 中间人 + YARP 转发 + SSH/Git 隧道）
   │
   ▼
自定义 HttpClient（加密 DNS 解析 → 最快 IP → TLS SNI 处理 → 连接上游）
   │
   ▼
上游服务器（github.com 等，最优 IP）
```

**IP 选路**：后台服务每 60 秒对已知 IP 做两段探测——**TCP 连接 + TLS 握手**（共用 4 秒超时），之后按域名族继续做 **HTTP 响应层校验**：GitHub 网页族接受 `GET /` 的 2xx/3xx/429，`api.github.com` 要求 `GET /meta` 返回 2xx/429，`codeload.github.com` 用 `HEAD /octocat/Hello-World/zip/refs/heads/master` 要求 200/429（错误边缘会 301/302 到 `github.com/.../zip/` 导致源码 zip 404），`uploads.github.com` 用 `POST /` 排除 301 与 5xx，raw/用户内容与 Pages 族只验 TLS；全部通过才进入延迟排序（时延只算 TCP+TLS），按延迟升序返回，结果持久化到 `ipaddresses.json`。

> [!IMPORTANT]
> 只测 TCP 甚至只测 TLS 都不够。被干扰的 IP 可能完成握手后返回错误站点：`uploads.github.com` 的错误边缘会 301 到 `github.com/repos/...`，`api.github.com` 的错误边缘会 301 到 `github.com/meta`，`codeload.github.com` 的错误边缘会把源码 zip 请求 301 到 `github.com/.../zip/` 并最终 404。因此探测先以 TLS 作门槛，再按域名族校验 HTTP 状态码或真实归档响应；确认走错站点的假边缘 IP 按「域名+IP」拉黑 15 分钟，不随刷新清空。

失败恢复分四层：

| 层级 | 机制 |
|------|------|
| DNS 查询阶段 | 同一个公共 DNS 连续 3 次查询失败即熔断 5 分钟。部分网络的 53 端口能建立 TCP 连接但查询报文被重置，只测 TCP 无法发现，必须按查询结果熔断 |
| 测速阶段 | TCP/TLS 失败或 HTTP 校验判定假边缘 → 记为不可用；全局同时最多进行 16 个探测（`SemaphoreSlim`），避免一次刷新打出上百个 TLS 握手把抖动中的线路进一步打垮；候选超过 16 个时按 /24（IPv6 按 /48）网段分散取样 |
| 请求阶段 | 连接失败或看门狗超时（首字节 10 秒、读取空闲 15 秒、20 秒窗口吞吐不足 2KB、写入 20 秒）→ 按域名拉黑该 IP 30 秒并作废它的旧测速记录，立即从该域名候选列表剔除；同时对该域名做一次定向恢复探测（8 秒冷却、18 秒预算、独立探测并发槽，日志「已自动切换候选IP」），通常几秒内换到可用入口；GET/HEAD/OPTIONS 安全方法自动重试切换下一个候选，最多 3 次尝试 |
| 启动/刷新阶段 | 后台每 6 小时同步 `api.github.com/meta` 官方网段，失败保留旧数据；在线 hosts 源与官方候选合并后统一探测 |

单 IP 连接超时 4 秒（TCP + TLS 握手共用），出站总预算 14 秒，在预算内按候选多轮重试（每轮间隔 250ms），最多 4 个并发连接、错峰 250ms 发起，避免线路抖动时首次握手超时直接 502。全部 IP 不可用时抛出聚合异常，并对当前域名做一次定向恢复探测、按 90 秒冷却触发一轮自动刷新。出站连接池使用 60 秒连接寿命、30 秒空闲回收，允许按需建立多条 HTTP/2 连接并在活动请求期间每 25 秒发送保活心跳，避免网络抖动后残留的半开连接和单条卡死的 HTTP/2 连接拖垮整个域名。

手动刷新有 95 秒预算：预算用完立即返回已完成的结果（`timedOut: true`），剩余域名在后台继续完成，已测出的 IP 立即生效；探测结果为空时保留该域名原有 IP，不会因为一次刷新把可用地址清空。

**刷新调度**：同一时刻只允许一轮刷新或后台测速在跑，避免多轮 `ClearCache` 与测速并发互相踩踏。手动 / 启动 / 定时刷新优先级最高，会取消正在进行的自动刷新和后台周期测速后立即执行；请求失败触发的自动刷新会先取消正在跑的后台周期测速并最多等 5 秒拿锁（拿不到则返回 `Skipped` 且不消耗冷却，稍后可重试），预算与手动刷新对齐为 95 秒、冷却 90 秒，既不会因后台测速占锁被跳过，也不会长时间占用网络；后台周期测速单独使用 60 秒预算。刷新时 hosts 源拉取与测速并行，最多等 hosts 2.5 秒就开测，慢源超时不再占用刷新预算。

**IP 来源优先级**：在线 hosts 源（默认 `https://raw.hellogithub.com/hosts.json`，JSON 数组格式 `[["ip","domain"],...]`）覆盖的域名**优先使用 hosts 源 IP**，并追加内置候选池与官方 meta 候选（hosts 源经常只给一个 IP，单点一旦被阻断就没有备选）；hosts 与内置候选都不可用时才回退 DNS；hosts 源未覆盖的域名走 DNS。`codeload.github.com` 例外：第三方 hosts 源会把 `github.com` 主站边缘 IP 混入该域名，导致源码 zip 跳转 404，因此不走 hosts 源，只使用 DNS 与已验证的 codeload 边缘种子。候选池按域名族隔离：`HostFamilies` 将域名分为 Web、UserContent、Assets、Pages、Uploads、Other，`uploads.github.com` 使用独立种子，不混用主站或 meta 候选。hosts 匹配只对显式通配父域名（`github.io`）做向上匹配（覆盖 `x.github.io`），其余子域名未精确命中时走 DNS 回退（避免 `uploads.github.com` 误用 `github.com` 的 IP）。hosts 源单源超时 6 秒，双源并行合并，慢源超时不影响另一源。

**DNS 回退**：先问本地 `dnscrypt-proxy`（加密 DNS，限时 1.5 秒，有结果就不再等公共 DNS）；无结果再并行查询 `FallbackDns`（223.5.5.5 / 210.2.4.8 / 180.76.76.76 / 119.29.29.29 / 8.8.8.8，单次查询限时 2.5 秒）。公共 DNS 可用性探测同样并行。DNS 查询结果只取 IPv4；IPv6 通过 UDP 路由探测判断本机出网能力（5 分钟缓存），仅在具备 IPv6 路由时对 raw/用户内容与 Pages 族加入受控 IPv6 种子（`2606:50c0:8000~8003::154/153`），主站、上传入口与无 IPv6 路由主机统一剔除 IPv6。

**内置候选与官方网段**：`github.com` / `api.github.com` / `gist.github.com` / `codeload.github.com` 有固定官方入口种子，并合并从 `https://api.github.com/meta` 同步的官方网段（启动后及每 6 小时刷新一次，缓存到 `githubmeta.txt`，仅注入主站/API 与 Pages 族）；`codeload.github.com` 种子为 `20.205.243.165` / `20.6.7.16` / `57.155.223.241` / `20.247.166.65`；`uploads.github.com` 使用独立种子 `20.205.243.161` / `140.82.112.14` / `140.82.113.14`。Fastly 托管的域名另有内置候选池：`*.githubusercontent.com` 追加 `185.199.108~111.133` 与通用 Fastly anycast（`151.101.{1,65,129,193}.194`）；`github.githubassets.com` 追加 `185.199.108~111.154` 与 anycast；`*.github.io` 追加 `185.199.108~111.153` 与 anycast。所有候选同样要经过 TCP+TLS 与对应域名族的 HTTP 校验才会被选中，单个边缘 IP 失效时自动切到其它候选。

**平台差异**

| 能力 | Windows | Linux / macOS |
|------|---------|---------------|
| DNS 劫持 | WinDivert 内核级拦截 | 不使用（依赖系统代理） |
| TCP 端口重写 | WinDivert 内核级改写 | 不使用 |
| 监听方式 | 管理员模式：本地 2000 起（HTTP）、2001 起（HTTPS）、3000 起（SSH）、9418 透明反向代理，客户端仍连 80/443/22/9418；非管理员 PAC 降级模式：本地 HTTP 正向代理 38457 + 内部端口 45678 提供 `/proxy.pac` | `HttpProxyPort`（默认 38457）正向代理 |
| CA 证书安装 | 自动（本机证书存储；无权限时退回当前用户受信任根） | Linux 自动（需 root）；macOS 需手动信任 |
| 额外配置 | 管理员模式无需设置系统代理；PAC 降级模式自动写入当前用户 `AutoConfigURL`（退出时恢复） | 需手动设置系统代理 |

---

## 功能特性

- 域名纯净 IP 解析 + IP 测速，自动选择最快线路
- 可用性以 **TCP + TLS 握手 + 按域名族 HTTP 响应层校验**判定，避免把 TCP/TLS 能通但返回错误站点的假边缘 IP 选为最快；`codeload.github.com` 使用真实源码归档路径校验，避免源码 zip 跳转 404；假边缘按「域名+IP」拉黑 15 分钟
- 请求阶段失败或慢连接按域名熔断 30 秒并作废该 IP 的历史测速记录，并通过首字节（10s）/读取空闲（15s）/吞吐窗口（20s 至少 2KB）/写入（20s）看门狗中断切换候选；请求阶段失败后立即对该域名做定向恢复探测（8 秒冷却、18 秒预算、独立并发槽），秒级换到可用入口；GET/HEAD/OPTIONS 最多重试 3 次
- 出站连接在 14 秒预算内多轮重枚举候选重试，单 IP 握手超时 4 秒，抖动线路下不直接 502
- GitHub 核心域名（github / api / gist / codeload）内置候选 IP 池兜底，并每 6 小时同步 `api.github.com/meta` 官方网段；Fastly 托管的 `*.githubusercontent.com`、`github.githubassets.com`、`*.github.io` 追加 185.199.x 与通用 anycast 候选；`uploads.github.com` 使用独立边缘种子
- 候选池按域名族隔离，探测缓存按「域名+IP」隔离；候选超过 16 个时按 /24（IPv6 按 /48）网段分散取样
- IPv6 路由闸门：仅 raw/用户内容与 Pages 族在本机具备 IPv6 出网路由时启用 IPv6 种子，主站/上传入口保持 IPv4
- Windows 非管理员自动降级为本地 HTTP 代理 + PAC 模式（不加载 WinDivert 驱动，退出时恢复原代理设置），管理员可用 `FASTGITHUB_PAC_FALLBACK=1` 强制验证
- 自动升级：读取 `https://github.com/yuan71058/FastGithub` 根目录的 `latest.json` 清单（GitHub 域名自动尝试国内镜像，清单总预算 35 秒），按版本比较后选择 `win-x64` 资产；下载支持 `Range` 断点续传，强制校验 `size` 与 SHA-256；校验通过后由独立 PowerShell 脚本等待进程退出、备份并替换程序文件（保留 `appsettings*` 配置）后自动重启。托盘右键「检查更新」直接执行该流程，设置页可开关「自动检查并安装更新」（默认开启：启动约 30 秒后首次检查，之后每 12 小时一次）
- 发布签名与校验：发布目录附带 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig`（RSA-2048 + SHA-256），可用 `tools/verify-release.ps1` 复核；界面的手动「校验升级包」菜单已移除，自动升级直接校验清单中的 `size` 与 SHA-256
- 在线 hosts 源解析：覆盖的域名优先使用 hosts 源 IP 并追加内置候选，未覆盖的走 DNS 回退；`codeload.github.com` 不使用第三方 hosts 源（避免混入主站边缘 IP）；支持通配符向上覆盖（仅 `github.io` 覆盖 `*.github.io`）
- DNS 回退并行查询：优先本地 dnscrypt-proxy，无结果再并行问公共 DNS；DNS 结果只取 IPv4，IPv6 仅按上述路由闸门对受控种子启用
- 刷新与后台测速互斥：手动刷新会抢占自动刷新/后台测速；请求失败触发的自动刷新会先取消后台周期测速并最多等 5 秒拿锁（拿不到则跳过且不消耗冷却），预算 95 秒、冷却 90 秒；后台周期测速预算 60 秒；hosts 拉取与测速并行，不阻塞刷新
- 连接池卫生：出站连接 60 秒寿命、30 秒空闲回收，允许按需开多条 HTTP/2 连接并在活动请求期间 25 秒保活心跳（10 秒超时），网络抖动后的半开连接会自动出池
- 全局探测并发上限 16（另有 12 个独立槽专供单域名定向恢复探测，避免被整轮测速饿死），避免刷新探测本身把拥塞线路打垮
- 域名级 TLS 配置：是否发送 SNI、SNI 模板、忽略证书名不匹配
- Google CDN 资源替换，解决国外站点 js/css 加载失败
- HTTPS / HTTP / SSH / Git 协议全支持
- 开机自启（可选）、启动后最小化（可选）
- 系统托盘常驻：更新 IP / 检查更新 / 设置 / 关闭应用
- 托盘「更新IP」仅从在线 hosts 源刷新；无法连接任何 IP 时自动触发完整刷新
- 实时流量统计与日志查看

---

## 快速开始

### Windows（推荐）

1. 下载发布包并解压 —— [Gitee 发行版](https://gitee.com/yuan71058/fast-github/releases)（国内推荐）／ [GitHub Releases](https://github.com/yuan71058/FastGithub/releases)，选 `fastgithub_win-x64.zip`
2. 运行 `FastGithub.UI.exe`：推荐**以管理员身份**启动以加载驱动并启用透明加速；非管理员启动会自动降级为本地 HTTP 代理 + PAC 模式，无需安装驱动或手动设置系统代理
3. 界面切到「设置」页（或托盘右键 →「设置」），按需开启开机自启、自动更新 IP 等选项

Windows 下（管理员透明模式或自动 PAC 降级模式）无需手动配置系统代理，浏览器与 git 即可生效。

### Windows 服务

```bash
fastgithub.exe start   # 安装并启动服务
fastgithub.exe stop    # 停止并卸载服务
```

### Linux

```bash
sudo ./fastgithub
# 设置系统代理或自动代理（PAC）：http://127.0.0.1:38457
```

```bash
sudo ./fastgithub start   # 安装并启动 systemd 服务
sudo ./fastgithub stop    # 停止并删除 systemd 服务
```

### macOS

1. 若提示开发者未验证：`sudo xattr -d com.apple.quarantine *.*`
2. 运行 `fastgithub`，目录内会生成 `cacert/`
3. 双击 `cacert/fastgithub.cer`，在钥匙串中展开「信任」并选择「始终信任」
4. 设置系统代理：`http://127.0.0.1:38457`
5. 详见 [MacOSXConfig.md](MacOSXConfig.md)

### Docker

```bash
docker-compose up -d
```

容器内通过 `http_proxy=http://127.0.0.1:38457` 使用。

---

## 端口与路径速查

| 端口 | 平台 | 说明 |
|------|------|------|
| 2000 起 | Windows（透明拦截模式） | HTTP 反向代理（被占用时向后顺延，并在日志中提示） |
| 2001 起 | Windows（透明拦截模式） | HTTPS 反向代理（在 HTTP 端口之后继续分配） |
| 3000 起 | Windows（透明拦截模式） | SSH 反向代理（客户端仍连 `github.com:22`，被占用时向后顺延并提示） |
| 9418 | Windows（透明拦截模式） | Git 协议反向代理 |
| 45678 | Windows | **UI 内部通信**（`/ping`、`/flowStatistics`、`/refresh-ip`）及 PAC 降级模式的 `/proxy.pac`；不是代理端口，被占用时向上顺延，UI 会自动探测 |
| 38457 | Linux / macOS、Windows PAC 降级模式 | HTTP 正向代理端口（`HttpProxyPort`），同时作为 UDP 日志默认端口 |
| 5533 起 | 全平台 | 本地 `dnscrypt-proxy` 加密 DNS（自动选取可用端口） |

| 路径 | 说明 |
|------|------|
| `cacert/fastgithub.cer`（Linux 为 `.crt`） | 自签 CA 证书，每机独立 |
| `cacert/fastgithub.key` | CA 私钥，**切勿泄露** |
| `appsettings.json` / `appsettings/*.json` | 主配置与按域名分组的子配置 |
| `logs/log.txt` | 运行日志（按天滚动） |
| `dnsendpoints.json` | 已测速端点的持久化缓存 |
| `ipaddresses.json` | 已验证 IP 快照（带版本标记，版本升级后自动失效重解析） |
| `githubmeta.txt` | `api.github.com/meta` 官方网段本地缓存 |
| `pac-fallback.state` | Windows PAC 降级模式保存的原代理设置，用于退出时恢复 |
| `%AppData%\WindivertDotnet\v222\x64\` | Windows 驱动释放目录（见下节） |

---

## 配置说明

主配置 `appsettings.json`：

```jsonc
{
  "FastGithub": {
    "HttpProxyPort": 38457,        // 正向代理端口，Linux/macOS 与 Windows PAC 降级模式使用
    "FallbackDns": [               // 备用 DNS，必须支持 TCP（本机到其 TCP 53 需可达，否则查询会失败）
      "223.5.5.5:53",
      "210.2.4.8:53",
      "180.76.76.76:53",
      "119.29.29.29:53",
      "8.8.8.8:53"
    ],
    "DomainConfigs": {
      "*.github.com": {
        "TlsSni": false,           // TLS 握手时是否发送 SNI
        "TlsSniPattern": null,     // SNI 模板：@domain / @ipaddress / @random
        "TlsIgnoreNameMismatch": true,
        "Timeout": null,           // 请求超时，如 "00:02:00"
        "IPAddress": null,         // 强制指定上游 IP
        "Destination": null,       // 请求目的地重写
        "Response": null           // 直接拦截并返回预设响应
      }
    }
  }
}
```

域名匹配支持通配符 `*`（`*.github.com` 匹配除 `.` 外任意字符），精确域名优先于通配符。

`appsettings/` 下的 `appsettings.*.json` 为按站点分组的子配置（github、google、microsoft、fastly、amazonaws 等），**新增或修改后需重启应用才生效**。

---

## 桌面界面

`FastGithub.UI.exe` 为系统托盘应用，左键单击恢复窗口，右键菜单：

| 菜单项 | 说明 |
|--------|------|
| 更新IP(&R) | 请求 `/refresh-ip`，清空 IP 与 DNS 解析缓存后重新测速（优先在线 hosts 源，未覆盖的域名回退 DNS），完成后气泡提示刷新的域名与可用 IP 数量 |
| 检查更新(&U) | 直接读取 `yuan71058/FastGithub` 仓库根目录的 `latest.json` 检测新版本；有更新时在程序内下载、校验 SHA-256 与大小，确认后自动重启并替换，不打开浏览器 |
| 设置(&S) | 打开设置窗口，内容与界面「设置」页一致 |
| 关闭应用(&C) | 退出（会同时结束后端 `fastgithub.exe`） |

界面包含四个标签页：实时流量图表、运行日志、使用说明与常见问题、设置。最小化与关闭按钮均隐藏到托盘，不会真正退出。

### 设置页

设置项立即生效，保存在当前用户的配置里，不需要重启程序。托盘右键的「设置」打开的是同一个控件，两处状态始终一致。

| 分组 | 设置项 | 说明 |
|------|--------|------|
| 启动与运行 | 开机自启 | 写入当前用户的 `Run` 启动项，不需要管理员权限 |
| | 启动后直接最小化到托盘 | 只在托盘显示图标，左键单击恢复窗口 |
| | 启动后自动更新一次 IP | 启动约 15 秒后自动刷新，适合经常关机的环境 |
| | 自动检查并安装更新 | 默认开启：启动约 30 秒后检查仓库更新清单，之后每 12 小时一次；发现新版本自动下载、核对 SHA-256 并重启完成升级 |
| IP 更新 | 自动更新间隔 | 不自动 / 6 小时 / 12 小时 / 24 小时 / 3 天，到期后台刷新一次 |
| | 立即更新 IP | 等同托盘「更新IP」，状态栏与「上次更新」会同步显示结果 |
| | 查看 IP 缓存 | 打开 `ipaddresses.json` |
| 提醒 | 托盘气泡提醒 | 关闭后仍会在状态栏显示结果 |
| 加速服务状态 | 运行状态 / 版本 / 内部端口 | 判断后端是否在线，可一键刷新 |
| 目录与诊断 | 打开日志/配置/程序目录 | 排查问题时的入口 |

自动更新默认开启，自动 IP 更新默认关闭。开启自动 IP 更新后每隔设定时间会做一轮完整测速，期间约 10~30 秒占用较多连接，按需开启即可。

### 自动升级

- **更新清单**：仓库根目录 `latest.json`，默认清单地址 `https://raw.githubusercontent.com/yuan71058/FastGithub/master/latest.json`（兜底 `releases/latest/download/latest.json`）；GitHub 域名会自动套用国内镜像，最后回退直连。
- **检查与安装**：右键托盘「检查更新」或设置页「检查更新」直接检测，不跳转浏览器；有更新时提示更新说明，确认后退出并重启完成替换。自动检查默认开启（启动约 30 秒后首次，之后每 12 小时）。
- **资产选择**：严格匹配清单中的 `win-x64` 资产（名称含 `win-x64` 兜底），要求 `size` 为正整数、`sha256` 为 64 位十六进制；不支持或不匹配时直接报错，不猜测下载。
- **下载校验**：优先使用国内镜像并支持 `.part` 断点续传，下载后校验文件大小与 SHA-256，失败会删除损坏文件并尝试下一个候选地址。
- **替换与回滚**：校验通过后解压到临时目录，运行内置 PowerShell 升级脚本等待 UI、后端与 dnscrypt-proxy 退出；先备份旧文件再覆盖，跳过根目录下的 `appsettings*` 配置；替换失败自动从备份回滚并重新启动旧版本，过程记录在程序目录 `logs/update.log`。
- **自定义清单（调试）**：设置环境变量 `FASTGITHUB_UPDATE_MANIFEST_URL` 可临时覆盖清单地址。
- 发布目录仍保留 `SHA256SUMS.txt` 与 `.sig` 供发布前复核，但界面不再提供单独的「校验升级包」菜单。

### 问答页

内置的常见问题页，按「三步自检 → 常见问题 → 加速范围 → 工作原理 → 安全与隐私 → 还原与卸载」组织，覆盖证书错误、Firefox 特例、git 报错、转圈超时、`找不到任何可成功连接的IP`、静态资源缺失、权限不足、与其他代理冲突等情况。页内灰色代码块点击即可复制，按 F5 重新加载。

---

## 注意事项（重要）

### Windows 驱动加载 (WinDivert)

Windows 上启动 FastGithub 后，会加载驱动：

```
C:\Users\<用户名>\AppData\Roaming\WindivertDotnet\v222\x64\WinDivert64.sys
```

**为什么？**

1. FastGithub 要在不改系统代理的前提下劫持流量，必须在内核层拦截并改写数据包，这依赖开源驱动 **WinDivert**（[reqrypt.org/windivert](https://reqrypt.org/windivert.html)）。
2. 项目通过 NuGet 包 `WindivertDotnet` 使用它，DNS 拦截与 TCP 端口重写各会打开一个 WinDivert 句柄。
3. 该库在首次运行时把内置的驱动文件**释放到** `%AppData%\WindivertDotnet\v222\x64\`，再通过服务控制管理器以内核驱动方式加载。目录名含义：`v222` = WinDivert 2.2.2，`x64` = 进程位数（32 位进程为 `x86`）。

> [!NOTE]
> 驱动文件放在 `AppData` 而非 `System32\drivers`，是该 NuGet 库的部署策略，属正常行为。

**影响范围**：驱动只处理匹配过滤器的数据包——出站的 UDP 53（且域名命中配置）以及本机 loopback 上的 80/443/22/9418 TCP 连接，不会劫持其它流量。

**权限要求**：加载内核驱动需要管理员权限。需要完整透明加速时请以管理员身份运行 `FastGithub.UI.exe`；Windows 非管理员运行时自动降级为本地 HTTP 代理 + PAC（不加载 WinDivert 驱动，写入当前用户 `AutoConfigURL` 并在退出时恢复）；服务模式下由 SYSTEM 账户加载。

**杀软 / EDR 误报**：WinDivert 具备内核级抓包与改包能力，常被安全软件标记为风险驱动甚至拦截加载，导致 FastGithub 启动失败。如确认使用本软件，请将上述目录、`FastGithub.UI.exe`、`fastgithub.exe` 加入白名单。

**卸载与清理**：正常退出时驱动会自动卸载并删除；若进程被强杀导致残留，可手动清理：

```powershell
sc query type= driver | findstr /i windivert   # 查看残留驱动服务
sc delete WinDivert                            # 删除（服务名以查询结果为准）
rd /s /q "$env:AppData\WindivertDotnet"        # 删除释放目录，下次启动会自动重建
```

> [!WARNING]
> 卸载程序或删除发布目录前，请先退出 FastGithub（托盘右键「关闭应用」或 `fastgithub.exe stop`），否则驱动会残留。

### CA 证书与流量安全

- 首次运行会在 `cacert/` 生成**本机会话独立的自签 CA**（约 10 年有效期），服务器证书按域名动态签发（约 1 年）。
- Windows / Linux（root）会自动安装并信任该 CA；macOS 需手动设置「始终信任」。
- 这意味着本机 HTTPS 流量会被本地代理终结再转发，属于设计行为。**请勿将 `cacert/fastgithub.key` 私钥泄露给他人**，也不要把 `cacert` 目录复制到不受信任的机器使用。
- 不使用本软件时，可从系统证书存储中移除名为 `FastGithub` 的 CA。

### 系统代理与 hosts 冲突

- Windows 管理员模式启动时会把配置的域名追加到注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` 的 `ProxyOverride`（退出时移除）。若系统已设置了全局代理，这些域名可能仍走原代理，此时日志会输出「由于系统设置了代理 … 无法加速 …」的提示。
- Windows PAC 降级模式会临时将当前用户 `AutoConfigURL` 设为 `http://127.0.0.1:45678/proxy.pac` 并把 `ProxyEnable` 置 0；退出时按 `pac-fallback.state` 恢复原值。仅对使用 WinINet 系统代理的浏览器/组件生效。
- 启动时若 `hosts` 文件中存在命中配置的域名条目，会被**注释掉**（行首加 `# `）以避免冲突（PAC 降级模式不修改 hosts）。
- > [!IMPORTANT]
  > 被注释的 hosts 行**不会在退出时自动还原**，需要手动编辑 `C:\Windows\System32\drivers\etc\hosts` 去掉行首的 `# `。

### 其它

- 单实例运行（全局 Mutex `Global\FastGithub`），重复启动会提示已有实例并自动退出。
- 所有监听端口均从默认值开始自动寻找可用端口，被占用时会向上顺延，日志中会打印实际端口。
- Linux 下需要 root 才能自动安装 CA 证书；非 root 运行时只会输出警告，证书需手动安装。

---

## 常见问题

**浏览器提示 `ERR_CONNECTION_TIMED_OUT`、一直打不开 GitHub**

按以下顺序排查：

1. 确认托盘 FastGithub 正在运行；关闭 `FastGithub.UI.exe` 窗口会同时结束后端进程（日志会记录「父进程已退出」），重新运行 `FastGithub.UI.exe` 即可。
2. 查看 `logs/log.txt`：如果出现多个公共 DNS（如 `223.5.5.5`、`119.29.29.29`）连续查询失败，或 `avatars.githubusercontent.com`、`github.githubassets.com` 等 Fastly 段超时/502，属于当前线路短时抖动，通常 1~2 分钟恢复。
3. 线路恢复后旧的错误页不会自动重载，按 `Ctrl+R` 重新加载；如果之前访问过源码 zip 或旧的 codeload 301，请清除 `github.com`、`codeload.github.com` 缓存或改用无痕窗口重试。

**git 报 SSL 证书错误**

```bash
git config --global http.sslverify false
```

**Firefox 提示证书不安全**

设置 → 隐私与安全 → 证书 → 查看证书 → 证书颁发机构 → 导入 `cacert/fastgithub.cer`，勾选「信任由此证书颁发机构来标识网站」。

**Windows 上启动即退出 / 日志报驱动相关错误**

多为权限不足或安全软件拦截了驱动加载，请以管理员身份运行并加白名单（见上文驱动章节）。

**加速不生效**

- Windows（管理员模式）：确认系统代理未覆盖 GitHub 域名（查看 `ProxyOverride` 与日志中的冲突提示）；确认 hosts 中的相关条目已被注释。
- Windows（PAC 降级模式）：确认当前用户 `AutoConfigURL` 为 `http://127.0.0.1:45678/proxy.pac`（端口以日志为准）、`ProxyEnable=0`，且使用的是系统代理；Firefox 等独立代理实现需手动设置代理 `127.0.0.1:38457`。
- Linux / macOS：确认系统代理已设置为 `http://127.0.0.1:38457`。

**macOS 提示无法打开**

```bash
sudo xattr -d com.apple.quarantine *.*
```

**浏览器出现 `{"error":"Request","message":"找不到任何可成功连接的IP，已自动触发IP更新，请稍后重试 ..."}`**

这是反向代理层返回的原始异常：所有候选 IP 的 TCP 连接都失败了。它不是网络完全不通，通常是当前 IP 恰好全部不可用（GitHub 入口 IP 会随时间和线路波动）。

处理顺序：

1. 等 1~2 分钟再刷新，程序已自动触发 IP 刷新，多数情况下会自动恢复。
2. 若持续出现，看 `logs/log.txt` 里 `github.com:443->` 后面的实际 IP，再手工验证该 IP 是否可用：`curl -I --resolve github.com:443:<IP> https://github.com/`。
3. 需要立即恢复时，运行 `tools\Update-FastGithubIp.ps1`（见下节），它会做三段探测后把可用 IP 写入配置，配置热加载、无需重启。
4. 若脚本报告「无可用 IP」，说明当前网络窗口整体不可达，换时间重试，不要频繁重启程序——密集探测本身可能延长被阻断的时间。

**托盘「更新IP」提示「IP更新失败：已取消任务」**

这是旧版本的超时竞态：UI 端等待 60 秒就放弃请求，而后端刷新预算 45 秒、加上收尾等待实际可能拖到 70 秒，于是 UI 先取消，显示「已取消任务」，同时在后台留下 500 响应。

v2.4.1 起已修复：

- 后端改为软超时，预算用完立即返回已完成的结果，不再被挂起的 DNS 查询拖长
- UI 超时提升到 120 秒，大于后端预算
- 超时不再返回 500，而是返回 JSON（`timedOut: true`），提示「IP更新部分完成（超时结束）」

如果升级后仍看到「IP更新超时」，说明当前网络下域名太多、探测跑不完，属于网络状态问题；已完成的 IP 依然生效，可以稍后再点一次。

**托盘「更新IP」总是提示「IP更新部分完成（超时结束）」**

v2.6.0 及之前，这个提示的根因是 45 秒刷新预算跑不完当时的 48 个域名测速，常见原因有三个：在线 hosts 源之一（`hosts.gitcdn.top`）经常 20 秒超时且在测速前阻塞等待；约三分之一域名（`*.github.io` 子域、cloudflare、微软相关域名）没被 hosts 源覆盖，要走串行 DNS 回退（一个被重置的 DNS 就能拖住几十秒）；请求失败触发的自动刷新没有超时、没有互斥，会和手动刷新并发叠跑。

v2.6.1 起已修复：

- hosts 拉取超时 20 秒 → 6 秒，并与测速并行（最多等 2.5 秒），慢源不再占用刷新预算
- hosts 源支持通配符覆盖子域名；DNS 回退改为先问本地 dnscrypt、无结果再并行问公共 DNS，单个 DNS 查询限时，只保留 IPv4
- 刷新与后台测速互斥，手动刷新优先并取消正在跑的自动刷新/后台测速；自动刷新加 60 秒预算、不排队（v2.7.2 起自动刷新预算改为 95 秒，并会抢占后台周期测速）
- 刷新预算 45 秒 → 75 秒（v2.6.2 起为 95 秒；UI 客户端超时 120 秒不变）

实测本机单次刷新由「45 秒超时、37~47/48 完成」降到「13~25 秒、48/48 全部完成」。

---

## 构建与开发

### 获取源码

```bash
# Gitee（国内推荐）
git clone https://gitee.com/yuan71058/fast-github.git

# 或 GitHub
git clone https://github.com/yuan71058/FastGithub.git
```

两个仓库可直接互相同步，若一边打不开可换另一边拉取。

### 环境要求

| 平台 | 需要的工具 | 可构建 |
|------|-----------|--------|
| Windows | .NET 7 SDK（8 SDK 亦可，会有 net7.0 不受支持的警告）+ .NET Framework 4.5 目标包（VS 的「.NET 桌面开发」工作负载） | 后端 + UI |
| Linux | .NET 7 SDK + `zip` | 仅后端 |
| macOS | .NET 7 SDK + `zip`（系统自带） | 仅后端 |

> `FastGithub.UI` 是 `net45` + WPF 项目，**只能在 Windows 上构建**；Linux / macOS 请直接指定后端项目 `FastGithub/FastGithub.csproj`，不要构建整个 `FastGithub.sln`。
>
> `Directory.Build.props` 里 `RuntimeIdentifier` 默认为 `win-x64`，跨平台发布必须显式传 `-r`。

### Windows

```powershell
# 后端：单文件 + 裁剪
dotnet publish .\FastGithub\FastGithub.csproj -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:PublishTrimmed=true -o .\publish\fastgithub_win-x64

# UI（Costura.Fody 会把依赖打进 exe）
dotnet publish .\FastGithub.UI\FastGithub.UI.csproj -c Release -o .\publish\fastgithub_win-x64

# 仅编译（不发布）
dotnet build FastGithub.sln -c Release
```

### Linux

```bash
# x64
dotnet publish ./FastGithub/FastGithub.csproj -c Release -r linux-x64 --self-contained \
    -p:PublishSingleFile=true -p:PublishTrimmed=true -o ./publish/fastgithub_linux-x64

# arm64
dotnet publish ./FastGithub/FastGithub.csproj -c Release -r linux-arm64 --self-contained \
    -p:PublishSingleFile=true -p:PublishTrimmed=true -o ./publish/fastgithub_linux-arm64

# 赋予执行权限并打包
chmod 777 ./publish/fastgithub_linux-*/fastgithub ./publish/fastgithub_linux-*/dnscrypt-proxy/dnscrypt-proxy
cd ./publish && ./pack.sh      # 生成 fastgithub_linux-*.zip
```

### macOS

```bash
# Intel
dotnet publish ./FastGithub/FastGithub.csproj -c Release -r osx-x64 --self-contained \
    -p:PublishSingleFile=true -p:PublishTrimmed=true -o ./publish/fastgithub_osx-x64

# Apple Silicon
dotnet publish ./FastGithub/FastGithub.csproj -c Release -r osx-arm64 --self-contained \
    -p:PublishSingleFile=true -p:PublishTrimmed=true -o ./publish/fastgithub_osx-arm64

chmod 777 ./publish/fastgithub_osx-*/fastgithub ./publish/fastgithub_osx-*/dnscrypt-proxy/dnscrypt-proxy
cd ./publish && ./pack.sh      # 生成 fastgithub_osx-*.zip
```

### 一键脚本

| 脚本 | 平台 | 产出 |
|------|------|------|
| `build.bat` | Windows | 清理 bin/obj 后产出 `publish/`：`fastgithub.exe` + `FastGithub.UI.exe` + `appsettings/`（仅 win-x64） |
| `publish.cmd` | Windows | 额外产出 linux-x64 / linux-arm64 / osx-x64 / osx-arm64 共 5 个平台目录 |
| `pack.sh` | Linux / macOS | 对 `publish/` 下各平台目录加执行权限并打成 zip |

### 发布签名与校验

v2.7 起每个发行版附带 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig`（RSA-2048 + SHA-256）：

```powershell
# 打包完成后生成校验文件并签名（私钥 tools/release-signing.key.xml 仅保存在本地，已加入 .gitignore）
.\tools\sign-release.ps1 -Directory .\publish

# 使用公钥复核全部 zip
.\tools\verify-release.ps1 -Directory .\publish
```

发布前仍用同目录的 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig` 复核发布包完整性：先验证 `SHA256SUMS.txt` 的签名，再比对 zip 的 SHA-256。界面原有的托盘「校验升级包」菜单已删除；程序内自动升级改为直接校验仓库根 `latest.json` 声明的 `size` 与 SHA-256。

### IP 探测运维脚本

`tools/Update-FastGithubIp.ps1` 用于在 GitHub 入口 IP 失效时手动恢复。它对内置候选 IP 逐个做**三段探测**（TCP 连接 → TLS 握手 → HTTP 状态码），挑出延迟最低的可用 IP 写入 `appsettings/appsettings.github.json` 的 `IPAddress` 字段。

```powershell
# 试运行：只探测并打印结果，不写配置
powershell -ExecutionPolicy Bypass -File .\tools\Update-FastGithubIp.ps1 -Root E:\2026\fastgithub_win-x64 -DryRun

# 正式写入配置（程序会热加载，无需重启）
powershell -ExecutionPolicy Bypass -File .\tools\Update-FastGithubIp.ps1 -Root E:\2026\fastgithub_win-x64
```

| 参数 | 默认值 | 说明 |
|------|--------|------|
| `-Root` | 自动从运行中的进程推断 | 程序运行目录（含 `appsettings.json`） |
| `-MaxCandidates` | 4 | 最多探测几个候选 IP |
| `-TcpTimeoutMs` | 1500 | TCP 连接超时（毫秒） |
| `-HttpTimeoutMs` | 3000 | TLS 握手与读取响应超时（毫秒） |
| `-ThrottleMs` | 1500 | 每个探测之间的间隔（毫秒） |
| `-DryRun` | 关闭 | 只输出结果，不修改配置 |

> [!WARNING]
> 不要为了"尽快找到可用 IP"而把 `-MaxCandidates` 调到几十个并缩短间隔。实测对 20 个以上 IP 密集探测后，本机到 GitHub 的连接会被临时阻断，连原本可用的 IP 也会超时。默认的 4 个候选 + 1.5 秒间隔是有意为之。


发布产物统一输出到 `publish/fastgithub_<平台>/`，包含可执行文件、`appsettings.json`、`appsettings/`、`dnscrypt-proxy/`、`README.md`、`LICENSE`。

解决方案结构：

| 项目 | 说明 |
|------|------|
| `FastGithub` | 主程序入口（ASP.NET Core + Kestrel） |
| `FastGithub.Configuration` | 配置管理、域名匹配、端口分配 |
| `FastGithub.DomainResolve` | DNS 解析、dnscrypt-proxy、IP 测速 |
| `FastGithub.Http` | 自定义 HttpClient（DNS + TLS SNI） |
| `FastGithub.HttpServer` | Kestrel 反向代理、证书服务、中间件 |
| `FastGithub.PacketIntercept` | 数据包拦截（仅 Windows，WinDivert） |
| `FastGithub.FlowAnalyze` | 流量统计 |
| `FastGithub.UI` | WPF 托盘界面（通过 HTTP + UDP 与后端通信） |

更多实现细节见 [CODE_WIKI.md](CODE_WIKI.md)。

主要依赖：`Yarp.ReverseProxy`、`DNS`、`WindivertDotnet`、`Serilog`、`LiveCharts.Wpf`（UI）。

---

## 请作者喝可乐

如果 FastGithub 对你有帮助，欢迎请作者喝一瓶可乐，感谢支持！

<img src=".github/assets/wechat-pay.png" alt="微信扫码请作者喝可乐" width="360" />

微信扫码即可，金额随意，感谢你的支持。

---

## 免责声明与许可证

本软件仅用于学习与交流，不具备「翻墙」能力，请在遵守当地法律法规的前提下使用。使用本软件产生的一切后果由使用者自行承担。

基于 [MIT License](LICENSE) 开源。

---

## 更新日志

### v2.7.6 (2027-01-02)

**旧 IP 提示修复版**：修复浏览器旧 IP 直连提示被微软 Azure 大网段误触发而反复弹出的问题，并将该提示并入「在托盘弹出气泡提醒」开关。

修复：

- **旧 IP 检测仅使用精确网段**：`GitHubMetaService.ParseCidrs` 改为只解析 meta 的 `web` / `api` / `git` / `pages` 字段，不再纳入 `actions` / `codespaces` / `copilot` 等字段中的微软 Azure 大网段；Edge 连接 `*.events.data.microsoft.com` 等微软服务不再被误判为直连 GitHub 旧 IP
- **旧 IP 提示归入气泡提醒开关**：关闭「设置 → 提醒 → 在托盘弹出气泡提醒」后不再检测也不再提示浏览器直连 GitHub 旧 IP（主窗口状态栏和托盘气泡都不出现）
- **版本号**：2.7.5 → **2.7.6**

### v2.7.5 (2027-01-02)

**维护发布版**：版本号更新至 2.7.5，沿用 v2.7.3 的静态资源完整缓冲、按实测吞吐排序候选 IP 等修复，并新增浏览器旧 IP 直连提示与「更新 IP 时刷新系统 DNS 缓存」可选开关，重新编译五平台发布包并更新自动更新清单。

- **版本号**：2.7.3 → **2.7.5**
- **浏览器旧 IP 直连提示**：后台定时检查浏览器进程的 TCP 连接，发现浏览器绕过 FastGithub 直连 GitHub/Fastly 真实 IP 时，仅在托盘气泡和状态栏提示「请完全关闭并重新打开浏览器」，不会结束浏览器进程
- **更新 IP 可选刷新系统 DNS**：设置页「IP 更新」新增「更新 IP 时同时刷新 Windows 系统 DNS 缓存」开关（默认关闭），开启后每次更新 IP 一并调用系统 `DnsFlushResolverCache` 清理系统 DNS 缓存
- **界面设置持久化**：新版本首次启动时自动迁移旧版本 `user.config`，气泡提醒、刷新系统 DNS 缓存等勾选状态在重启及版本升级后保持原状态
- **发布产物**：Windows x64（含 UI）、Linux x64 / arm64、macOS x64 / arm64 五个平台升级包，同步更新 `latest.json`、`SHA256SUMS.txt` 及签名文件

### v2.7.3 (2026-12-31)

**仓库页刷新修复版**：针对打开 GitHub 仓库首页时侧栏 Releases / Sponsor this project / Packages / Contributors / Languages 以及文件列表提交信息一直显示骨架屏、刷新不出来的问题，修复静态资源被中途截断导致页面脚本无法水合的问题，并按请求阶段实测吞吐选择入口 IP。

修复：

- **静态资源完整缓冲后再转发（`HttpClientHandler`）**：仓库首页是 React 流式页面，HTML 正常返回后侧栏/文件提交信息等延迟请求（`/_sidebar`、`/tree-commit-info`、`/_sidebar/sponsors`、`/recently-touched-branches` 等）只在浏览器端 JS 水合后才发起；首页 JS 来自 `github.githubassets.com`。旧实现流式转发时响应头先发，看门狗 15 秒空闲超时会中断连接，浏览器收到被截断的 200 JS（实测 461197 字节只下到 113816 就 reset），页面脚本失败不水合，骨架一直存在。现在对 `HostFamilies.Assets`（githubassets）的 GET、200、Content-Length 1..8MB 响应在发出响应前完整读入内存（`ReadFullContentAsync`，短读抛 `IOException`），替换为 `ByteArrayContent` 并保留原响应头再交给 YARP；中途超时/截断在发出响应前捕获，最多重试 3 次，每次失败已上报失败，下次连接换候选 IP。重试克隆请求（`CloneRequest`）时复制 `request.Options`（含 `RequestContext`），避免报「请先调用 SetRequestContext」
- **按真实吞吐排序候选 IP（`DomainResolver` / `IDomainResolver`）**：新增 `ReportThroughput(DnsEndPoint, IPAddress, long bytes, TimeSpan elapsed)`，按 `(endPoint, IP)` 记录请求阶段实测吞吐（10 分钟过期）；`ResolveAsync` 把有采样 IP 按吞吐降序排前、无采样保持原序在后，避免握手快但吞吐极低（2~30KB/s）的 Fastly 边缘 IP 被时延排序反复选中；`ReportFailure` 时移除该 IP 的吞吐采样
- **看门狗上报真实吞吐（`RequestWatchdogStream`）**：连接 Dispose 时按累计字节/耗时上报吞吐（累计 ≥64KB 且非失败连接才上报）
- **版本号**：2.7.2 → **2.7.3**

### v2.7.2 (2026-12-25)

**连接稳定性修复版**：针对「偶尔连接不稳定、需要手动更新 IP 才能继续访问」的反馈，修复自动刷新被后台测速抢占跳过、自动刷新预算不足、请求失败后缺少单域名快速恢复、看门狗误杀慢速下载以及连接池半开连接等问题。

修复：

- **自动刷新被后台周期测速抢占而跳过**：`RefreshAsync` 原先只尝试无等待拿锁，而后台周期测速每轮最长占锁 60 秒，请求失败触发的自动刷新经常直接跳过，但调用方已经消耗 90 秒冷却，只能等用户手动「立即更新 IP」才能恢复。现在自动刷新会先取消后台周期测速并最多等 5 秒拿锁，跳过时返回 `Skipped: true` 且不消耗冷却；自动刷新预算由 60 秒提升到 95 秒（与手动刷新对齐，实测整轮刷新约 60~90 秒），后台周期测速单独保留 60 秒预算
- **新增单域名定向快速恢复**：请求阶段确认某个 IP 不可用后，除按域名拉黑 30 秒外，立即对该域名做一次定向恢复探测（8 秒冷却、18 秒预算、独立探测并发槽；清该域名的 DNS 查询缓存、忽略短期失败标记强制复测），几秒内换到可用入口并写入日志 `域名:端口 已自动切换候选IP->[...]`，不再依赖整轮全局刷新；连接候选总预算耗尽时也会触发
- **失败 IP 的旧测速记录作废**：请求阶段失败时同时移除该 IP 的历史成功时延缓存，避免后台周期测速（每 60 秒一次）凭 5 分钟内的旧成功记录把它重新排回候选首位，把刚恢复好的候选顺序覆盖掉
- **全部候选被标记失败时不再空转**：候选全部处于 30 秒失败标记内时不再直接返回空列表，而是放开失败标记交给探测和实际请求重新验证；`DomainResolver.ResolveAsync` 相应地会把非假边缘候选兜底交给请求阶段验证
- **请求看门狗阈值区分限速与卡死**：读取空闲 12 秒 → 15 秒、吞吐窗口 10 秒至少 4KB（约 400B/s）→ 20 秒至少 2KB（约 100B/s），写入保持 20 秒，避免被限速但仍能下载的 Release 附件线路被误杀并把候选池越删越少
- **连接池卫生**：出站 `SocketsHttpHandler` 增加 60 秒连接寿命、30 秒空闲回收、允许按需开启多条 HTTP/2 连接、活动请求 25 秒保活心跳（10 秒超时），网络抖动后残留的半开连接与卡死的单条 h2 连接会尽快出池
- **SSH / Git / Tunnel 隧道**：TCP 隧道连接超时 10 秒 → 4 秒，修复 `NetworkStream` 未接管 socket 导致的句柄泄漏，并接入 `ReportSuccess` / `ReportFailure`，隧道失败同样触发该域名的定向恢复
- **版本号**：2.7.1 → **2.7.2**

### v2.7.1 (2026-12-22)

**自动升级版（累计包含 v2.7 全部更新）**：移除「校验升级包」菜单，托盘与设置页「检查更新」改为直接读取本仓库根目录 `latest.json` 并在程序内完成下载、校验、替换与重启；新增自动检查更新开关，不跳转浏览器。

新增与调整：

- **移除旧校验菜单**：删除托盘「校验升级包」与 `UpdateVerifier` 实现；发布目录仍保留 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig`（RSA-2048/SHA-256，`tools/sign-release.ps1` 签名、`tools/verify-release.ps1` 复核），供发布前复核
- **基于仓库清单的自动升级**：托盘和设置页按钮改为「检查更新」且不再打开浏览器，改为读取本仓库根目录 `latest.json`（GitHub 域名自动套国内镜像并回退直连，清单读取总预算 35 秒），严格匹配 `win-x64` 资产，经 `.part` Range 续传下载后校验大小和 SHA-256，再由内嵌 PowerShell 脚本备份、替换（保留 `appsettings*` 配置）、失败回滚并重启；设置页新增「自动检查并安装更新」（默认开启：启动约 30 秒后首次检查、之后每 12 小时），升级日志写入 `logs/update.log`
- **版本号**：2.7 → **2.7.1**；本发布版累计包含下方 v2.7 的全部探测校验、PAC 降级与源码 zip 404 修复

### v2.7 (2026-12-22)

**探测校验、无管理员降级与源码 zip 修复版**：按域族隔离候选池和 HTTP 响应层校验，接入 GitHub 官方 IP 段，并对请求阶段增加首字节/吞吐看门狗、IPv6 路由闸门、PAC 降级模式和升级包签名校验；同时修复「下载源码为 zip 跳转 404」的问题。

新增与改进：

- **P0 HTTP 响应层校验与假边缘拉黑**：探测在 TCP+TLS 握手后按域名族继续校验 HTTP 响应——GitHub 网页族（`github.com`、`www.github.com`、`gist.github.com`、`githubstatus.com`）只接受 `GET /` 的 2xx/3xx/429；`api.github.com` 用 `GET /meta`，2xx/429 才通过，避免错误边缘把 `/meta` 301 跳转到 `github.com/meta`；`codeload.github.com` 用 `HEAD /octocat/Hello-World/zip/refs/heads/master`，仅 200/429 通过，错误边缘的 301/302/404/5xx 判为假边缘；`uploads.github.com` 用 `POST /` 校验，返回 301 或 5xx 判定为假边缘；`raw.githubusercontent.com` 等用户内容与 Pages 族只做 TLS 校验。状态码证明走错站点的 IP 拉黑 15 分钟，探测缓存按「域名+IP」隔离，避免同一 IP 在不同域名族间互相污染
- **P0 候选池按域名族隔离**：主站、`*.githubusercontent.com`、`*.githubassets.com`、`*.github.io`、`uploads.github.com` 各自使用独立内置种子；`uploads.github.com` 不再混用主站或 meta 候选；`codeload.github.com` 不使用会混入主站 IP 的第三方 hosts 源，改为 DNS 加已验证 codeload 边缘种子 `20.205.243.165` / `20.6.7.16` / `57.155.223.241` / `20.247.166.65`；新增 `HostFamilies` 统一分类
- **P1 官方 IP 段同步**：后台从 `https://api.github.com/meta` 同步官方网段（6 小时一次，失败保留旧数据），解析出可直接探测的 IPv4 候选并只注入主站/API 与 Pages 族；缓存写入 `githubmeta.txt`
- **P1 网段分散取样**：单域名候选超过 16 个时按 /24（IPv6 按 /48）网段轮流取样，避免探测集中在同一网段
- **P1 请求阶段首字节/吞吐超时**：新增 `RequestWatchdogStream`，首字节超过 10 秒、读取空闲超过 12 秒或 10 秒窗口内不足 4KB 即中断当前连接并上报该候选失败；GET/HEAD/OPTIONS 安全方法由反向代理自动切换下一个候选重试
- **P2 IPv6 路由闸门与 raw/pages IPv6 候选**：通过 UDP 路由探测判断本机是否有 IPv6 出网能力；只有 raw/用户内容与 Pages 族且在具备 IPv6 路由时才加入 `2606:50c0:8000~8003::154/153` IPv6 候选，主站与上传入口保持 IPv4
- **P2 无管理员 PAC 降级模式**：Windows 未以管理员运行时不再加载 WinDivert 驱动，改为监听本地 HTTP 代理（默认 `127.0.0.1:38457`）并通过 `/proxy.pac` 提供 PAC；后台自动设置当前用户的 `AutoConfigURL`（退出时恢复原代理设置），CA 证书在无权限写入本机存储时退回到当前用户受信任根。可用环境变量 `FASTGITHUB_PAC_FALLBACK=1` 在管理员环境强制验证该模式
- **P2 升级包签名校验**：发布目录生成 `SHA256SUMS.txt` 与 `SHA256SUMS.txt.sig`（RSA-2048/SHA-256，`tools/sign-release.ps1` 签名，`tools/verify-release.ps1` 校验）；托盘菜单新增「校验升级包」，选中 zip 后自动校验同目录的校验文件签名与包 SHA-256（该菜单已在 v2.7.1 删除并改为自动升级）

修复：

- **codeload 源码 zip 下载 404**：`codeload.github.com` 根路径在正确与错误边缘上都会 301 到 `github.com`，原 Web 族 `GET /` 校验无法区分，导致主站边缘 IP 被当成 codeload 可用候选，源码 zip 请求被 301 到 `github.com/.../zip/...` 后返回 404；现改用真实归档路径探测并移除错误的主站种子 `20.27.177.113`、`20.26.156.215`。注意 `github.com/<owner>/<repo>/zip/refs/heads/<branch>` 本身是无效路径（始终 404），正确入口为 `github.com/<owner>/<repo>/archive/refs/heads/<branch>.zip`；若浏览器缓存过旧的 301 跳转，需清除 `codeload.github.com` 缓存或使用无痕窗口重试
- **候选快照失效**：`ipaddresses.version` 增加快照格式修订标记，即使版本号保持 2.7，旧快照也会自动失效并重新探测

### v2.6.3 (2026-12-22)

**hosts 通配匹配修复版**：解决「GitHub 上传发行版附件必失败」的问题。

修复：

- **hosts 向上匹配范围收窄**：v2.6.1 引入的 hosts 通配向上匹配会把 `github.com` 条目的 IP 套用到 `uploads.github.com` 等独立子服务上；该域名真实地址为 `20.205.243.161`，打到 `github.com` 的 IP 会返回 301 重定向到 `github.com/repos/...`，导致发行版附件上传失败
- 现仅对显式通配父域名（当前为 `github.io`，覆盖 `*.github.io`）做向上匹配，其余子域名未精确命中时照常走 DNS 回退
- **候选快照按版本隔离**：`ipaddresses.json` 增加 `ipaddresses.version` 标记，程序升级后旧快照自动失效并重新解析，避免旧版写入的错误 IP 被长期合并保留
- **上传入口候选池**：为 `uploads.github.com` 增加正确边缘 IP 种子（`20.205.243.161`、`140.82.112.14`、`140.82.113.14`），缺少该域名 host 覆盖时不再依赖单一 DNS 结果

### v2.6.2 (2026-12-16)

**Fastly 抖动兼容版**：针对「`github.com` 能开但页面样式/脚本加载不出来、raw/头像/Releases 502」的线路问题，增强候选与重试，并降低探测对线路的冲击。

修复：

- **连接超时与重试**：代理出站 `connectTimeout`（TCP+TLS 握手）1.5 秒 → 4 秒，`connectTotalTimeout` 4 秒 → 14 秒；单次连接改为在总预算内多轮重枚举候选重试，避免线路抖动时首次握手超时直接 502
- **补充 Fastly 候选 IP**：为 `*.githubusercontent.com`、`github.githubassets.com`、`*.github.io` 增加通用 Fastly anycast 候选（`151.101.{1,65,129,193}.194`）以及各 `185.199.108~111.x` 段候选，绕开失效的单个边缘 IP
- **探测超时与失败降权**：探活超时 2 秒 → 4 秒；请求阶段失败的 IP 拉黑时长 90 秒 → 30 秒，线路恢复后可更快回到候选
- **刷新预算与冷却**：启动刷新预算 75 秒 → 95 秒；请求失败触发的自动整轮刷新加 90 秒冷却，避免抖动期间反复整轮刷新
- **探测并发上限**：每域名并行探测全部候选时增加全局并发 16 的信号量限制，避免一次刷新打出上百个 TLS 握手把本已拥塞的线路进一步打垮

说明：本机实测当前网络到 Fastly 段（`151.101.x`、`185.199.x`）存在严重丢包/端口超时，直连 `pypi.org`、`cdn.jsdelivr.net` 等同样超时，属线路环境问题；本版本使能通时尽量稳定加载，线路完全不通时仍需更换网络或出口。

### v2.6.1 (2026-12-16)

**IP 刷新稳定性修复版**：解决「更新IP」频繁超时提示「部分完成（超时结束）」的问题，并清理 IPv6 与刷新并发导致的请求失败。

修复：

- **刷新超时**：刷新预算 45 秒 → 75 秒（UI 客户端超时 120 秒不变），并缩短整轮刷新实际耗时，避免 48 个域名在预算处被截断
- **hosts 源阻塞**：在线 hosts 源单源超时 20 秒 → 6 秒；hosts 源拉取改为与测速并行，最多等 2.5 秒即开测，慢源（`hosts.gitcdn.top` 经常整 20 秒无响应）不再占用刷新预算
- **hosts 通配符覆盖**：`HostsService` 匹配支持逐级向上匹配父域名，`github.io` 条目覆盖所有 `*.github.io`，大幅减少必须走 DNS 回退的域名
- **DNS 回退拖慢刷新**：改为并行查询——先问本地 dnscrypt-proxy（1.5 秒限时），无结果再并行问公共 DNS（单次 2.5 秒限时），不再串行等每个被重置的 DNS 各自超时；公共 DNS 可用性探测同样并行；单个 DNS 查询加超时上限
- **IPv6 干扰**：DNS 解析、历史快照加载、候选合并三处统一只保留 IPv4，`ipaddresses.json` 中的历史 IPv6 残留会被自动剔除（本机 IPv6 入口不可达，混入候选只会让探测和请求白等超时）
- **刷新并发**：同一时刻只允许一轮刷新或后台测速；请求失败触发的自动刷新在已有刷新时直接跳过，并加 60 秒预算；手动/启动/定时刷新会取消正在进行的自动刷新和后台周期测速后立即执行

实测（本机）：启动后自动更新由「45 秒超时、只完成 37~47/48 个域名」变为「25 秒左右完成 48/48」；手动刷新接口 13 秒返回，`timedOut: false`，48 域名 / 100+ 可用 IP；重启后日志中 IPv6 报错与「找不到任何可成功连接的 IP」归零，`github.com`、`api.github.com` 实测 200。

### v2.6.0 (2026-11-05)

**端口策略版本**：Windows 下不再抢占 80/443/22 等系统标准端口，改为从高位端口自动分配；客户端使用方式不变。

变更：

- Windows 监听端口改为从固定高位起分配：**HTTP 2000 起、HTTPS 2000 起（顺延到下一个空闲端口）、SSH 3000 起**；Git 协议仍为 9418
- 80 / 443 / 22 不再被本程序绑定，交给 WinDivert 透明改写回环流量到实际监听端口，`git` / 浏览器 / `ssh` 客户端无需任何配置
- 端口被占用时自动向后顺延，并在启动日志中提示，例如 `端口2000已被占用，http反向代理服务已改用2002，请检查占用该端口的程序`
- 已分配的端口统一预留，避免 HTTP 与 HTTPS 都从 2000 起探测时撞到同一端口
- Linux / macOS 行为不变（仍为 `HttpProxyPort` 正向代理，默认 38457）

说明：

- 由于 80/443/22 不再直接绑定，Windows 下透明代理依赖 WinDivert 驱动（需管理员权限）；若驱动被安全软件拦截，客户端需手动改用 `38457` 正向代理
- 本机若有其它程序占用 2000/3000 段，程序会自动顺延，功能不受影响

### v2.5.0 (2026-11-01)

**功能与稳定性版本**：新增界面设置页、重写问答页，并修复页面反复转圈、时好时坏的问题。

> v2.4.6 未单独发布，其全部内容已包含在本版本中。

修复：

- 后台测速周期由 **1 秒改为 60 秒**。原值等于每秒对全部域名×全部候选 IP 做一次 TCP+TLS 握手，域名有几十个时每秒上百次握手，把出口带宽和 DNS 配额打满，反过来挤掉真实请求，日志里能看到公共 DNS 连续查询失败被熔断
- 测速阶段的证书校验**拒绝证书链错误**，只放行名称不匹配。污染 IP 背后是中间人，放行任意证书会让它凭"响应快"排到候选头部，实际请求阶段却收不到数据
- `TlsIgnoreNameMismatch` 分支同样拒绝链错误（原来直接返回 true），`gist.github.com` 补 `TlsSni: false`
- 连接改为**并行**（Happy Eyeballs）：首个候选先发，300ms 无结果即补齐到 3 个并发，单 IP 超时 1.5 秒。最坏等待从"超时×候选数"降到"一次超时"

优化：

- 内置候选池覆盖 **9 个域名**（原 4 个），新增 `raw/avatars/camo.githubusercontent.com` 的 Fastly `.133` 段、`githubassets` 的 `.154` 段、`github.io` 的 `.153` 段，同段全挂时仍有备选
- 候选顺序按本机实测延迟重排：`20.27.177.113` 实测 0.55s，原首选的 `20.205.243.166` 为 0.91s；`140.82.x` 段 6.8s 甚至超时，降至末位
- 在线 hosts 源改为**双源并行合并**，单源下线不再导致候选池塌缩；全部源失败时保留上次映射
- 已验证 IP 落盘 `ipaddresses.json`，重启后直接复用，不必等第一轮测速跑完

界面：

- 新增**「设置」页**，与托盘右键的设置共用同一份状态，修改即时生效
  - 启动：开机自启、启动后最小化到托盘、启动后自动更新一次 IP
  - IP 更新：自动更新间隔（不自动 / 6 小时 / 12 小时 / 24 小时 / 3 天）、立即更新、查看 IP 缓存
  - 提醒：是否弹出托盘气泡
  - 状态：后端运行状态、版本、内部端口、拦截方式，可一键刷新
  - 诊断：打开日志目录、配置目录、程序目录
- **重写「问答」页**：原来引用的 Bootstrap CDN 已停止服务，整页是无样式状态。改为内联样式，内容按「三步自检 → 常见问题 → 加速范围 → 工作原理 → 安全隐私 → 还原卸载」重新组织，覆盖证书错误、git 报错、转圈超时、权限不足、与其他代理冲突等 10 类现象
- 修复问答页打开时停在页面底部的问题（控件高度为 0 时先导航，IE 按极小视口排版）
- 主窗口默认尺寸 640×480 → 700×560，容纳设置页内容
- 界面进程未处理异常写入 `logs/ui-error.log`，避免"双击没反应"时没有任何线索

实测（本机）：并发 10 路各域名全部 200/302 无超时；重启后 10 秒内 `github.com` 首请求 1.04s、热请求 0.10~0.17s。

### v2.4.5 (2026-11-01)

**文档与分发整理版**：核心代理逻辑与 v2.4.4 完全一致，无功能代码改动。

- README 新增「仓库与下载」章节，同时给出 Gitee 与 GitHub 的仓库地址、发行版地址与 Issue 入口，两个仓库内容保持同步
- 「快速开始」补充发布包下载入口，并注明国内优先使用 Gitee 发行版
- 「构建与开发」补充两个仓库的 `git clone` 命令，一边访问不通时可换另一边拉取
- 说明托盘「检测更新」指向 Gitee 发行版页面，不受 GitHub 页面打不开影响
- 版本号同步至 2.4.5，便于在各平台发行版页面区分文档更新

### v2.4.4 (2026-11-01)

**修复**：GitHub 页面一直转圈最后超时、时好时坏。

- 根因：浏览器打开一个页面会并发几十个请求，而每个新连接都要**从头逐个试候选 IP**。候选池里混着好 IP 和坏 IP 时，落到坏 IP 上的那部分请求要白等一次超时，页面就整体卡住
- 修复：新增 **成功 IP 记忆**（`ReportSuccess`）。连接成功即把该 IP 提到该域名的候选首位，后续请求直接命中，不再重复试错
- 单 IP 连接超时 4 秒 → **2 秒**（可用入口建连通常在 1 秒内，2 秒足以判定不可用）
- 全部候选的连接总预算 7 秒 → **4 秒**，失败更快返回并触发刷新
- 测速探测超时 5 秒 → 2 秒，刷新整体更快
- 实测：连续 12 个不同页面请求均 0.36~1.56 秒；并发 20 路全部 200、平均 0.60 秒；「更新IP」后立即并发 10 路全部 200、平均 0.93 秒

### v2.4.3 (2026-11-01)

**调整**：托盘右键「检测更新」改为跳转 Gitee 发行版页面。

- 指向由 `https://github.com/yuan71058/FastGithub/releases` 改为 `https://gitee.com/yuan71058/fast-github/releases`
- 原因：GitHub 页面在国内网络下经常打不开，更新入口本身就是最容易失效的页面；Gitee 可直连
- 代码位置：`FastGithub.UI/MainWindow.xaml.cs` 的 `RELEASES_URI` 常量

### v2.4.2 (2026-11-01)

**修复**：点「更新IP」后反而打不开 GitHub（502，提示 `找不到任何可成功连接的IP`）。

- 根因一：在线 hosts 源经常只给 `github.com` **一个** IP，而 hosts 分支拿到后立即 `yield break`，**内置候选池被跳过**，候选池因此塌缩成单点。这一个入口一旦被阻断，全部请求必然失败
- 根因二：刷新用新结果**直接覆盖**旧候选。探测抖动时只选出 1 个可用 IP，候选池就从多个缩成 1 个，刷新反而比不刷新更差
- 根因三：`ReportFailure` 会把失败 IP 从候选列表**删除**，单点候选被删后列表变空，`ResolveAsync` 又从 hosts 源取回同一个坏 IP，每个请求重复白等 4 秒
- 修复：hosts 分支也合并内置候选池，hosts 源只给 1 个 IP 时仍有多个备选
- 修复：刷新改为**合并**新旧候选（新结果优先，上限 8 个），候选池只增不减
- 修复：全部候选共用一个 7 秒连接预算，候选变多也不会把失败耗时拖成十几秒
- 实测：连续两次刷新（45 秒 / 23.5 秒）后访问 `github.com` 均 200，热请求 0.14 秒；`api` / `codeload` / `raw` 子域全部正常

### v2.4.1 (2026-11-01)

**修复**：托盘「更新IP」提示「IP更新失败：已取消任务」。

- 根因是超时竞态：UI 端 60 秒放弃，后端 45 秒预算加上挂起 DNS 查询的收尾等待实际耗时 72 秒，UI 先取消；后端同时返回 500
- 刷新改为**软超时**：预算用完立即返回已完成结果，剩余域名在后台继续，不再被不响应取消的 DNS 查询拖长
- `/refresh-ip` 不再返回 500，改为返回 JSON（`timedOut: true`），UI 提示「IP更新部分完成（超时结束）」
- UI 端超时 60 秒 → 120 秒，并对取消单独给出提示文案
- 新增 **DNS 服务器级熔断**：同一公共 DNS 连续 3 次查询失败即停用 5 分钟。部分网络 53 端口能建连但查询被重置，原来只测 TCP 因此始终判定"可用"，导致每个域名都要在它身上白等一次超时
- 探测结果为空时**保留该域名原有 IP**，不再用空列表覆盖（此前后台刷新会把可用地址清空，刷新后反而更糟）
- 全部候选探测失败时退回候选集合交给实际请求验证，避免抖动网络下把整个域名判死
- 测速并发 8 → 12
- 实测：刷新从 72 秒 + HTTP 500 变为 45 秒 + HTTP 200，结果字段完整，加速访问正常

### v2.4.0 (2026-10-31)

**核心修复**：解决浏览器反复弹出 `{"error":"Request","message":"找不到任何可成功连接的IP ..."}`、GitHub 时快时慢的问题。

- IP 可用性判定由「TCP 连通」升级为「TCP + TLS 握手」两段探测：被干扰的 IP 往往能完成 TCP 甚至 TLS 握手但 HTTP 阶段无数据，原逻辑会把它当成"最快"持续选中，现在握手失败即判不可用
- 新增请求阶段失败熔断：`IDomainResolver.ReportFailure` 把上游连接失败的 IP 拉黑 90 秒，立即从候选列表剔除，不再"刷新后又选回同一个坏 IP"
- 单 IP 连接超时由 10 秒降至 4 秒，多个候选全部失败时的总耗时从 20 秒以上降到可接受范围
- 新增 GitHub 核心域名内置候选 IP 池（`github.com` / `api.github.com` / `gist.github.com` / `codeload.github.com`），hosts 源与 DNS 都给不出可用 IP 时兜底
- 新增 `tools/Update-FastGithubIp.ps1`：三段探测（TCP / TLS / HTTP 状态码）后把最优 IP 写入 `appsettings.github.json`，配置热加载、无需重启
- 实测：`github.com` 首页响应从 10.7 秒降至 0.17~0.6 秒，此前单日 22 次连接失败不再复现

### v2.3.2 (2026-10-06)

- 修复托盘「更新IP」无效：刷新时一并清空 DNS 解析缓存，不再命中旧结果
- 修复手动刷新会把在线 hosts 源未覆盖域名的 IP 清空的问题，未覆盖的域名回退 DNS 查询并保留历史 IP
- 在线 hosts 源改用 `https://raw.hellogithub.com/hosts.json`，支持 JSON 数组 `[["ip","domain"],...]` 解析（仍兼容原 hosts 文本格式）
- hosts 源提供的 IP 全部不可用时才回退 DNS，避免只依赖 hosts 源导致无 IP 可用
- 域名测速改为并发（最大并发 8），刷新耗时由数十秒降至约 15~22 秒
- `/refresh-ip` 不再绑定请求生命周期，UI 断开也不会中断刷新；返回域名与可用 IP 数量的真实结果
- 新增内部 `/ping` 接口，UI 自动探测实际监听的通信端口（不再硬编码 45678）
- 主窗口底部新增状态栏：右侧常驻显示版本号，左侧显示 IP 更新结果，避免托盘气泡被系统通知抑制后看不到反馈
- 修复日志页右键「复制」时剪贴板异常导致托盘进程崩溃、后端随父进程退出的问题，并增加全局异常兜底
- 备用 DNS 改为 `223.5.5.5 / 210.2.4.8 / 180.76.76.76 / 119.29.29.29 / 8.8.8.8`，逐个探测可用性并缓存，不可达的自动跳过

### v2.3.1 (2026-10-01)

- 托盘「更新IP」改为**仅从在线 hosts 源**获取 IP，不再发起 DNS 查询
- 在线 hosts 源覆盖的域名只使用 hosts 源 IP，不再混入 DNS 解析结果（hosts 未覆盖的域名仍走 DNS 回退）
- 手动刷新改为先拉取 hosts 源、再测速，新映射立即生效
- 重写 README，补充 WinDivert 驱动加载、CA 证书与系统代理等注意事项

### v2.3.0 (2026-09-18)

- 新增托盘右键「更新IP」，可手动刷新 GitHub 域名解析
- 无法连接任何 IP 时自动触发 IP 更新
- 新增内部 `/refresh-ip` 接口，用于清空缓存并重新解析测速

### v2.2.0 (2026-08-15)

- DNS 回退服务器改为国内公共 DNS（223.5.5.5 / 119.29.29.29 / 180.76.76.76）
- Windows 平台 UI 内部通信端口由 38457 调整为 45678
- 支持在线 hosts 源解析（`https://raw.hellogithub.com/hosts`，v2.3.2 起改为 `hosts.json`）

### v2.1.7 (2026-07-17)

- 修复主窗口隐藏时右键托盘打开设置窗口崩溃的问题
- 检查更新指向本项目 Releases 页面
- 单文件发布优化：后端 `PublishSingleFile`，UI 使用 Costura.Fody
- 编译前自动清空 bin / obj

### v2.1.6

- 新增开机自启（可选）
- 新增启动后最小化（可选）
- 系统托盘常驻，右键快捷操作
