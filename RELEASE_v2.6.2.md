# FastGithub v2.6.2 发布说明

发布日期：2026-12-16

本版本为 **Fastly 线路抖动兼容版**，集中修复「`github.com` 能打开但页面样式、脚本、头像、Release 附件加载不出来或 502」以及「更新IP 频繁超时」的问题。

## 更新内容

### 1. 出站连接更耐抖动

- 单 IP 连接超时（TCP + TLS 握手）由 1.5 秒调整为 4 秒，避免线路抖动时首次握手稍慢就被判死。
- 出站总预算由 4 秒调整为 14 秒，在预算内按候选**多轮重枚举重试**（每轮间隔 250ms），最多 4 个并发连接、错峰 250ms 发起，抖动时不再直接返回 502。

### 2. 补充 Fastly 候选 IP

- `*.githubusercontent.com`：追加 `185.199.108~111.133` 与通用 Fastly anycast `151.101.{1,65,129,193}.194`。
- `github.githubassets.com`：追加 `185.199.108~111.154` 与 anycast。
- `*.github.io`：追加 `185.199.108~111.153` 与 anycast。
- 单个边缘 IP 失效时自动切换到其它候选。

### 3. 探测与刷新策略

- 探测超时 2 秒 → 4 秒；请求阶段失败的 IP 拉黑时长 90 秒 → 30 秒，线路恢复后更快回到候选。
- 启动刷新预算 75 秒 → 95 秒；请求失败触发的自动整轮刷新增加 90 秒冷却，避免抖动期间反复整轮刷新。
- 全局探测并发上限 16（`SemaphoreSlim`），避免一次刷新打出上百个 TLS 握手把拥塞线路进一步打垮；缓存命中与失败黑名单走快速路径，不占名额。

### 4. 沿用 v2.6.1 的稳定性修复

- hosts 源单源超时 20 秒 → 6 秒，并与测速并行，最多等 2.5 秒。
- hosts 匹配支持通配符向上覆盖父域名（`github.io` 覆盖 `*.github.io`）。
- DNS 回退并行查询：先本地 dnscrypt-proxy（1.5 秒），无结果再并行问公共 DNS（2.5 秒）。
- DNS 解析、历史快照、候选合并统一只保留 IPv4。
- 刷新与后台测速互斥，手动刷新抢占自动刷新/后台测速，自动刷新不排队。

## 升级说明

- 直接覆盖运行目录下的 `fastgithub.exe`、`FastGithub.UI.exe` 与 `README.md`，重启 `FastGithub.UI.exe` 即可；配置与 `ipaddresses.json` 兼容，历史 IPv6 残留会自动剔除。
- 版本号：2.6.1 → **2.6.2**。

## 下载

- Gitee 发行版（推荐国内使用）：<https://gitee.com/yuan71058/fast-github/releases>
- GitHub Releases：<https://github.com/yuan71058/FastGithub/releases>

| 平台 | 文件 | 大小 |
|---|---|---|
| Windows x64（含 UI） | `fastgithub_win-x64.zip` | 17.36 MB |
| Linux x64 | `fastgithub_linux-x64.zip` | 16.73 MB |
| Linux arm64 | `fastgithub_linux-arm64.zip` | 16.00 MB |
| macOS x64 | `fastgithub_osx-x64.zip` | 16.75 MB |
| macOS arm64 | `fastgithub_osx-arm64.zip` | 16.12 MB |

## 已知问题

部分网络出口到 Fastly 网段（`151.101.x`、`185.199.x`）存在严重丢包或端口超时，此时连 `pypi.org`、`cdn.jsdelivr.net` 等非 GitHub 的 Fastly 站点同样无法访问。该情况属线路环境问题，程序已尽量重试与绕行，完全不通时需更换网络出口或稍后重试。