using System;
using System.Net.Sockets;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// GitHub域名族
    /// 不同域名族对应的边缘服务、候选IP池与探测判据不同，不能互相混用
    /// </summary>
    enum GithubHostFamily
    {
        /// <summary>网页/API等github.com主站边缘</summary>
        Web,
        /// <summary>raw/objects/avatars等用户内容CDN</summary>
        UserContent,
        /// <summary>githubassets静态资源CDN</summary>
        Assets,
        /// <summary>GitHub Pages</summary>
        Pages,
        /// <summary>发行版附件上传入口</summary>
        Uploads,
        /// <summary>其它域名，只做TLS探测</summary>
        Other,
    }

    /// <summary>
    /// GitHub域名族分类与地址策略
    /// </summary>
    static class HostFamilies
    {
        /// <summary>
        /// github.com主站需要做HTTP响应层校验的域名
        /// 其它*.github.com子域根路径可能合法返回404，只做TLS探测，避免误杀
        /// </summary>
        private static readonly string[] webProbeHosts =
        {
            "github.com",
            "www.github.com",
            "api.github.com",
            "gist.github.com",
            "codeload.github.com",
            "githubstatus.com",
        };

        /// <summary>
        /// 获取域名族
        /// </summary>
        /// <param name="host">域名</param>
        /// <returns></returns>
        public static GithubHostFamily Get(string host)
        {
            if (string.IsNullOrEmpty(host) == true)
            {
                return GithubHostFamily.Other;
            }

            if (string.Equals(host, "uploads.github.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                return GithubHostFamily.Uploads;
            }

            if (IsDomainOrSubdomain(host, "githubusercontent.com") == true)
            {
                return GithubHostFamily.UserContent;
            }

            if (IsDomainOrSubdomain(host, "githubassets.com") == true)
            {
                return GithubHostFamily.Assets;
            }

            if (IsDomainOrSubdomain(host, "github.io") == true)
            {
                return GithubHostFamily.Pages;
            }

            if (IsDomainOrSubdomain(host, "github.com") == true)
            {
                return GithubHostFamily.Web;
            }

            if (string.Equals(host, "githubstatus.com", StringComparison.OrdinalIgnoreCase) == true ||
                string.Equals(host, "github.blog", StringComparison.OrdinalIgnoreCase) == true ||
                string.Equals(host, "github.community", StringComparison.OrdinalIgnoreCase) == true ||
                string.Equals(host, "github.dev", StringComparison.OrdinalIgnoreCase) == true ||
                string.Equals(host, "vscode.dev", StringComparison.OrdinalIgnoreCase) == true)
            {
                return GithubHostFamily.Web;
            }

            return GithubHostFamily.Other;
        }

        /// <summary>
        /// 是否需要在探测阶段校验HTTP响应状态码
        /// </summary>
        /// <param name="host">域名</param>
        /// <returns></returns>
        public static bool NeedHttpProbe(string host)
        {
            var family = Get(host);
            if (family == GithubHostFamily.Uploads)
            {
                return true;
            }

            if (family == GithubHostFamily.Web)
            {
                foreach (var item in webProbeHosts)
                {
                    if (string.Equals(host, item, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 该域名族是否允许IPv6候选
        /// raw等用户内容与Pages的IPv6入口可用，主站与上传入口只走IPv4
        /// </summary>
        /// <param name="family">域名族</param>
        /// <returns></returns>
        public static bool AllowsIpv6(GithubHostFamily family)
        {
            return family == GithubHostFamily.UserContent || family == GithubHostFamily.Pages;
        }

        /// <summary>
        /// 该域名是否允许IPv6候选
        /// </summary>
        /// <param name="host">域名</param>
        /// <returns></returns>
        public static bool AllowsIpv6(string host)
        {
            return AllowsIpv6(Get(host));
        }

        /// <summary>
        /// 是否为域名本身或子域名
        /// </summary>
        /// <param name="host">域名</param>
        /// <param name="domain">父域名</param>
        /// <returns></returns>
        private static bool IsDomainOrSubdomain(string host, string domain)
        {
            if (string.Equals(host, domain, StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }

            return host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// IPv6路由闸门：没有默认IPv6路由时提前剔除IPv6候选，避免探测白等超时
    /// </summary>
    static class Ipv6Support
    {
        private static readonly object locker = new();
        private static bool? available;
        private static DateTime expireAt;

        /// <summary>
        /// 本机是否具备IPv6出网路由
        /// </summary>
        /// <returns></returns>
        public static bool IsAvailable()
        {
            lock (locker)
            {
                if (available.HasValue == true && DateTime.UtcNow < expireAt)
                {
                    return available.Value;
                }

                available = Probe();
                expireAt = DateTime.UtcNow.AddMinutes(5d);
                return available.Value;
            }
        }

        /// <summary>
        /// 强制下次重新探测
        /// </summary>
        public static void Reset()
        {
            lock (locker)
            {
                available = null;
                expireAt = DateTime.MinValue;
            }
        }

        /// <summary>
        /// 检查默认IPv6路由
        /// UDP connect只查路由表，不发送数据包
        /// </summary>
        /// <returns></returns>
        private static bool Probe()
        {
            if (Socket.OSSupportsIPv6 == false)
            {
                return false;
            }

            try
            {
                using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(System.Net.IPAddress.Parse("2606:4700:4700::1111"), 53);
                var local = socket.LocalEndPoint as System.Net.IPEndPoint;
                return local != null && local.Address.Equals(System.Net.IPAddress.IPv6Any) == false;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}