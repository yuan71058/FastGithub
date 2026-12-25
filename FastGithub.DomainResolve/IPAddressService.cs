using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// IP服务
    /// 域名IP关系缓存10分钟
    /// IPEndPoint时延缓存5分钟（按域名隔离，同一IP在不同域名族的探测结果不共用）
    /// IPEndPoint连接超时4秒，TLS握手后按域名族做HTTP响应层校验
    /// </summary>
    sealed class IPAddressService
    {
        private record DomainAddress(string Domain, IPAddress Address);
        private record AddressProbeKey(string Host, IPAddress Address);
        private record FailedAddressKey(string Host, IPAddress Address);
        private record BadEdgeKey(string Host, IPAddress Address);

        private readonly TimeSpan domainAddressExpiration = TimeSpan.FromMinutes(10d);
        private readonly IMemoryCache domainAddressCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));

        private record AddressElapsed(IPAddress Address, TimeSpan Elapsed);
        private readonly TimeSpan problemElapsedExpiration = TimeSpan.FromMinutes(1d);
        private readonly TimeSpan normalElapsedExpiration = TimeSpan.FromMinutes(5d);

        // TCP连接+TLS握手共用这段超时：线路抖动时TLS握手可能需要3~4秒，2秒会把慢但可用的IP判成不可用
        private readonly TimeSpan connectTimeout = TimeSpan.FromSeconds(4d);

        /// <summary>
        /// HTTP响应层校验的超时。超时只把候选降级为TLS可用，不拉黑，避免线路抖动误杀慢IP
        /// </summary>
        private static readonly TimeSpan httpProbeTimeout = TimeSpan.FromMilliseconds(2500d);

        /// <summary>
        /// 请求阶段失败的IP短期不再参与排序
        /// </summary>
        private readonly TimeSpan failedExpiration = TimeSpan.FromSeconds(30d);

        /// <summary>
        /// 假边缘IP拉黑时长：状态码证明走到了错误站点时，15分钟内不再作为该域名候选
        /// </summary>
        private readonly TimeSpan badEdgeExpiration = TimeSpan.FromMinutes(15d);

        private readonly IMemoryCache addressElapsedCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));
        private readonly IMemoryCache failedAddressCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));
        private readonly IMemoryCache failedAnyHostCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));
        private readonly IMemoryCache badEdgeCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));

        /// <summary>
        /// 每个域名单轮最多探测的候选数；超过时按网段分散取样，避免集中在同一个/24段
        /// </summary>
        private const int MAX_PROBE_CANDIDATES = 16;

        /// <summary>
        /// 全局探测并发上限：域名内候选IP是并行探测的，12个域名×8个候选会瞬时打出近百个TLS握手，
        /// 在线路抖动时这波探测本身就会把端口打拥塞，反而让整轮刷新全部超时
        /// </summary>
        private readonly SemaphoreSlim probeSemaphore = new SemaphoreSlim(16, 16);

        /// <summary>
        /// 单域名定向恢复探测的独立并发槽：恢复探测不能被后台整轮测速占满并发槽而饿死：
        /// 用户请求正在失败时，需要它几秒内给出结果
        /// </summary>
        private readonly SemaphoreSlim recoverProbeSemaphore = new SemaphoreSlim(12, 12);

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
        /// 假边缘拉黑与请求失败拉黑有自己的短时效，不随刷新清空
        /// </summary>
        public void ClearCache()
        {
            (this.domainAddressCache as MemoryCache)?.Compact(1.0);
            (this.addressElapsedCache as MemoryCache)?.Compact(1.0);
        }

        /// <summary>
        /// 上报请求阶段连接失败的IP（全局）
        /// </summary>
        /// <param name="address"></param>
        public void ReportFailure(IPAddress address)
        {
            this.failedAnyHostCache.Set(address, default(object), this.failedExpiration);
        }

        /// <summary>
        /// 上报某个域名请求阶段连接失败的IP，只影响该域名的候选池
        /// </summary>
        /// <param name="host">域名</param>
        /// <param name="address"></param>
        public void ReportFailure(string host, IPAddress address)
        {
            this.failedAddressCache.Set(new FailedAddressKey(host, address), default(object), this.failedExpiration);

            // 请求阶段已真实确认该IP连不上，作废它历史成功探测的时延记录：
            // 否则后台周期测速（每60秒一次）会凭5分钟内的旧成功记录把它重新排回候选首位，
            // 刚定向恢复好的候选顺序又被覆盖，请求继续踩在坏IP上
            this.addressElapsedCache.Remove(new AddressProbeKey(host, address));
        }

        /// <summary>
        /// 清除某个域名下指定IP的请求失败标记（恢复探测已验证可用后调用，让IP可以重新参与候选）
        /// </summary>
        /// <param name="host">域名</param>
        /// <param name="addresses">恢复探测验证可用的IP</param>
        public void ClearFailures(string host, IEnumerable<IPAddress> addresses)
        {
            foreach (var address in addresses)
            {
                this.failedAddressCache.Remove(new FailedAddressKey(host, address));
            }
        }

        /// <summary>
        /// 判断IP是否已被上报失败（全局）
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        public bool IsFailed(IPAddress address)
        {
            return this.failedAnyHostCache.TryGetValue(address, out _);
        }

        /// <summary>
        /// 判断IP是否已被该域名上报失败
        /// </summary>
        /// <param name="host"></param>
        /// <param name="address"></param>
        /// <returns></returns>
        public bool IsFailed(string host, IPAddress address)
        {
            return this.failedAddressCache.TryGetValue(new FailedAddressKey(host, address), out _) ||
                this.failedAnyHostCache.TryGetValue(address, out _);
        }

        /// <summary>
        /// 标记假边缘IP：探测阶段HTTP状态码证明走到了错误站点
        /// </summary>
        /// <param name="host"></param>
        /// <param name="address"></param>
        public void ReportBadEdge(string host, IPAddress address)
        {
            this.badEdgeCache.Set(new BadEdgeKey(host, address), default(object), this.badEdgeExpiration);
        }

        /// <summary>
        /// 判断IP是否已被该域名拉黑为假边缘
        /// </summary>
        /// <param name="host"></param>
        /// <param name="address"></param>
        /// <returns></returns>
        public bool IsBadEdge(string host, IPAddress address)
        {
            return this.badEdgeCache.TryGetValue(new BadEdgeKey(host, address), out _);
        }

        /// <summary>
        /// 并行获取可连接的IP
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="oldAddresses"></param>
        /// <param name="cancellationToken"></param>
        /// <param name="recover">是否为请求失败后的定向恢复探测：忽略短期失败标记并强制重新探测被缓存为不可用的候选</param>
        /// <returns></returns>
        public async Task<IPAddress[]> GetAddressesAsync(DnsEndPoint dnsEndPoint, IEnumerable<IPAddress> oldAddresses, CancellationToken cancellationToken, bool recover = false)
        {
            // 优先使用在线hosts源提供的IP，避免DNS结果被污染
            var addresses = await this.GetAddressesCoreAsync(dnsEndPoint, oldAddresses, hostsOnly: true, cancellationToken, recover);
            if (addresses.Length > 0)
            {
                return addresses;
            }

            // hosts源未提供可用IP时，才回退到DNS查询
            return await this.GetAddressesCoreAsync(dnsEndPoint, oldAddresses, hostsOnly: false, cancellationToken, recover);
        }

        /// <summary>
        /// 并行获取可连接的IP
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="oldAddresses"></param>
        /// <param name="hostsOnly">是否只使用在线hosts源提供的IP</param>
        /// <param name="recover">是否为请求失败后的定向恢复探测</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<IPAddress[]> GetAddressesCoreAsync(DnsEndPoint dnsEndPoint, IEnumerable<IPAddress> oldAddresses, bool hostsOnly, CancellationToken cancellationToken, bool recover)
        {
            var host = dnsEndPoint.Host;
            var ipEndPoints = new HashSet<IPEndPoint>();

            // 历史未过期的IP节点。恢复探测时旧的候选快照本身就是待验证对象，不再要求域名缓存仍在有效期内
            foreach (var address in oldAddresses)
            {
                if (IsAddressAllowed(host, address) == false)
                {
                    continue;
                }

                var domainAddress = new DomainAddress(host, address);
                if (recover == true || this.domainAddressCache.TryGetValue(domainAddress, out _))
                {
                    ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                }
            }

            // 新解析出的IP节点（在线hosts源优先，需要时补充DNS结果与官方meta候选）
            await foreach (var address in this.dnsClient.ResolveAsync(dnsEndPoint, fastSort: false, cancellationToken, hostsOnly))
            {
                if (IsAddressAllowed(host, address) == false)
                {
                    continue;
                }

                ipEndPoints.Add(new IPEndPoint(address, dnsEndPoint.Port));
                var domainAddress = new DomainAddress(host, address);
                this.domainAddressCache.Set(domainAddress, default(object), this.domainAddressExpiration);
            }

            if (ipEndPoints.Count == 0)
            {
                return Array.Empty<IPAddress>();
            }

            // 假边缘与请求失败候选不进入本轮探测；
            // 恢复探测忽略短期失败标记，由本轮真实探测结果决定去留
            var candidates = ipEndPoints
                .Where(item => this.IsBadEdge(host, item.Address) == false &&
                    (recover == true || this.IsFailed(host, item.Address) == false))
                .ToArray();

            // 所有候选都被请求阶段标记失败时，不能直接返回空：
            // 失败标记只有30秒，等待期间请求只能空转失败；这里放开标记交给探测和实际请求重新验证
            if (candidates.Length == 0 && recover == false)
            {
                candidates = ipEndPoints
                    .Where(item => this.IsBadEdge(host, item.Address) == false)
                    .ToArray();
            }

            if (candidates.Length == 0)
            {
                return Array.Empty<IPAddress>();
            }

            var probeEndPoints = PickSpread(candidates, MAX_PROBE_CANDIDATES);
            var addressElapsedTasks = probeEndPoints.Select(item => this.GetAddressElapsedAsync(item, dnsEndPoint, cancellationToken, recover));
            var addressElapseds = await Task.WhenAll(addressElapsedTasks);

            var usableAddresses = addressElapseds
                .Where(item => item.Elapsed < TimeSpan.MaxValue)
                .OrderBy(item => item.Elapsed)
                .Select(item => item.Address)
                .ToArray();

            // 全部探测失败时退回未被拉黑的候选集合，而不是返回空：
            // 网络抖动会让探测在短时间内把所有IP都判为不可用，但实际请求可能仍然成功。
            // 退回后由实际请求去验证，失败的IP会被ReportFailure拉黑，不会长期占用候选。
            // 恢复探测全部失败说明网络仍不可用，此时返回空，避免把失败候选误标为已验证而清掉失败标记。
            if (usableAddresses.Length == 0)
            {
                return recover == true
                    ? Array.Empty<IPAddress>()
                    : candidates.Select(item => item.Address).ToArray();
            }

            return usableAddresses;
        }

        /// <summary>
        /// 该域名族下的地址是否允许进入候选池
        /// IPv6只允许raw/pages族且主机具备IPv6路由时使用
        /// </summary>
        /// <param name="host"></param>
        /// <param name="address"></param>
        /// <returns></returns>
        private static bool IsAddressAllowed(string host, IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return true;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return HostFamilies.AllowsIpv6(host) && Ipv6Support.IsAvailable();
            }

            return false;
        }

        /// <summary>
        /// 候选超过上限时按网段分散取样：每个网段轮流取一个，避免探测集中在同一个/24段
        /// </summary>
        /// <param name="candidates">按优先级排列的候选</param>
        /// <param name="maxCount">最大取样数</param>
        /// <returns></returns>
        private static IPEndPoint[] PickSpread(IPEndPoint[] candidates, int maxCount)
        {
            if (candidates.Length <= maxCount)
            {
                return candidates;
            }

            var groups = new Dictionary<string, List<IPEndPoint>>(StringComparer.Ordinal);
            var groupOrder = new List<string>();
            foreach (var item in candidates)
            {
                var subnet = GetSubnetKey(item.Address);
                if (groups.TryGetValue(subnet, out var list) == false)
                {
                    list = new List<IPEndPoint>();
                    groups.Add(subnet, list);
                    groupOrder.Add(subnet);
                }
                list.Add(item);
            }

            var result = new List<IPEndPoint>(maxCount);
            var index = 0;
            while (result.Count < maxCount)
            {
                var added = false;
                foreach (var subnet in groupOrder)
                {
                    var list = groups[subnet];
                    if (index < list.Count && result.Count < maxCount)
                    {
                        result.Add(list[index]);
                        added = true;
                    }
                }

                if (added == false)
                {
                    break;
                }
                index += 1;
            }

            return result.ToArray();
        }

        /// <summary>
        /// 获取地址所在网段键：IPv4按/24，IPv6按/48
        /// </summary>
        /// <param name="address"></param>
        /// <returns></returns>
        private static string GetSubnetKey(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return $"{bytes[0]}.{bytes[1]}.{bytes[2]}";
            }

            return $"{bytes[0]:x2}{bytes[1]:x2}:{bytes[2]:x2}{bytes[3]:x2}:{bytes[4]:x2}{bytes[5]:x2}";
        }

        /// <summary>
        /// 获取IP节点的时延
        /// </summary> 
        /// <param name="endPoint">IP节点</param>
        /// <param name="dnsEndPoint">域名节点，用于TLS握手的SNI</param>
        /// <param name="cancellationToken"></param>
        /// <param name="recover">是否为恢复探测：忽略失败标记与已缓存的不可用结果，强制重新验证</param>
        /// <returns></returns>
        private async Task<AddressElapsed> GetAddressElapsedAsync(IPEndPoint endPoint, DnsEndPoint dnsEndPoint, CancellationToken cancellationToken, bool recover = false)
        {
            var host = dnsEndPoint.Host;

            // 请求阶段失败或已判定假边缘的IP，短期内直接视为不可用；
            // 恢复探测忽略失败标记，避免失败标记未过期时永远验证不到已恢复的IP
            if (this.IsBadEdge(host, endPoint.Address) || (recover == false && this.IsFailed(host, endPoint.Address)))
            {
                return new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
            }

            var cacheKey = new AddressProbeKey(host, endPoint.Address);
            if (this.addressElapsedCache.TryGetValue<AddressElapsed>(cacheKey, out var addressElapsed))
            {
                // 恢复探测不信任缓存的不可用结果，强制重新握手验证
                if (recover == false || addressElapsed.Elapsed < TimeSpan.MaxValue)
                {
                    return addressElapsed;
                }
            }

            var probeSemaphore = recover == true ? this.recoverProbeSemaphore : this.probeSemaphore;
            await probeSemaphore.WaitAsync(cancellationToken);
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
                    using var sslStream = await HandshakeAsync(socket, host, linkedTokenSource.Token);
                    if (sslStream == null)
                    {
                        addressElapsed = new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
                        return this.addressElapsedCache.Set(cacheKey, addressElapsed, this.problemElapsedExpiration);
                    }

                    // 时延只算TCP+TLS握手，HTTP校验的耗时不计入排序时延
                    var elapsed = stopWatch.Elapsed;

                    if (HostFamilies.NeedHttpProbe(host) == true)
                    {
                        var probeResult = await ProbeHttpAsync(sslStream, host, cancellationToken);
                        if (probeResult == HttpProbeResult.BadEdge)
                        {
                            this.ReportBadEdge(host, endPoint.Address);
                            addressElapsed = new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
                            return this.addressElapsedCache.Set(cacheKey, addressElapsed, this.problemElapsedExpiration);
                        }
                    }

                    addressElapsed = new AddressElapsed(endPoint.Address, elapsed);
                    return this.addressElapsedCache.Set(cacheKey, addressElapsed, this.normalElapsedExpiration);
                }
                catch (Exception ex)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    addressElapsed = new AddressElapsed(endPoint.Address, TimeSpan.MaxValue);
                    var expiration = IsLocalNetworkProblem(ex) ? this.problemElapsedExpiration : this.normalElapsedExpiration;
                    return this.addressElapsedCache.Set(cacheKey, addressElapsed, expiration);
                }
                finally
                {
                    stopWatch.Stop();
                }
            }
            finally
            {
                probeSemaphore.Release();
            }
        }

        /// <summary>
        /// 探测TLS握手是否能完成
        /// </summary>
        /// <param name="socket">已建立连接的socket</param>
        /// <param name="host">SNI域名</param>
        /// <param name="cancellationToken"></param>
        /// <returns>握手成功返回可继续做HTTP校验的SslStream，否则返回null</returns>
        private static async Task<SslStream?> HandshakeAsync(Socket socket, string host, CancellationToken cancellationToken)
        {
            var stream = new NetworkStream(socket, ownsSocket: false);
            var sslStream = new SslStream(stream, leaveInnerStreamOpen: true, ValidateCertificateChain);
            try
            {
                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    RemoteCertificateValidationCallback = ValidateCertificateChain
                }, cancellationToken);
                return sslStream;
            }
            catch (Exception)
            {
                sslStream.Dispose();
                return null;
            }
        }

        private enum HttpProbeResult
        {
            /// <summary>响应码符合域名族判据</summary>
            Ok,
            /// <summary>明确走到了错误站点（假边缘）</summary>
            BadEdge,
            /// <summary>超时/断开等无法下结论，保留TLS可用</summary>
            Inconclusive,
        }

        /// <summary>
        /// HTTP响应层校验：按域名族使用独立状态码判据
        /// github网页族：GET /，2xx/3xx/429为正常，其余4xx/5xx判假边缘；
        /// uploads：POST /，301表示走错站点，2xx/3xx/4xx(非301)正常；
        /// raw/pages等族不在此调用，只保留TLS校验。
        /// </summary>
        /// <param name="sslStream"></param>
        /// <param name="host"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private const string codeloadProbePath = "/octocat/Hello-World/zip/refs/heads/master";

        private static async Task<HttpProbeResult> ProbeHttpAsync(SslStream sslStream, string host, CancellationToken cancellationToken)
        {
            var family = HostFamilies.Get(host);
            var isApi = string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase);
            var isCodeload = string.Equals(host, "codeload.github.com", StringComparison.OrdinalIgnoreCase);

            // codeload 的根路径在正确边缘上也返回 301 到 github.com，不能用根路径区分；
            // 错误边缘会把真实归档请求 301 到 github.com/<repo>/zip/...（随后 404），
            // 只有真正的 codeload 边缘会对归档路径返回 200，因此用固定小仓库的 HEAD 校验。
            var request = family == GithubHostFamily.Uploads
                ? $"POST / HTTP/1.1\r\nHost: {host}\r\nUser-Agent: FastGithub-Probe/1.0\r\nAccept: */*\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                : isCodeload
                    ? $"HEAD {codeloadProbePath} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: FastGithub-Probe/1.0\r\nAccept: */*\r\nConnection: close\r\n\r\n"
                    : $"GET {(isApi ? "/meta" : "/")} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: FastGithub-Probe/1.0\r\nAccept: */*\r\nConnection: close\r\n\r\n";

            try
            {
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(httpProbeTimeout);
                var token = timeoutSource.Token;

                var requestBytes = Encoding.ASCII.GetBytes(request);
                await sslStream.WriteAsync(requestBytes.AsMemory(), token).ConfigureAwait(false);
                await sslStream.FlushAsync(token).ConfigureAwait(false);

                var buffer = new byte[512];
                var count = 0;
                while (count < buffer.Length)
                {
                    var read = await sslStream.ReadAsync(buffer.AsMemory(count, buffer.Length - count), token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    count += read;
                    if (HasStatusLine(buffer, count))
                    {
                        break;
                    }
                }

                if (count == 0 || TryParseStatusCode(buffer.AsSpan(0, count), out var statusCode) == false)
                {
                    return HttpProbeResult.Inconclusive;
                }

                if (family == GithubHostFamily.Uploads)
                {
                    if (statusCode == 301 || statusCode >= 500)
                    {
                        return HttpProbeResult.BadEdge;
                    }

                    return statusCode >= 200 && statusCode < 500
                        ? HttpProbeResult.Ok
                        : HttpProbeResult.Inconclusive;
                }

                if (isCodeload == true)
                {
                    // 真正的 codeload 边缘对归档路径返回 200/429；
                    // 301/302（跳到 github.com/.../zip/）、404 或 5xx 都是错误边缘
                    if (statusCode == 200 || statusCode == 429)
                    {
                        return HttpProbeResult.Ok;
                    }

                    if (statusCode >= 300 && statusCode < 600)
                    {
                        return HttpProbeResult.BadEdge;
                    }

                    return HttpProbeResult.Inconclusive;
                }

                if (isApi == true)
                {
                    // api.github.com 的根路径在错误边缘上会301到 github.com/meta；
                    // 用 /meta 只有官方API边缘才返回2xx/429，可据此排除假边缘
                    if (statusCode == 429 || (statusCode >= 200 && statusCode < 300))
                    {
                        return HttpProbeResult.Ok;
                    }

                    if (statusCode >= 300 && statusCode < 600)
                    {
                        return HttpProbeResult.BadEdge;
                    }

                    return HttpProbeResult.Inconclusive;
                }

                if (statusCode == 429 || (statusCode >= 200 && statusCode < 400))
                {
                    return HttpProbeResult.Ok;
                }

                if (statusCode >= 400 && statusCode < 600)
                {
                    return HttpProbeResult.BadEdge;
                }

                return HttpProbeResult.Inconclusive;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == false)
            {
                // HTTP首包超时只降级，不拉黑
                return HttpProbeResult.Inconclusive;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return HttpProbeResult.Inconclusive;
            }
        }

        /// <summary>
        /// 是否已经读到完整状态行
        /// </summary>
        /// <param name="buffer"></param>
        /// <param name="count"></param>
        /// <returns></returns>
        private static bool HasStatusLine(byte[] buffer, int count)
        {
            for (var i = 1; i < count; i++)
            {
                if (buffer[i - 1] == '\r' && buffer[i] == '\n')
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 从HTTP响应首行解析状态码
        /// </summary>
        /// <param name="data"></param>
        /// <param name="statusCode"></param>
        /// <returns></returns>
        private static bool TryParseStatusCode(ReadOnlySpan<byte> data, out int statusCode)
        {
            statusCode = 0;
            var space = data.IndexOf((byte)' ');
            if (space < 0 || space + 4 > data.Length)
            {
                return false;
            }

            var code = data.Slice(space + 1, 3);
            for (var i = 0; i < code.Length; i++)
            {
                if (code[i] < (byte)'0' || code[i] > (byte)'9')
                {
                    return false;
                }
            }

            statusCode = (code[0] - '0') * 100 + (code[1] - '0') * 10 + (code[2] - '0');
            return true;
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