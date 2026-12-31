using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 域名解析器
    /// </summary>
    public interface IDomainResolver
    { 
        /// <summary>
        /// 解析所有ip
        /// </summary>
        /// <param name="endPoint">节点</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        IAsyncEnumerable<IPAddress> ResolveAsync(DnsEndPoint endPoint, CancellationToken cancellationToken = default);

        /// <summary>
        /// 对所有节点进行测速
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task TestSpeedAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 刷新所有域名的IP（清空所有缓存并重新解析测速）
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task<RefreshIpResult> RefreshAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 刷新所有域名的IP（优先使用在线hosts源，未覆盖的域名回退DNS查询）
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task<RefreshIpResult> RefreshHostsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// 上报请求阶段连接失败的IP，使其短期不再被优先选中
        /// </summary>
        /// <param name="address">失败的IP</param>
        void ReportFailure(IPAddress address);

        /// <summary>
        /// 刷新单个域名的候选IP（请求阶段连接失败后的定向快速恢复，带短冷却）
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="cancellationToken"></param>
        /// <returns>是否完成了一次恢复探测并更新了候选列表</returns>
        Task<bool> RefreshDomainAsync(DnsEndPoint endPoint, CancellationToken cancellationToken = default);

        /// <summary>
        /// 上报某个域名请求阶段连接/读超时的IP，只影响该域名的候选池
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="address">失败的IP</param>
        void ReportFailure(DnsEndPoint endPoint, IPAddress address);

        /// <summary>
        /// 上报请求阶段连接成功的IP，使其在后续同名域名的请求中优先被选中
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="address">成功的IP</param>
        void ReportSuccess(DnsEndPoint endPoint, IPAddress address);

        /// <summary>
        /// 上报某个域名入口IP的真实下载吞吐，后续请求按吞吐优先选择入口
        /// （握手时延只反映建连快慢，握手快但吞吐极低的入口会把静态资源拖到超时）
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="address">IP</param>
        /// <param name="bytes">读取到的字节数</param>
        /// <param name="elapsed">读取耗时</param>
        void ReportThroughput(DnsEndPoint endPoint, IPAddress address, long bytes, TimeSpan elapsed);

        /// <summary>
        /// 判断IP是否已被上报失败（短期拉黑）
        /// </summary>
        /// <param name="address">IP</param>
        /// <returns></returns>
        bool IsFailed(IPAddress address);
    }
}