using FastGithub.Configuration;
using Microsoft.AspNetCore.Http;
using System.Text;

namespace FastGithub.HttpServer
{
    /// <summary>
    /// PAC脚本生成
    /// </summary>
    public static class ProxyPac
    {
        /// <summary>
        /// 创建代理自动发现脚本
        /// 只有FastGithub配置覆盖的域名走代理，其它域名直连
        /// </summary>
        /// <param name="fastGithubConfig"></param>
        /// <param name="proxyHost">代理地址，如127.0.0.1:38457</param>
        /// <returns></returns>
        public static string Create(FastGithubConfig fastGithubConfig, HostString proxyHost)
        {
            var builder = new StringBuilder();
            builder.AppendLine("function FindProxyForURL(url, host){");
            builder.AppendLine($"    var fastgithub = 'PROXY {proxyHost}';");
            foreach (var domain in fastGithubConfig.GetDomainPatterns())
            {
                builder.AppendLine($"    if (shExpMatch(host, '{domain}')) return fastgithub;");
            }
            builder.AppendLine("    return 'DIRECT';");
            builder.AppendLine("}");
            return builder.ToString();
        }
    }
}