using FastGithub.Configuration;
using FastGithub.DomainResolve;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.Http
{
    /// <summary>
    /// HttpClientHandler
    /// </summary> 
    class HttpClientHandler : DelegatingHandler
    {
        private readonly DomainConfig domainConfig;
        private readonly IDomainResolver domainResolver;

        /// <summary>
        /// 单个IP的连接超时（含TCP连接与TLS握手）。
        /// 线路抖动时到Fastly等节点的TLS握手可能要3~4秒，1.5秒会把"慢但能用"的IP全部判死；
        /// 5秒可以覆盖这类慢洗手，又不会让真正不可达的IP拖太久（同批候选并行连接）。
        /// </summary>
        private readonly TimeSpan connectTimeout = TimeSpan.FromSeconds(4d);

        /// <summary>
        /// 一个请求尝试所有候选IP的总预算。
        /// 候选池可能有多个入口，若逐个等待超时，全不可用时会拖到十几秒；
        /// 有了总预算，候选再多也能在有限时间内失败并触发刷新。
        /// 预算内允许对候选做多轮重试：线路丢包时同一次握手可能第一次卡住、重新握手就很快成功。
        /// </summary>
        private readonly TimeSpan connectTotalTimeout = TimeSpan.FromSeconds(14d);

        /// <summary>
        /// 一轮候选全部失败后，重试下一轮前的短暂等待
        /// </summary>
        private static readonly TimeSpan RetryRoundDelay = TimeSpan.FromMilliseconds(250d);

        /// <summary>
        /// 同时保持的连接数。串行逐个试错时，落在一批坏IP上的请求要依次白等一次超时；
        /// 并行连接把最坏等待从"超时×候选数"降到"一次超时"。
        /// </summary>
        private const int MaxParallelConnects = 4;

        /// <summary>
        /// 首连的等待窗口。多数情况下第一个候选就能建成，先只发一个可以省下多余的握手；
        /// 超过这个窗口还没结果，说明它在踩坏IP，立刻把其余候选一起发出去。
        /// </summary>
        private static readonly TimeSpan StaggerDelay = TimeSpan.FromMilliseconds(250d);

        /// <summary>
        /// 自动刷新最小间隔。线路抖动时请求失败会频繁触发自动刷新，
        /// 每轮刷新要对全部域名做上百次TCP+TLS握手，刷新过密反而加重拥堵、把可用IP也探测成不可用。
        /// </summary>
        private static readonly TimeSpan autoRefreshCooldown = TimeSpan.FromSeconds(90d);

        /// <summary>
        /// 静态资源响应体的完整缓冲上限：超过此大小不做缓冲，仍按流式转发
        /// </summary>
        private const long maxBufferedAssetLength = 8L * 1024 * 1024;

        /// <summary>
        /// 静态资源完整缓冲的最大尝试次数：每次失败都已上报该入口IP，下一次连接会自动换候选IP
        /// </summary>
        private const int maxAssetAttempts = 3;

        private static int refreshingToken = 0;
        private static long lastAutoRefreshTicks = long.MinValue;

        /// <summary>
        /// HttpClientHandler
        /// </summary>
        /// <param name="domainConfig"></param>
        /// <param name="domainResolver"></param> 
        public HttpClientHandler(DomainConfig domainConfig, IDomainResolver domainResolver)
        {
            this.domainConfig = domainConfig;
            this.domainResolver = domainResolver;
            this.InnerHandler = this.CreateSocketsHttpHandler();
        }

        /// <summary>
        /// 发送请求
        /// </summary>
        /// <param name="request"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri;
            if (uri == null)
            {
                throw new FastGithubException("必须指定请求的URI");
            }

            // 请求上下文信息
            var isHttps = uri.Scheme == Uri.UriSchemeHttps;
            var tlsSniValue = this.domainConfig.GetTlsSniPattern().WithDomain(uri.Host).WithRandom();
            request.SetRequestContext(new RequestContext(isHttps, tlsSniValue));

            // 设置请求头host，修改协议为http
            request.Headers.Host = uri.Host;
            request.RequestUri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttp }.Uri;

            // 静态资源只有完整到达浏览器才能被解析（被截断的JS会让整个页面脚本失效、永不水合）；
            // 流式转发时看门狗中途超时只能掐断连接，浏览器拿到的是残缺的200响应。这里对静态资源
            // 先完整读入内存再交给转发层，中途失败可在发响应前换候选IP重试
            var canBuffer = request.Method == HttpMethod.Get &&
                HostFamilies.Get(uri.Host) == GithubHostFamily.Assets;

            if (this.domainConfig.Timeout != null)
            {
                using var timeoutTokenSource = new CancellationTokenSource(this.domainConfig.Timeout.Value);
                using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutTokenSource.Token);
                return await this.SendCoreAsync(request, canBuffer, linkedTokenSource.Token);
            }
            return await this.SendCoreAsync(request, canBuffer, cancellationToken);
        }

        /// <summary>
        /// 发送请求；静态资源完整缓冲失败时换候选IP重试
        /// </summary>
        /// <param name="request"></param>
        /// <param name="canBuffer"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request, bool canBuffer, CancellationToken cancellationToken)
        {
            if (canBuffer == false)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            for (var attempt = 1; ; attempt++)
            {
                // 每次尝试都用克隆的请求（静态资源为GET，无请求体）：被看门狗中断的请求不能保证可以重复发送
                var attemptRequest = CloneRequest(request);
                var response = await base.SendAsync(attemptRequest, cancellationToken);

                var contentLength = response.Content?.Headers.ContentLength;
                if (response.StatusCode != HttpStatusCode.OK ||
                    contentLength == null || contentLength <= 0 || contentLength > maxBufferedAssetLength)
                {
                    return response;
                }

                try
                {
                    var buffer = await ReadFullContentAsync(response.Content!, checked((int)contentLength.Value), cancellationToken);
                    return ReplaceContent(response, buffer);
                }
                catch (Exception ex) when (IsRetryable(ex, cancellationToken))
                {
                    response.Dispose();
                    if (attempt >= maxAssetAttempts)
                    {
                        throw;
                    }
                    await Task.Delay(RetryRoundDelay, cancellationToken);
                }
            }
        }

        /// <summary>
        /// 克隆请求
        /// </summary>
        /// <param name="request"></param>
        /// <returns></returns>
        private static HttpRequestMessage CloneRequest(HttpRequestMessage request)
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy,
            };
            foreach (var header in request.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            // Options里带着连接需要的RequestContext（协议与TLS SNI），缺了会导致连接直接失败
            foreach (var option in request.Options)
            {
                clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
            }
            return clone;
        }

        /// <summary>
        /// 把响应体完整读入内存；提前断开或看门狗超时都会抛出可重试的异常
        /// </summary>
        /// <param name="content"></param>
        /// <param name="contentLength"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private static async Task<byte[]> ReadFullContentAsync(HttpContent content, int contentLength, CancellationToken cancellationToken)
        {
            var buffer = new byte[contentLength];
            var readTotal = 0;
            await using var stream = await content.ReadAsStreamAsync(cancellationToken);
            while (readTotal < contentLength)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(readTotal, contentLength - readTotal), cancellationToken);
                if (read <= 0)
                {
                    throw new IOException($"静态资源响应体不完整：{readTotal}/{contentLength}");
                }
                readTotal += read;
            }
            return buffer;
        }

        /// <summary>
        /// 用完整缓冲的内容替换响应体，保留原响应头
        /// </summary>
        /// <param name="response"></param>
        /// <param name="buffer"></param>
        /// <returns></returns>
        private static HttpResponseMessage ReplaceContent(HttpResponseMessage response, byte[] buffer)
        {
            var oldContent = response.Content!;
            var newContent = new ByteArrayContent(buffer);
            foreach (var header in oldContent.Headers)
            {
                newContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            response.Content = newContent;
            oldContent.Dispose();
            return response;
        }

        /// <summary>
        /// 是否为可换入口重试的异常（不包括调用方取消）
        /// </summary>
        /// <param name="ex"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private static bool IsRetryable(Exception ex, CancellationToken cancellationToken)
        {
            return cancellationToken.IsCancellationRequested == false &&
                (ex is IOException || ex is HttpRequestException);
        }

        /// <summary>
        /// 创建转发代理的httpHandler
        /// </summary>
        /// <returns></returns>
        private SocketsHttpHandler CreateSocketsHttpHandler()
        {
            return new SocketsHttpHandler
            {
                Proxy = null,
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectCallback = this.ConnectCallback,

                // 连接池卫生：网络抖动/切换 Wi-Fi 后，旧的半开连接会一直留在池里，
                // 后续请求复用它们时直接 IOException，表现为“偶发不稳定”。
                // 给池中连接设置有限寿命并定时回收空闲连接，让坏连接尽快出池。
                PooledConnectionLifetime = TimeSpan.FromSeconds(60d),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30d),

                // HTTP/2 多路复用：单条连接卡死会让同一域名的所有并发请求一起失败；
                // 允许按需开多条 h2 连接，并用心跳尽早发现已经断掉的连接
                EnableMultipleHttp2Connections = true,
                KeepAlivePingDelay = TimeSpan.FromSeconds(25d),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(10d),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            };
        }

        /// <summary>
        /// 连接回调
        /// </summary>
        /// <param name="context"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async ValueTask<Stream> ConnectCallback(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            var innerExceptions = new List<Exception>();

            using var totalTokenSource = new CancellationTokenSource(this.connectTotalTimeout);
            using var totalToken = CancellationTokenSource.CreateLinkedTokenSource(totalTokenSource.Token, cancellationToken);

            try
            {
                while (totalToken.IsCancellationRequested == false)
                {
                    var batch = new List<IPEndPoint>(MaxParallelConnects);
                    await foreach (var ipEndPoint in this.GetIPEndPointsAsync(context.DnsEndPoint, cancellationToken).WithCancellation(totalToken.Token))
                    {
                        batch.Add(ipEndPoint);
                        if (batch.Count < MaxParallelConnects)
                        {
                            continue;
                        }

                        var stream = await this.ConnectBatchAsync(context, batch, innerExceptions, totalToken.Token);
                        if (stream != null)
                        {
                            return stream;
                        }
                        batch.Clear();
                    }

                    if (batch.Count > 0)
                    {
                        var stream = await this.ConnectBatchAsync(context, batch, innerExceptions, totalToken.Token);
                        if (stream != null)
                        {
                            return stream;
                        }
                    }

                    // 本轮候选全部失败：预算没用完就重新枚举候选再试一轮
                    if (totalToken.IsCancellationRequested == false)
                    {
                        await Task.Delay(RetryRoundDelay, totalToken.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == false)
            {
                innerExceptions.Add(new TimeoutException($"连接候选IP的总预算{this.connectTotalTimeout.TotalSeconds}秒已用完"));
            }

            // 找不到任何可成功连接的IP时：先对当前域名做一次定向快速恢复（几秒内换到可用入口），
// 再按冷却策略触发整轮自动刷新，便于后续请求自动恢复
            _ = this.domainResolver.RefreshDomainAsync(context.DnsEndPoint);
            _ = this.RefreshIpAsync();
            throw new AggregateException("找不到任何可成功连接的IP，已自动触发IP更新，请稍后重试", innerExceptions);
        }

        /// <summary>
        /// 并行连接一批候选IP，返回第一个连通的流
        /// </summary>
        /// <param name="context"></param>
        /// <param name="ipEndPoints">本批候选</param>
        /// <param name="innerExceptions">失败的异常收集</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<Stream?> ConnectBatchAsync(
            SocketsHttpConnectionContext context,
            List<IPEndPoint> ipEndPoints,
            List<Exception> innerExceptions,
            CancellationToken cancellationToken)
        {
            using var batchTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = batchTokenSource.Token;

            var queue = new Queue<IPEndPoint>(ipEndPoints);
            var pending = new Dictionary<Task<Stream>, IPEndPoint>(ipEndPoints.Count);

            Task<Stream> Start(IPEndPoint ipEndPoint)
            {
                var task = this.ConnectWithTimeoutAsync(context, ipEndPoint, token);
                pending.Add(task, ipEndPoint);
                return task;
            }

            // 先只发第一个，它在窗口内连通就不用为这次请求多付两次握手
            var first = Start(queue.Dequeue());
            var settled = await Task.WhenAny(first, Task.Delay(StaggerDelay, token)).ConfigureAwait(false);
            var fill = ReferenceEquals(settled, first) == false;

            while (true)
            {
                // 首连踩了坏IP或已经失败，就把在飞数量补齐到上限，让这一批并行收敛
                if (fill)
                {
                    while (pending.Count < MaxParallelConnects && queue.Count > 0 && token.IsCancellationRequested == false)
                    {
                        Start(queue.Dequeue());
                    }
                    fill = false;
                }

                if (pending.Count == 0)
                {
                    return null;
                }

                var completed = await Task.WhenAny(pending.Keys).ConfigureAwait(false);
                var ipEndPoint = pending[completed];
                pending.Remove(completed);

                if (completed.IsCompletedSuccessfully)
                {
                    batchTokenSource.Cancel();
                    this.ObserveAbandoned(pending);

                    // 记住这个可用的IP，后续同名域名的请求直接命中它，不再逐个试错
                    this.domainResolver.ReportSuccess(context.DnsEndPoint, ipEndPoint.Address);
                    return await completed.ConfigureAwait(false);
                }

                var exception = completed.Exception?.GetBaseException()
                    ?? new HttpConnectTimeoutException(ipEndPoint.Address);

                if (cancellationToken.IsCancellationRequested)
                {
                    this.ObserveAbandoned(pending);
                    throw exception;
                }

                this.domainResolver.ReportFailure(context.DnsEndPoint, ipEndPoint.Address);
                innerExceptions.Add(exception);
                fill = true;
            }
        }

        /// <summary>
        /// 带单个IP超时的连接
        /// </summary>
        /// <param name="context"></param>
        /// <param name="ipEndPoint"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task<Stream> ConnectWithTimeoutAsync(
            SocketsHttpConnectionContext context,
            IPEndPoint ipEndPoint,
            CancellationToken cancellationToken)
        {
            using var timeoutTokenSource = new CancellationTokenSource(this.connectTimeout);
            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeoutTokenSource.Token, cancellationToken);
            return await this.ConnectAsync(context, ipEndPoint, linkedTokenSource.Token);
        }

        /// <summary>
        /// 吃掉被放弃连接的后台异常，避免未观察任务异常
        /// </summary>
        /// <param name="pending"></param>
        private void ObserveAbandoned(Dictionary<Task<Stream>, IPEndPoint> pending)
        {
            foreach (var task in pending.Keys)
            {
                _ = task.ContinueWith(
                    static t =>
                    {
                        if (t.IsCompletedSuccessfully == true)
                        {
                            t.Result.Dispose();
                        }
                        else
                        {
                            _ = t.Exception;
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            pending.Clear();
        }

        /// <summary>
        /// 找不到任何可成功连接的IP时，自动触发IP更新
        /// 后台执行，不阻塞当前请求；使用静态令牌避免并发重复刷新
        /// </summary>
        /// <returns></returns>
        private async Task RefreshIpAsync()
        {
            if (Interlocked.Exchange(ref refreshingToken, 1) == 1)
            {
                return;
            }

            try
            {
                // 冷却期内不重复触发整轮刷新，避免失败→刷新→继续失败→更频繁刷新的恶性循环
                var now = Environment.TickCount64;
                var last = Interlocked.Read(ref lastAutoRefreshTicks);
                if (last != long.MinValue && now - last < (long)autoRefreshCooldown.TotalMilliseconds)
                {
                    return;
                }

                var result = await this.domainResolver.RefreshAsync(CancellationToken.None);
                if (result.Skipped == true)
                {
                    // 刷新实际未执行时不消耗冷却：否则下一次失败还会被冷却挡住，只能等用户手动点更新IP
                    return;
                }

                Interlocked.Exchange(ref lastAutoRefreshTicks, Environment.TickCount64);
            }
            catch (Exception)
            {
            }
            finally
            {
                Interlocked.Exchange(ref refreshingToken, 0);
            }
        }

        /// <summary>
        /// 建立连接
        /// </summary>
        /// <param name="context"></param>
        /// <param name="ipEndPoint"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, IPEndPoint ipEndPoint, CancellationToken cancellationToken)
        {
            var socket = new Socket(ipEndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(ipEndPoint, cancellationToken);
                var stream = new NetworkStream(socket, ownsSocket: true);

                var requestContext = context.InitialRequestMessage.GetRequestContext();
                if (requestContext.IsHttps == false)
                {
                    return new RequestWatchdogStream(stream, context.DnsEndPoint, ipEndPoint.Address, this.domainResolver);
                }

                var tlsSniValue = requestContext.TlsSniValue.WithIPAddress(ipEndPoint.Address);
                var sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = tlsSniValue.Value,
                    RemoteCertificateValidationCallback = ValidateServerCertificate
                }, cancellationToken);

                return new RequestWatchdogStream(sslStream, context.DnsEndPoint, ipEndPoint.Address, this.domainResolver);
            }
            catch
            {
                // 并行连接里被放弃的候选会走到这里，必须把socket释放掉
                socket.Dispose();
                throw;
            }

            // 验证证书有效性
            bool ValidateServerCertificate(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
            {
                // 证书链错误永远不接受：污染IP后面是中间人，它会返回一张任意证书，
                // 只要放行一次就能"握手成功"，随后HTTP阶段收不到任何数据，表现为一直转圈直到超时。
                // TlsIgnoreNameMismatch只用于放过"证书名与域名不符"，不放过"证书不受信任"。
                if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
                {
                    return false;
                }

                if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
                {
                    if (this.domainConfig.TlsIgnoreNameMismatch == true)
                    {
                        return true;
                    }

                    var domain = context.DnsEndPoint.Host;
                    var dnsNames = ReadDnsNames(cert);
                    return dnsNames.Any(dns => IsMatch(dns, domain));
                }

                return errors == SslPolicyErrors.None;
            }
        }

        /// <summary>
        /// 解析为IPEndPoint
        /// </summary>
        /// <param name="dnsEndPoint"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async IAsyncEnumerable<IPEndPoint> GetIPEndPointsAsync(DnsEndPoint dnsEndPoint, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (IPAddress.TryParse(dnsEndPoint.Host, out var address))
            {
                yield return new IPEndPoint(address, dnsEndPoint.Port);
            }
            else
            {
                if (this.domainConfig.IPAddress != null)
                {
                    yield return new IPEndPoint(this.domainConfig.IPAddress, dnsEndPoint.Port);
                }

                await foreach (var item in this.domainResolver.ResolveAsync(dnsEndPoint, cancellationToken))
                {
                    yield return new IPEndPoint(item, dnsEndPoint.Port);
                }
            }
        }

        /// <summary>
        /// 读取使用的DNS名称
        /// </summary>
        /// <param name="cert"></param>
        /// <returns></returns>
        private static IEnumerable<string> ReadDnsNames(X509Certificate? cert)
        {
            if (cert is X509Certificate2 x509)
            {
                var extension = x509.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
                if (extension != null)
                {
                    return extension.EnumerateDnsNames();
                }
            }
            return Array.Empty<string>();
        }

        /// <summary>
        /// 比较域名
        /// </summary>
        /// <param name="dnsName"></param>
        /// <param name="domain"></param>
        /// <returns></returns>
        private static bool IsMatch(string dnsName, string? domain)
        {
            if (domain == null)
            {
                return false;
            }
            if (dnsName == domain)
            {
                return true;
            }
            if (dnsName[0] == '*')
            {
                return domain.EndsWith(dnsName[1..]);
            }
            return false;
        }
    }
}
