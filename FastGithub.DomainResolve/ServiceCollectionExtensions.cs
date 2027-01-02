using FastGithub.DomainResolve;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FastGithub
{
    /// <summary>
    /// 服务注册扩展
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// 注册域名解析相关服务
        /// </summary>
        /// <param name="services"></param> 
        /// <returns></returns>
        public static IServiceCollection AddDomainResolve(this IServiceCollection services)
        {
            services.TryAddSingleton<DnsClient>();
            services.TryAddSingleton<DnscryptProxy>();
            services.TryAddSingleton<HostsService>();
            services.TryAddSingleton<GitHubMetaService>();
            services.TryAddSingleton<PersistenceService>();
            services.TryAddSingleton<IPAddressService>();
            services.TryAddSingleton<IDomainResolver, DomainResolver>();
            services.TryAddSingleton<IBrowserBypassDetector, BrowserBypassDetector>();
            services.AddHostedService<DomainResolveHostedService>();
            return services;
        }
    }
}
