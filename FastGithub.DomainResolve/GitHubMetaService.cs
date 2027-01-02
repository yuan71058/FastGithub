using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// GitHub官方IP段同步服务
    /// 从 https://api.github.com/meta 拉取官方网段，解析成可探测的单播候选IP，供主站/API等白名单域名族使用。
    /// </summary>
    sealed class GitHubMetaService
    {
        private const string META_URL = "https://api.github.com/meta";
        private const string CACHE_FILE = "githubmeta.txt";
        private static readonly TimeSpan fetchTimeout = TimeSpan.FromSeconds(10d);

        /// <summary>
        /// api.github.com 的直连种子：官方 meta 响应在不同边缘上的行为不同，
        /// 20.205.243.168 可直接返回200，部分旧边缘会把 /meta 301到 github.com/meta
        /// </summary>
        private static readonly IPAddress[] metaApiSeeds =
        {
            IPAddress.Parse("20.205.243.168"),
            IPAddress.Parse("20.205.243.166"),
            IPAddress.Parse("20.27.177.113"),
            IPAddress.Parse("20.29.134.23"),
        };

        private static readonly IPAddress[] empty = Array.Empty<IPAddress>();
        private static readonly string[] emptyCidrs = Array.Empty<string>();
        private static readonly string[] fallbackCidrs =
        {
            "185.199.108.0/22",
            "140.82.112.0/20",
            "192.30.252.0/22",
            "20.205.243.0/24",
            "20.207.73.0/24",
            "20.200.245.0/24",
            "20.27.177.0/24",
            "20.29.134.0/24",
            "20.26.156.0/24",
            "20.233.83.0/24",
            "20.87.245.0/24",
            "20.6.7.0/24",
            "20.247.166.0/24",
            "57.155.223.0/24",
            "4.228.31.0/24",
            "4.237.22.0/24",
            "4.196.32.0/24",
            "4.195.217.0/24",
            "4.187.247.0/24",
            "20.250.119.0/24",
            "20.201.28.0/24",
        };
        private readonly ILogger<GitHubMetaService> logger;

        private volatile Snapshot snapshot = Snapshot.Empty;

        /// <summary>
        /// 官方IP段快照
        /// </summary>
        public sealed record Snapshot(DateTimeOffset UpdatedAt, IPAddress[] Web, IPAddress[] Api, IPAddress[] Git, IPAddress[] Pages, string[] Cidrs)
        {
            public static Snapshot Empty { get; } = new(DateTimeOffset.MinValue, empty, empty, empty, empty, emptyCidrs);
        }

        /// <summary>
        /// 是否已同步到有效数据
        /// </summary>
        public bool HasData => this.snapshot.Web.Length > 0 || this.snapshot.Api.Length > 0;

        /// <summary>
        /// 最近一次同步时间
        /// </summary>
        public DateTimeOffset UpdatedAt => this.snapshot.UpdatedAt;

        /// <summary>
        /// GitHub官方IP段同步服务
        /// </summary>
        /// <param name="logger"></param>
        public GitHubMetaService(ILogger<GitHubMetaService> logger)
        {
            this.logger = logger;
            this.snapshot = LoadCache() ?? Snapshot.Empty;
        }

        /// <summary>
        /// 获取指定域名族可用的官方候选IP
        /// </summary>
        /// <param name="host">域名</param>
        /// <returns></returns>
        public IPAddress[] GetAddresses(string host)
        {
            var family = HostFamilies.Get(host);
            var current = this.snapshot;
            if (family == GithubHostFamily.Web)
            {
                if (string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return current.Api.Concat(current.Web).Distinct().ToArray();
                }

                return current.Web;
            }

            if (family == GithubHostFamily.Pages)
            {
                return current.Pages;
            }

            // 上传入口、usercontent、assets 不使用主站官方段，保持候选池隔离
            return Array.Empty<IPAddress>();
        }

        /// <summary>
        /// 判断IPv4地址是否属于GitHub官方网段或Fastly静态资源网段
        /// 用于识别浏览器缓存了真实IP后绕过FastGithub直连的情况
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        public bool IsGitHubAddress(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            var value = ToUInt32(address);
            var current = this.snapshot;
            foreach (var cidr in current.Cidrs)
            {
                if (IsInCidr(value, cidr) == true)
                {
                    return true;
                }
            }

            foreach (var cidr in fallbackCidrs)
            {
                if (IsInCidr(value, cidr) == true)
                {
                    return true;
                }
            }

            return current.Web.Contains(address)
                || current.Api.Contains(address)
                || current.Git.Contains(address)
                || current.Pages.Contains(address);
        }

        /// <summary>
        /// 同步官方IP段
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns>是否成功更新</returns>
        public async Task<bool> RefreshAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var handler = CreateHandler();
                using var client = new HttpClient(handler) { Timeout = fetchTimeout };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("FastGithub-MetaSync/1.0");
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(fetchTimeout);
                using var response = await client.GetAsync(META_URL, timeoutSource.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode == false)
                {
                    this.logger.LogWarning($"同步GitHub官方IP段失败：HTTP {(int)response.StatusCode}");
                    return false;
                }

                var json = await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                var web = ParseAddresses(root, "web", 32);
                var api = ParseAddresses(root, "api", 16);
                var git = ParseAddresses(root, "git", 16);
                var pages = ParseAddresses(root, "pages", 16);
                var cidrs = ParseCidrs(root);
                if (web.Length == 0 && api.Length == 0)
                {
                    this.logger.LogWarning("GitHub官方IP段同步结果为空，保留已有候选");
                    return false;
                }

                var updated = new Snapshot(DateTimeOffset.Now, web, api, git, pages, cidrs);
                this.snapshot = updated;
                SaveCache(updated);
                this.logger.LogInformation($"GitHub官方IP段同步完成：web {web.Length}个、api {api.Length}个、git {git.Length}个、pages {pages.Length}个");
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == false)
            {
                this.logger.LogWarning("同步GitHub官方IP段超时，保留已有候选");
                return false;
            }
            catch (Exception ex)
            {
                this.logger.LogWarning($"同步GitHub官方IP段异常：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 创建通过内置API种子直连的HttpClientHandler，避免同步请求依赖被污染的系统DNS
        /// </summary>
        /// <returns></returns>
        private static SocketsHttpHandler CreateHandler()
        {
            return new SocketsHttpHandler
            {
                Proxy = null,
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var exceptions = new List<Exception>();
                    foreach (var address in metaApiSeeds)
                    {
                        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                        try
                        {
                            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            timeoutSource.CancelAfter(TimeSpan.FromSeconds(4d));
                            await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), timeoutSource.Token).ConfigureAwait(false);
                            var networkStream = new NetworkStream(socket, ownsSocket: true);
                            if (context.DnsEndPoint.Port == 443)
                            {
                                var sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false);
                                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                                {
                                    TargetHost = context.DnsEndPoint.Host,
                                    RemoteCertificateValidationCallback = static (_, _, _, errors) => errors == SslPolicyErrors.None,
                                }, timeoutSource.Token).ConfigureAwait(false);
                                return sslStream;
                            }

                            return networkStream;
                        }
                        catch (Exception ex)
                        {
                            socket.Dispose();
                            exceptions.Add(ex);
                        }
                    }

                    throw new AggregateException("无法连接api.github.com官方IP段入口", exceptions);
                }
            };
        }

        /// <summary>
        /// 解析meta中的网段数组，只取可直接探测的单播地址
        /// 官方数组里大量是/32，少数/24~/30展开前几个主机位；更大的网段不猜首地址，避免引入不可用IP
        /// </summary>
        /// <param name="root"></param>
        /// <param name="property"></param>
        /// <param name="max"></param>
        /// <returns></returns>
        private static IPAddress[] ParseAddresses(JsonElement root, string property, int max)
        {
            if (root.TryGetProperty(property, out var array) == false || array.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<IPAddress>();
            }

            var result = new List<IPAddress>();
            var exists = new HashSet<IPAddress>();
            foreach (var item in array.EnumerateArray())
            {
                if (result.Count >= max)
                {
                    break;
                }

                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var cidr = item.GetString();
                if (string.IsNullOrWhiteSpace(cidr) == true)
                {
                    continue;
                }

                foreach (var address in ExpandCidr(cidr!.Trim(), 4))
                {
                    if (result.Count >= max)
                    {
                        break;
                    }

                    if (IsUsable(address) && exists.Add(address))
                    {
                        result.Add(address);
                    }
                }
            }

            return result.ToArray();
        }

        /// <summary>
        /// 解析meta中 web/api/git/pages 的IPv4 CIDR网段，用于判断浏览器连接的目标是否属于GitHub
        /// 不取 actions/codespaces/copilot 等字段，它们包含微软Azure大网段会误报
        /// </summary>
        /// <param name="root"></param>
        /// <returns></returns>
        private static string[] ParseCidrs(JsonElement root)
        {
            var result = new List<string>();
            var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var propertyName in new[] { "web", "api", "git", "pages" })
            {
                if (root.TryGetProperty(propertyName, out var property) == false || property.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in property.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var text = item.GetString()?.Trim();
                    if (string.IsNullOrEmpty(text) == false && TryParseCidr(text!, out _, out _) == true && exists.Add(text!) == true)
                    {
                        result.Add(text!);
                    }
                }
            }

            return result.ToArray();
        }

        /// <summary>
        /// IPv4地址转无符号整数
        /// </summary>
        private static uint ToUInt32(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
        }

        /// <summary>
        /// 解析IPv4 CIDR
        /// </summary>
        private static bool TryParseCidr(string text, out uint network, out int prefix)
        {
            network = 0;
            prefix = 32;
            var slash = text.IndexOf('/');
            var addressText = slash >= 0 ? text[..slash] : text;
            if (IPAddress.TryParse(addressText, out var address) == false || address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            if (slash >= 0 && (int.TryParse(text[(slash + 1)..], out prefix) == false || prefix < 0 || prefix > 32))
            {
                return false;
            }

            var mask = prefix == 0 ? 0u : 0xFFFFFFFFu << (32 - prefix);
            network = ToUInt32(address) & mask;
            return true;
        }

        /// <summary>
        /// 地址是否在CIDR内
        /// </summary>
        private static bool IsInCidr(uint value, string cidr)
        {
            if (TryParseCidr(cidr, out var network, out var prefix) == false)
            {
                return false;
            }

            var mask = prefix == 0 ? 0u : 0xFFFFFFFFu << (32 - prefix);
            return (value & mask) == network;
        }

        /// <summary>
        /// 把IPv4网段展开为少量候选地址
        /// </summary>
        /// <param name="cidr"></param>
        /// <param name="maxPerCidr"></param>
        /// <returns></returns>
        private static IEnumerable<IPAddress> ExpandCidr(string cidr, int maxPerCidr)
        {
            var index = cidr.IndexOf('/');
            var addressText = index >= 0 ? cidr[..index] : cidr;
            var prefix = 32;
            if (index >= 0)
            {
                if (int.TryParse(cidr[(index + 1)..], out var parsed) == false)
                {
                    yield break;
                }
                prefix = parsed;
            }

            if (IPAddress.TryParse(addressText, out var address) == false)
            {
                yield break;
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                if (prefix == 32)
                {
                    yield return address;
                    yield break;
                }

                if (prefix < 24 || prefix > 30)
                {
                    yield break;
                }

                var bytes = address.GetAddressBytes();
                var hostBits = 32 - prefix;
                var network = (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
                var mask = hostBits == 32 ? 0u : 0xFFFFFFFFu << hostBits;
                var first = (network & mask) + 1;
                var count = Math.Min(maxPerCidr, (1 << hostBits) - 2);
                for (var i = 0; i < count; i++)
                {
                    var value = first + (uint)i;
                    yield return new IPAddress(new[]
                    {
                        (byte)(value >> 24),
                        (byte)(value >> 16),
                        (byte)(value >> 8),
                        (byte)value,
                    });
                }
            }
        }

        /// <summary>
        /// 过滤不可路由地址
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        private static bool IsUsable(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            var bytes = address.GetAddressBytes();
            if (bytes[0] == 0 || bytes[0] == 10 || bytes[0] == 127 || bytes[0] >= 224)
            {
                return false;
            }

            if (bytes[0] == 169 && bytes[1] == 254)
            {
                return false;
            }

            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
            {
                return false;
            }

            if (bytes[0] == 192 && bytes[1] == 168)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// 读取本地缓存
        /// </summary>
        /// <returns></returns>
        private static Snapshot? LoadCache()
        {
            try
            {
                if (File.Exists(CACHE_FILE) == false)
                {
                    return null;
                }

                DateTimeOffset updatedAt = DateTimeOffset.MinValue;
                IPAddress[] web = empty;
                IPAddress[] api = empty;
                IPAddress[] git = empty;
                IPAddress[] pages = empty;
                string[] cidrs = emptyCidrs;
                foreach (var line in File.ReadAllLines(CACHE_FILE))
                {
                    var index = line.IndexOf('=');
                    if (index <= 0)
                    {
                        continue;
                    }

                    var key = line[..index].Trim();
                    var value = line[(index + 1)..].Trim();
                    if (key == "updated" && DateTimeOffset.TryParse(value, out var parsed) == true)
                    {
                        updatedAt = parsed;
                    }
                    else if (key == "web")
                    {
                        web = ParseAddressLine(value);
                    }
                    else if (key == "api")
                    {
                        api = ParseAddressLine(value);
                    }
                    else if (key == "git")
                    {
                        git = ParseAddressLine(value);
                    }
                    else if (key == "pages")
                    {
                        pages = ParseAddressLine(value);
                    }
                    else if (key == "cidrs")
                    {
                        cidrs = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    }
                }

                return new Snapshot(updatedAt, web, api, git, pages, cidrs);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 保存本地缓存
        /// </summary>
        /// <param name="value"></param>
        private static void SaveCache(Snapshot value)
        {
            try
            {
                var builder = new StringBuilder();
                builder.AppendLine($"updated={value.UpdatedAt:O}");
                builder.AppendLine($"web={string.Join(',', value.Web.Select(item => item.ToString()))}");
                builder.AppendLine($"api={string.Join(',', value.Api.Select(item => item.ToString()))}");
                builder.AppendLine($"git={string.Join(',', value.Git.Select(item => item.ToString()))}");
                builder.AppendLine($"pages={string.Join(',', value.Pages.Select(item => item.ToString()))}");
                builder.AppendLine($"cidrs={string.Join(',', value.Cidrs)}");
                File.WriteAllText(CACHE_FILE, builder.ToString());
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 解析逗号分隔的地址行
        /// </summary>
        /// <param name="value"></param>
        /// <returns></returns>
        private static IPAddress[] ParseAddressLine(string value)
        {
            if (string.IsNullOrEmpty(value) == true)
            {
                return empty;
            }

            var list = new List<IPAddress>();
            foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (IPAddress.TryParse(item.Trim(), out var address) == true)
                {
                    list.Add(address);
                }
            }
            return list.ToArray();
        }
    }
}