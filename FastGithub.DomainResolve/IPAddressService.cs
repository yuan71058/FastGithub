using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// IP服务
    /// 域名IP关系缓存10分钟
    /// IPEndPoint时延缓存5分钟
    /// IPEndPoint连接超时5秒
    /// </summary>
    sealed class IPAddressService
    {
        private record DomainAddress(string Domain, IPAddress Address);
        private readonly TimeSpan domainAddressExpiration = TimeSpan.FromMinutes(10d);
        private readonly IMemoryCache domainAddressCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));

        private record AddressElapsed(IPAddress Address, TimeSpan Elapsed);
        private readonly TimeSpan problemElapsedExpiration = TimeSpan.FromMinutes(1d);
        private readonly TimeSpan normalElapsedExpiration = TimeSpan.FromMinutes(5d);
        // TCP连接+TLS握手共用这段超时：线路抖动时TLS握手可能需要3~4秒，2秒会把慢但可用的IP判成不可用
        private readonly TimeSpan connectTimeout = TimeSpan.FromSeconds(4d);

        /// <summary>
        /// 请求阶段失败的IP，短期不再参与排序
        /// </summary>
        // 请求阶段失败的IP短期拉黑时长：线路抖动时可用IP也可能偶发超时，90秒会误伤太久
        private readonly TimeSpan failedExpiration = TimeSpan.FromSeconds(30d);

        private readonly IMemoryCache addressElapsedCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));
        private readonly IMemoryCache failedAddressCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));

        /// <summary>
        /// 全局探测并发上限：域名内候选IP是并行探测的，12个域名×8个候选会瞬时打出近百个TLS握手，
        /// 在线路抖动时这波探测本身就会把端口打拥塞，反而让整轮刷新全部超时
        /// </summary>
        private readonly SemaphoreSlim probeSemaphore = new SemaphoreSlim(16, 16);

        private readonly DnsClient dnsClient;

        /// <summary>
        /// IP服务
        /// </summary>
        /// <param name="dnsClient"></param>
        public IPAddressService(DnsClient dnsClient)
        {
            this.dnsClient = dnsClient;
        }

        /// <summary>
        /// 清空IP缓存，强制后续重新解析与测速
        /// </summary>
        public void ClearCache()
        {
            (this.domainAddressCache as MemoryCache)?.Compact(1.0);
            (this.addressElapsedCache as MemoryCache)?.Compact(1.0);
        }

        /// <summary>
        /// 上报请求阶段连接失败的IP
        /// 测速通过不代表后续请求一定可用，失败后短期降权，避免持续选中同一个坏IP
        /// </summary>
        /// <param name="address"></param>
        public void ReportFailure(IPAddress address)
        {
            this.failedAddressCache.Set(address, default(object), this.failedExpiration);
        }

        /// <summary>
        /// 判断IP是否已被上报失败（短期拉黑）
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        public bool IsFailed(IPAddress address)
        {
            return this.failedAddressCache.TryGetValue(address, out _);
        }

        /// <summary>
        /// 并行获取可连接的IP
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="oldAddresses"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<IPAddress[]> GetAddressesAsync(DnsEndPoint dnsEndPoint, IEnumerable<IPAddress> oldAddresses, CancellationToken cancellationToken)
        {
            // 优先使用在线hosts源提供的IP，避免DNS结果被污染
            var addresses = await this.GetAddressesCoreAsync(dnsEndPoint, oldAddresses, hostsOnly: true, cancellationToken);
            if (addresses.Length > 0)
            {
                return addresses;
            }

            // hosts源未提供可用IP时，才回退到DNS查询
            return await this.GetAddressesCoreAsync(dnsEndPoint, oldAddresses, hostsOnly: false, cancellationToken);
        }

        /// <summary>
        /// 并行获取可连接的IP
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="oldAddresses"></param>
        /// <param name="hostsOnly">是否只使用在线hosts源提供的IP</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<IPAddress[]> GetAddressesCoreAsync(DnsEndPoint dnsEndPoint, IEnumerable<IPAddress> oldAddresses, bool hostsOnly, CancellationToken cancellationToken)
        {
            var ipEndPoints = new HashSet<IPEndPoint>();

            // 历史未过期的IP节点（忽略历史持久化里可能残留的IPv6，本机网络不可达，探测只会白等超时）
            foreach (var address in oldAddresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var domainAddress = new DomainAddress(dnsEndPoint.Host, address);
                if (this.domainAddressCache.TryGetValue(domainAddress, out _))
                {
                    ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                }
            }

            // 新解析出的IP节点（在线hosts源优先，需要时补充DNS结果）
            await foreach (var address in this.dnsClient.ResolveAsync(dnsEndPoint, fastSort: false, cancellationToken, hostsOnly))
            {
                if (address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                var domainAddress = new DomainAddress(dnsEndPoint.Host, address);
                this.domainAddressCache.Set(domainAddress, default(object), this.domainAddressExpiration);
            }

            if (ipEndPoints.Count == 0)
            {
                return Array.Empty<IPAddress>();
            }

            var addressElapsedTasks = ipEndPoints.Select(item => this.GetAddressElapsedAsync(item, dnsEndPoint, cancellationToken));
            var addressElapseds = await Task.WhenAll(addressElapsedTasks);

            var usableAddresses = addressElapseds
                .Where(item => item.Elapsed < TimeSpan.MaxValue)
                .OrderBy(item => item.Elapsed)
                .Select(item => item.Address)
                .ToArray();

            // 全部探测失败时退回候选集合，而不是返回空：
            // 网络抖动会让探测在短时间内把所有IP都判为不可用，但实际请求可能仍然成功。
            // 退回后由实际请求去验证，失败的IP会被ReportFailure拉黑，不会长期占用候选。
            if (usableAddresses.Length == 0)
            {
                return ipEndPoints.Select(item => item.Address).ToArray();
            }

            return usableAddresses;
        }


        /// <summary>
        /// 获取IP节点的时延
        /// </summary> 
        /// <param name="endPoint">IP节点</param>
        /// <param name="dnsEndPoint">域名节点，用于TLS握手的SNI</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<AddressElapsed> GetAddressElapsedAsync(IPEndPoint endPoint, DnsEndPoint dnsEndPoint, CancellationToken cancellationToken)
        {
            // 请求阶段已上报失败的IP，短期内直接视为不可用
            if (this.failedAddressCache.TryGetValue(endPoint.Address, out _))
            {
                return new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
            }

            if (this.addressElapsedCache.TryGetValue<AddressElapsed>(endPoint, out var addressElapsed))
            {
                return addressElapsed;
            }

            await this.probeSemaphore.WaitAsync(cancellationToken);
            try
            {
                var stopWatch = Stopwatch.StartNew();
                try
                {
                    using var timeoutTokenSource = new CancellationTokenSource(this.connectTimeout);
                    using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutTokenSource.Token);
                    using var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(endPoint, linkedTokenSource.Token);

                    // TCP可连接不代表HTTPS可用：被干扰的IP常常能完成TCP握手，随后在TLS阶段被重置
                    if (await CanHandshakeAsync(socket, dnsEndPoint.Host, linkedTokenSource.Token) == false)
                    {
                        addressElapsed = new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
                        return this.addressElapsedCache.Set(endPoint, addressElapsed, this.problemElapsedExpiration);
                    }

                    addressElapsed = new AddressElapsed(endPoint.Address, stopWatch.Elapsed);
                    return this.addressElapsedCache.Set(endPoint, addressElapsed, this.normalElapsedExpiration);
                }
                catch (Exception ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    addressElapsed = new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
                    var expiration = IsLocalNetworkProblem(ex) ? this.problemElapsedExpiration : this.normalElapsedExpiration;
                    return this.addressElapsedCache.Set(endPoint, addressElapsed, expiration);
                }
                finally
                {
                    stopWatch.Stop();
                }
            }
            finally
            {
                this.probeSemaphore.Release();
            }
        }

        /// <summary>
        /// 探测TLS握手是否能完成
        /// </summary>
        /// <param name="socket">已建立连接的socket</param>
        /// <param name="host">SNI域名</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private static async Task<bool> CanHandshakeAsync(Socket socket, string host, CancellationToken cancellationToken)
        {
            using var stream = new NetworkStream(socket, ownsSocket: false);
            using var sslStream = new SslStream(stream, leaveInnerStreamOpen: true, ValidateCertificateChain);
            try
            {
                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    RemoteCertificateValidationCallback = ValidateCertificateChain
                }, cancellationToken);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 证书链校验：放行名称不匹配，但不接受链错误。
        /// 污染IP后面是中间人，它总能完成握手并返回一张任意证书；如果这里接受任意证书，
        /// 这类IP会因为"响应快"被排到候选头部，实际请求阶段却收不到数据，
        /// 表现为页面一直转圈、并发请求大面积超时。
        /// </summary>
        private static bool ValidateCertificateChain(
            object sender,
            System.Security.Cryptography.X509Certificates.X509Certificate? certificate,
            System.Security.Cryptography.X509Certificates.X509Chain? chain,
            System.Net.Security.SslPolicyErrors errors)
        {
            return (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0;
        }

        /// <summary>
        /// 是否为本机网络问题
        /// </summary>
        /// <param name="ex"></param>
        /// <returns></returns>
        private static bool IsLocalNetworkProblem(Exception ex)
        {
            if (ex is not SocketException socketException)
            {
                return false;
            }

            var code = socketException.SocketErrorCode;
            return code == SocketError.NetworkDown || code == SocketError.NetworkUnreachable;
        }
    }
}
