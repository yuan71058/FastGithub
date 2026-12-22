using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 域名解析器
    /// </summary> 
    sealed class DomainResolver : IDomainResolver
    {
        private const int MAX_IP_COUNT = 3;
        private const int MAX_CONCURRENCY = 12;
        private const int MAX_MERGED_ADDRESS_COUNT = 8;

        /// <summary>
        /// 自动刷新（请求全部失败时触发）的预算。此前自动刷新没有超时，
        /// 实测会跑 2~3 分钟并和手动刷新并发叠跑，把网络和并发槽一起打满。
        /// </summary>
        private static readonly TimeSpan autoRefreshTimeout = TimeSpan.FromSeconds(60d);

        private readonly DnsClient dnsClient;
        private readonly PersistenceService persistence;
        private readonly IPAddressService addressService;
        private readonly HostsService hostsService;
        private readonly ILogger<DomainResolver> logger;
        private readonly ConcurrentDictionary<DnsEndPoint, IPAddress[]> dnsEndPointAddress = new();

        /// <summary>
        /// 同一时刻只允许一轮刷新在跑，避免清缓存与测速互相踩踏
        /// </summary>
        private readonly SemaphoreSlim refreshLocker = new(1, 1);

        /// <summary>
        /// 正在进行的自动刷新的取消源，手动刷新开始时用来抢占它
        /// </summary>
        private CancellationTokenSource? autoRefreshCancelSource;

        /// <summary>
        /// 后台周期测速的取消源，手动刷新开始时用来抢占它，避免启动时后台测速占着锁把刷新预算耗光
        /// </summary>
        private CancellationTokenSource? backgroundTestCancelSource;

        /// <summary>
        /// 域名解析器
        /// </summary>
        /// <param name="dnsClient"></param>
        /// <param name="persistence"></param>
        /// <param name="addressService"></param>
        /// <param name="hostsService"></param>
        /// <param name="logger"></param>
        public DomainResolver(
            DnsClient dnsClient,
            PersistenceService persistence,
            IPAddressService addressService,
            HostsService hostsService,
            ILogger<DomainResolver> logger)
        {
            this.dnsClient = dnsClient;
            this.persistence = persistence;
            this.addressService = addressService;
            this.hostsService = hostsService;
            this.logger = logger;

            foreach (var endPoint in persistence.ReadDnsEndPoints())
            {
                this.dnsEndPointAddress.TryAdd(endPoint, Array.Empty<IPAddress>());
            }

            // 恢复上次运行已验证过的IP：重启后首个请求就能命中历史可用入口，
            // 不必等第一轮测速跑完（冷启动时页面并发几十个请求会同时踩空）。
            // IP是否仍然可用由后续测速复核，不可用的会被剔除。
            foreach (var (endPoint, addresses) in persistence.ReadAddressEntries())
            {
                // IPv6候选只对raw/pages族且主机具备IPv6路由时保留
                var allowIpv6 = HostFamilies.AllowsIpv6(endPoint.Host) && Ipv6Support.IsAvailable();
                var allowedAddresses = addresses
                    .Where(item => item.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ||
                        (allowIpv6 && item.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6))
                    .ToArray();
                if (allowedAddresses.Length > 0)
                {
                    this.dnsEndPointAddress[endPoint] = allowedAddresses;
                }
            }
        }

        /// <summary>
        /// 解析域名
        /// </summary>
        /// <param name="endPoint">节点</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async IAsyncEnumerable<IPAddress> ResolveAsync(DnsEndPoint endPoint, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (this.dnsEndPointAddress.TryGetValue(endPoint, out var addresses) && addresses.Length > 0)
            {
                var anyUsable = false;
                foreach (var address in addresses)
                {
                    if (this.addressService.IsBadEdge(endPoint.Host, address) == false &&
                        this.addressService.IsFailed(endPoint.Host, address) == false)
                    {
                        anyUsable = true;
                        yield return address;
                    }
                }

                if (anyUsable == true)
                {
                    yield break;
                }
            }
            else if (this.dnsEndPointAddress.TryAdd(endPoint, Array.Empty<IPAddress>()) == true)
            {
                await this.persistence.WriteDnsEndPointsAsync(this.dnsEndPointAddress.Keys, cancellationToken);
            }

            // 缓存为空或全部被拉黑时，回退到 DnsClient 重新获取候选（同样过滤假边缘与失败IP）
            await foreach (var address in this.dnsClient.ResolveAsync(endPoint, fastSort: true, cancellationToken))
            {
                if (this.addressService.IsBadEdge(endPoint.Host, address) == false &&
                    this.addressService.IsFailed(endPoint.Host, address) == false)
                {
                    yield return address;
                }
            }
        }

        /// <summary>
        /// 对所有节点进行测速
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task TestSpeedAsync(CancellationToken cancellationToken = default)
        {
            // 与手动/自动刷新互斥：后台周期测速不再和刷新并发抢网络与并发槽
            if (await this.refreshLocker.WaitAsync(0).ConfigureAwait(false) == false)
            {
                return;
            }

            this.backgroundTestCancelSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            this.backgroundTestCancelSource.CancelAfter(autoRefreshTimeout);
            try
            {
                await this.TestSpeedCoreAsync(this.backgroundTestCancelSource.Token).ConfigureAwait(false);
            }
            finally
            {
                this.backgroundTestCancelSource = null;
                this.refreshLocker.Release();
            }
        }

        /// <summary>
        /// 对所有节点进行并发测速
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns>参与测速的域名数量、可用IP数量、是否因超时提前结束</returns>
        private async Task<(int DomainCount, int AddressCount, bool TimedOut)> TestSpeedCoreAsync(CancellationToken cancellationToken)
        {
            var domainCount = 0;
            var addressCount = 0;
            var timedOut = false;

            var keyValues = this.dnsEndPointAddress.OrderBy(item => item.Value.Length).ToArray();
            // 不Dispose：软超时返回后后台任务还要Release，提前Dispose会抛ObjectDisposedException
            var concurrency = new SemaphoreSlim(MAX_CONCURRENCY);

            var tasks = keyValues.Select(async keyValue =>
            {
                await concurrency.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    var dnsEndPoint = keyValue.Key;
                    var oldAddresses = keyValue.Value;

                    var newAddresses = await this.addressService.GetAddressesAsync(dnsEndPoint, oldAddresses, cancellationToken).ConfigureAwait(false);

                    // 网络抖动时探测可能把所有IP都判为不可用，此时必须保留原IP：
                    // 用空列表覆盖会让该域名彻底没有可用地址，刷新后反而更糟
                    if (newAddresses.Length > 0)
                    {
                        this.dnsEndPointAddress[dnsEndPoint] = MergeAddresses(dnsEndPoint.Host, newAddresses, oldAddresses);
                    }
                    else
                    {
                        newAddresses = oldAddresses.ToArray();
                    }

                    Interlocked.Add(ref domainCount, 1);
                    Interlocked.Add(ref addressCount, newAddresses.Length);

                    var oldSegmentums = oldAddresses.Take(MAX_IP_COUNT);
                    var newSegmentums = newAddresses.Take(MAX_IP_COUNT);
                    if (oldSegmentums.SequenceEqual(newSegmentums) == false)
                    {
                        var addressArray = string.Join(", ", newSegmentums.Select(item => item.ToString()));
                        this.logger.LogInformation($"{dnsEndPoint.Host}:{dnsEndPoint.Port}->[{addressArray}]");
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning($"{keyValue.Key.Host}测速异常：{ex.Message}");
                }
                finally
                {
                    concurrency.Release();
                }
            }).ToArray();

            var allTask = Task.WhenAll(tasks);

            // 用软超时：预算用完立即返回已完成的部分，剩余域名在后台继续跑完。
            // 直接取消会让正在进行的DNS查询拖到自然超时才结束，请求被拖成70秒以上。
            var cancelSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelSource.TrySetResult(true)))
            {
                var completedTask = await Task.WhenAny(allTask, cancelSource.Task).ConfigureAwait(false);
                if (completedTask != allTask)
                {
                    timedOut = true;
                    this.logger.LogWarning($"测速未在预算内完成：{domainCount}/{keyValues.Length}个域名，已完成的IP直接生效，其余继续在后台完成");
                    // 观察后台任务的异常，避免未观察异常
                    _ = allTask.ContinueWith(task => { _ = task.Exception; }, TaskScheduler.Default);
                }
            }

            // 落盘一份快照，供下次启动直接复用已验证的入口IP
            await this.SaveAddressEntriesAsync().ConfigureAwait(false);

            return (domainCount, addressCount, timedOut);
        }

        /// <summary>
        /// 保存当前域名与IP的对应关系
        /// </summary>
        /// <returns></returns>
        private async Task SaveAddressEntriesAsync()
        {
            try
            {
                var snapshot = this.dnsEndPointAddress.ToArray();
                await this.persistence.WriteAddressEntriesAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning($"保存IP记录异常：{ex.Message}");
            }
        }

        /// <summary>
        /// 刷新所有域名的IP（清空所有缓存并重新解析测速）
        /// 由连接失败自动触发：不排队、有预算，已有刷新在跑时直接跳过
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<RefreshIpResult> RefreshAsync(CancellationToken cancellationToken = default)
        {
            if (await this.refreshLocker.WaitAsync(0).ConfigureAwait(false) == false)
            {
                this.logger.LogInformation("已有IP刷新正在进行，跳过本次自动刷新");
                return new RefreshIpResult();
            }

            try
            {
                this.logger.LogInformation("触发IP刷新：清空缓存并重新解析测速");
                this.autoRefreshCancelSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                this.autoRefreshCancelSource.CancelAfter(autoRefreshTimeout);
                var token = this.autoRefreshCancelSource.Token;

                this.ClearCache();

                // hosts源拉取与测速并行，但最多等它2.5秒再开始测速：
                // 既不等慢源超时，也避免刚启动时hosts映射还空着，大量域名被迫走DNS回退把所有并发槽拖住
                var hostsTask = this.hostsService.RefreshAsync(CancellationToken.None);
                await Task.WhenAny(hostsTask, Task.Delay(TimeSpan.FromMilliseconds(2500d), token)).ConfigureAwait(false);
                var (domainCount, addressCount, timedOut) = await this.TestSpeedCoreAsync(token).ConfigureAwait(false);
                var hosts = await WaitHostsAsync(hostsTask).ConfigureAwait(false);
                return this.CreateResult(domainCount, addressCount, hosts, timedOut);
            }
            finally
            {
                this.autoRefreshCancelSource = null;
                this.refreshLocker.Release();
            }
        }

        /// <summary>
        /// 刷新所有域名的IP（优先使用在线hosts源，未覆盖的域名回退DNS查询）
        /// 手动/启动/定时触发：如果有自动刷新在跑，先取消它，避免两轮刷新并发
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<RefreshIpResult> RefreshHostsAsync(CancellationToken cancellationToken = default)
        {
            // 手动刷新优先级最高：取消正在跑的自动刷新和后台测速，立即拿到锁，不浪费刷新预算
            this.backgroundTestCancelSource?.Cancel();
            this.autoRefreshCancelSource?.Cancel();
            await this.refreshLocker.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                this.logger.LogInformation("手动触发IP刷新：优先使用在线hosts源");
                this.ClearCache();

                // hosts源拉取与测速并行，但最多等它2.5秒再开始测速，保证hosts映射已就绪
                var hostsTask = this.hostsService.RefreshAsync(CancellationToken.None);
                await Task.WhenAny(hostsTask, Task.Delay(TimeSpan.FromMilliseconds(2500d), cancellationToken)).ConfigureAwait(false);
                var (domainCount, addressCount, timedOut) = await this.TestSpeedCoreAsync(cancellationToken).ConfigureAwait(false);
                var hosts = await WaitHostsAsync(hostsTask).ConfigureAwait(false);
                return this.CreateResult(domainCount, addressCount, hosts, timedOut);
            }
            finally
            {
                this.refreshLocker.Release();
            }
        }

        /// <summary>
        /// 等待hosts源刷新结果，异常不向外抛出，转为失败结果
        /// </summary>
        /// <param name="hostsTask"></param>
        /// <returns></returns>
        private async Task<HostsRefreshResult> WaitHostsAsync(Task<HostsRefreshResult> hostsTask)
        {
            try
            {
                return await hostsTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning($"在线hosts源刷新异常：{ex.Message}");
                return new HostsRefreshResult { Success = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// 合并新旧候选IP：新结果优先，旧结果中未重复的追加在后面。
        /// 刷新时若探测网络抖动导致只选出1个IP，直接用新结果覆盖会让候选池塌缩，
        /// 一旦这个IP随后不可用，该域名就没有任何备选，表现为"更新IP后反而打不开"。
        /// </summary>
        /// <param name="host">域名</param>
        /// <param name="newAddresses">本次探测出的可用IP</param>
        /// <param name="oldAddresses">刷新前的候选IP</param>
        /// <returns></returns>
        private IPAddress[] MergeAddresses(string host, IPAddress[] newAddresses, IReadOnlyCollection<IPAddress> oldAddresses)
        {
            if (oldAddresses.Count == 0)
            {
                return newAddresses;
            }

            var allowIpv6 = HostFamilies.AllowsIpv6(host) && Ipv6Support.IsAvailable();
            var merged = new List<IPAddress>(newAddresses.Length + oldAddresses.Count);
            var exists = new HashSet<IPAddress>();

            foreach (var address in newAddresses)
            {
                if (exists.Add(address) == true)
                {
                    merged.Add(address);
                }
            }

            foreach (var address in oldAddresses)
            {
                var allowed = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ||
                    (allowIpv6 && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
                if (allowed == false ||
                    this.addressService.IsBadEdge(host, address) == true ||
                    this.addressService.IsFailed(host, address) == true)
                {
                    continue;
                }

                if (merged.Count >= MAX_MERGED_ADDRESS_COUNT)
                {
                    break;
                }

                if (exists.Add(address) == true)
                {
                    merged.Add(address);
                }
            }

            return merged.ToArray();
        }

        /// <summary>
        /// 清空IP缓存与DNS解析缓存，强制后续重新解析与测速
        /// </summary>
        private void ClearCache()
        {
            this.addressService.ClearCache();
            this.dnsClient.ClearCache();
        }

        /// <summary>
        /// 上报请求阶段连接失败的IP，使其短期不再被优先选中
        /// </summary>
        /// <param name="address">失败的IP</param>
        public void ReportFailure(IPAddress address)
        {
            this.addressService.ReportFailure(address);

            foreach (var keyValue in this.dnsEndPointAddress)
            {
                if (keyValue.Value.Contains(address))
                {
                    this.dnsEndPointAddress[keyValue.Key] = keyValue.Value
                        .Where(item => item.Equals(address) == false)
                        .ToArray();
                }
            }
        }

        /// <summary>
        /// 上报某个域名请求阶段连接失败的IP，只从该域名的候选列表移除，避免污染其它域名族
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="address">失败的IP</param>
        public void ReportFailure(DnsEndPoint endPoint, IPAddress address)
        {
            this.addressService.ReportFailure(endPoint.Host, address);

            if (this.dnsEndPointAddress.TryGetValue(endPoint, out var addresses) == true && addresses.Contains(address))
            {
                this.dnsEndPointAddress[endPoint] = addresses
                    .Where(item => item.Equals(address) == false)
                    .ToArray();
            }
        }

        /// <summary>
        /// 判断IP是否已被上报失败（短期拉黑）
        /// </summary>
        /// <param name="address">IP</param>
        /// <returns></returns>
        public bool IsFailed(IPAddress address)
        {
            return this.addressService.IsFailed(address);
        }

        /// <summary>
        /// 上报请求阶段连接成功的IP，把它提到该域名候选列表首位。
        /// 浏览器打开一个页面会并发几十个请求，逐个试错时只要落到坏IP上就要白等一次超时，
        /// 整体表现为"一直转圈最后超时"。记住最近成功的IP后，后续请求直接命中它，不再重复试错。
        /// </summary>
        /// <param name="endPoint">域名节点</param>
        /// <param name="address">成功的IP</param>
        public void ReportSuccess(DnsEndPoint endPoint, IPAddress address)
        {
            if (this.dnsEndPointAddress.TryGetValue(endPoint, out var addresses) == false)
            {
                return;
            }

            if (addresses.Length <= 1 || addresses[0].Equals(address) == true)
            {
                return;
            }

            if (addresses.Contains(address) == false)
            {
                return;
            }

            var reordered = new IPAddress[addresses.Length];
            reordered[0] = address;

            var index = 1;
            foreach (var item in addresses)
            {
                if (item.Equals(address) == false)
                {
                    reordered[index++] = item;
                }
            }

            this.dnsEndPointAddress[endPoint] = reordered;
        }

        /// <summary>
        /// 生成刷新结果
        /// </summary>
        /// <param name="domainCount"></param>
        /// <param name="addressCount"></param>
        /// <param name="hosts"></param>
        /// <param name="timedOut">是否因超时提前结束</param>
        /// <returns></returns>
        private RefreshIpResult CreateResult(int domainCount, int addressCount, HostsRefreshResult hosts, bool timedOut = false)        {
            if (timedOut == true)
            {
                this.logger.LogWarning($"IP刷新超时结束：{domainCount}个域名、{addressCount}个可用IP，其余域名保留原IP");
            }
            else
            {
                this.logger.LogInformation($"IP刷新完成：{domainCount}个域名、{addressCount}个可用IP");
            }

            return new RefreshIpResult
            {
                DomainCount = domainCount,
                AddressCount = addressCount,
                TimedOut = timedOut,
                HostsUpdated = hosts.Success,
                HostsDomainCount = hosts.DomainCount,
                HostsError = hosts.Error
            };
        }
    }
}
