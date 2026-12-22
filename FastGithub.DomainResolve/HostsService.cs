using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 在线hosts源刷新结果
    /// </summary>
    public sealed class HostsRefreshResult
    {
        /// <summary>
        /// 是否更新成功
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// hosts源包含的域名数量
        /// </summary>
        public int DomainCount { get; set; }

        /// <summary>
        /// 更新失败的原因
        /// </summary>
        public string? Error { get; set; }
    }

    /// <summary>
    /// 在线hosts源解析服务
    /// 定时从远程hosts地址拉取“域名->IP”映射，作为DNS解析之外的额外候选IP来源
    /// </summary>
    sealed class HostsService
    {
        /// <summary>
        /// 在线hosts源列表，按顺序尝试后合并
        /// 单一源一旦下线，候选池就只剩被污染的DNS结果，所以这里保留多个来源互为备份。
        /// 两个源都是非GitHub域名，拉取本项配置本身不受GitHub连通性影响。
        /// </summary>
        private static readonly string[] HOSTS_URLS =
        {
            "https://raw.hellogithub.com/hosts.json",
            "https://hosts.gitcdn.top/hosts.txt",
        };

        private readonly HttpClient httpClient;
        private readonly ILogger<HostsService> logger;

        /// <summary>
        /// 当前域名映射。刷新时整体替换引用，避免"先清空再填充"期间读到空映射。
        /// </summary>
        private volatile IReadOnlyDictionary<string, IReadOnlyList<IPAddress>> mapping = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 在线hosts源解析服务
        /// </summary>
        /// <param name="logger"></param>
        public HostsService(ILogger<HostsService> logger)
        {
            this.logger = logger;
            // 双源并行拉取，超时取最慢的源；宽松的超时会让一次刷新白等十几秒
            this.httpClient = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(6d)
            };
        }

        /// <summary>
        /// 刷新hosts映射，拉取全部远程hosts源并合并为“域名->IP”缓存
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<HostsRefreshResult> RefreshAsync(CancellationToken cancellationToken)
        {
            var merged = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase);
            var errors = new List<string>();
            var successCount = 0;

            // 并行拉取：串行时每个慢源都要额外等一轮超时，总耗时会叠加到几十秒
            var fetches = await Task.WhenAll(HOSTS_URLS.Select(url => this.FetchAsync(url, cancellationToken)));

            foreach (var fetch in fetches)
            {
                if (fetch.Content == null)
                {
                    errors.Add($"{fetch.Url}: {fetch.Error}");
                    this.logger.LogWarning($"在线hosts源{fetch.Url}更新失败：{fetch.Error}");
                    continue;
                }

                var map = Parse(fetch.Content);
                if (map.Count == 0)
                {
                    errors.Add($"{fetch.Url}: 未解析出域名");
                    continue;
                }

                successCount++;
                foreach (var item in map)
                {
                    if (merged.TryGetValue(item.Key, out var exists) == false)
                    {
                        merged[item.Key] = item.Value;
                    }
                    else
                    {
                        merged[item.Key] = exists.Concat(item.Value).Distinct().ToArray();
                    }
                }
            }

            // 全部源都失败时保留上一次的映射，不能因为源故障就把候选池清空
            if (successCount == 0)
            {
                this.logger.LogWarning($"在线hosts源全部更新失败：{string.Join("; ", errors)}");
                return new HostsRefreshResult
                {
                    Success = false,
                    DomainCount = this.mapping.Count,
                    Error = string.Join("; ", errors)
                };
            }

            this.mapping = merged;

            this.logger.LogInformation($"已更新在线hosts解析，{successCount}/{HOSTS_URLS.Length}个源、共{this.mapping.Count}个域名");
            return new HostsRefreshResult
            {
                Success = true,
                DomainCount = this.mapping.Count,
                Error = errors.Count == 0 ? null : string.Join("; ", errors)
            };
        }

        /// <summary>
        /// 拉取单个hosts源
        /// </summary>
        /// <param name="url"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<(string Url, string? Content, string? Error)> FetchAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                var content = await this.httpClient.GetStringAsync(url, cancellationToken);
                return (url, content, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (url, null, ex.Message);
            }
        }

        /// <summary>
        /// 允许用父域名条目覆盖子域名的通配父域名。
        /// 只有这些域名（如 github.io 覆盖 *.github.io）才做向上匹配；
        /// 不能对所有父域名向上匹配：hosts源里的 github.com 条目会被 uploads.github.com
        /// 等独立子服务误用，导致请求打到错误的站点并返回 301，上传发行版附件等操作必失败。
        /// </summary>
        private static readonly string[] WILDCARD_PARENT_HOSTS = { "github.io" };

        /// <summary>
        /// 获取指定域名在hosts源中的IP地址
        /// 支持通配符语义：子域名未直接命中时，仅当父域名属于 WILDCARD_PARENT_HOSTS 时向上匹配。
        /// </summary>
        /// <param name="host">域名</param>
        /// <param name="addresses">命中的IP列表</param>
        /// <returns></returns>
        public bool TryGetAddresses(string host, out IReadOnlyList<IPAddress> addresses)
        {
            if (this.mapping.TryGetValue(host, out addresses!) && addresses.Count > 0)
            {
                return true;
            }

            foreach (var parent in WILDCARD_PARENT_HOSTS)
            {
                if (host.Length > parent.Length + 1
                    && host.EndsWith("." + parent, StringComparison.OrdinalIgnoreCase)
                    && this.mapping.TryGetValue(parent, out addresses!)
                    && addresses.Count > 0)
                {
                    return true;
                }
            }

            addresses = Array.Empty<IPAddress>();
            return false;
        }

        /// <summary>
        /// 指定域名是否被hosts源覆盖
        /// </summary>
        /// <param name="host">域名</param>
        /// <returns></returns>
        public bool IsCovered(string host)
        {
            return this.TryGetAddresses(host, out _);
        }

        /// <summary>
        /// 解析hosts源内容，支持json数组与hosts文本两种格式
        /// </summary>
        /// <param name="content">hosts源内容</param>
        /// <returns>域名->IP映射</returns>
        private static Dictionary<string, IReadOnlyList<IPAddress>> Parse(string content)
        {
            var trimmed = content.TrimStart();
            return trimmed.StartsWith('[') || trimmed.StartsWith('{')
                ? ParseJson(content)
                : ParseText(content);
        }

        /// <summary>
        /// 解析json格式：[["ip","domain"],...]
        /// </summary>
        /// <param name="content"></param>
        /// <returns></returns>
        private static Dictionary<string, IReadOnlyList<IPAddress>> ParseJson(string content)
        {
            var map = new Dictionary<string, List<IPAddress>>();
            try
            {
                var items = JsonSerializer.Deserialize<string[][]>(content);
                if (items == null)
                {
                    return ToReadOnly(map);
                }

                foreach (var item in items)
                {
                    if (item == null || item.Length < 2)
                    {
                        continue;
                    }

                    if (IPAddress.TryParse(item[0], out var ip) == false)
                    {
                        continue;
                    }

                    var host = item[1].Trim().ToLowerInvariant();
                    if (host.Length == 0)
                    {
                        continue;
                    }

                    if (map.TryGetValue(host, out var list) == false)
                    {
                        list = new List<IPAddress>();
                        map[host] = list;
                    }

                    if (list.Contains(ip) == false)
                    {
                        list.Add(ip);
                    }
                }
            }
            catch (JsonException)
            {
            }
            return ToReadOnly(map);

            static Dictionary<string, IReadOnlyList<IPAddress>> ToReadOnly(Dictionary<string, List<IPAddress>> map)
            {
                return map.ToDictionary(item => item.Key, item => (IReadOnlyList<IPAddress>)item.Value);
            }
        }

        /// <summary>
        /// 解析hosts文本内容
        /// </summary>
        /// <param name="content"></param>
        /// <returns></returns>
        private static Dictionary<string, IReadOnlyList<IPAddress>> ParseText(string content)
        {
            var map = new Dictionary<string, List<IPAddress>>();
            foreach (var line in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                var parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || IPAddress.TryParse(parts[0], out var ip) == false)
                {
                    continue;
                }

                var host = parts[1].Trim().ToLowerInvariant();
                if (map.TryGetValue(host, out var list) == false)
                {
                    list = new List<IPAddress>();
                    map[host] = list;
                }
                list.Add(ip);
            }
            return map.ToDictionary(item => item.Key, item => (IReadOnlyList<IPAddress>)item.Value);
        }
    }
}