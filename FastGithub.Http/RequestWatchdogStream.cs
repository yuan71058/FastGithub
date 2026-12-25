using FastGithub.DomainResolve;
using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub.Http
{
    /// <summary>
    /// 请求阶段看门狗流：约束首字节与卡死超时
    /// 响应迟迟不来或连接完全卡住时主动中断当前连接并上报该候选失败，
    /// 上层重试时会自动切换到下一个候选IP；
    /// 响应开始后放宽空闲与吞吐判据，避免把限速但能完成的大文件下载掐断
    /// </summary>
    sealed class RequestWatchdogStream : Stream
    {
        private readonly Stream inner;
        private readonly DnsEndPoint endPoint;
        private readonly IPAddress address;
        private readonly IDomainResolver domainResolver;

        /// <summary>发出请求到收到首字节的最大等待</summary>
        private static readonly TimeSpan firstByteTimeout = TimeSpan.FromSeconds(10d);

        /// <summary>
        /// 收到首字节后，两次读之间允许的最大空闲。
        /// 响应开始后（尤其是 Release 附件、大文件下载）CDN 偶尔会有十几秒的停顿，
        /// 之前的12秒会把本来能完成的下载直接中断，并把该入口IP误判为失败；
        /// 放宽到15秒：既能容忍短暂停顿，又不会让真正卡死的连接拖到30秒才切换
        /// </summary>
        private static readonly TimeSpan readIdleTimeout = TimeSpan.FromSeconds(15d);

        /// <summary>吞吐统计窗口</summary>
        private static readonly TimeSpan throughputWindow = TimeSpan.FromSeconds(20d);

        /// <summary>
        /// 窗口内至少应收到的字节数（约100B/s），低于此值视为“滴速”的假连接。
        /// 之前的4KB/10秒（约400B/s）会把被限速但仍在下载的Release附件线路误杀，
        /// 这里只用来识别几乎不动的连接，不能把限速但仍可下载的线路误杀
        /// </summary>
        private const int minBytesPerWindow = 2048;

        /// <summary>上传写入单次等待上限</summary>
        private static readonly TimeSpan writeTimeout = TimeSpan.FromSeconds(20d);

        private bool firstByteReceived;
        private long windowStartTicks;
        private long windowBytes;
        private int failureReported;

        public RequestWatchdogStream(Stream inner, DnsEndPoint endPoint, IPAddress address, IDomainResolver domainResolver)
        {
            this.inner = inner;
            this.endPoint = endPoint;
            this.address = address;
            this.domainResolver = domainResolver;
        }

        public override bool CanRead => this.inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => this.inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            this.inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return this.inner.FlushAsync(cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return this.ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return await this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var timeout = this.firstByteReceived ? readIdleTimeout : firstByteTimeout;
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            int read;
            try
            {
                read = await this.inner.ReadAsync(buffer, timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == false)
            {
                this.ReportFailure();
                throw new IOException($"等待{this.endPoint.Host}({this.address})响应超时（{(this.firstByteReceived ? "吞吐空闲" : "首字节")} {timeout.TotalSeconds:0}秒）", new TimeoutException());
            }
            catch (IOException)
            {
                this.ReportFailure();
                throw;
            }

            if (read > 0)
            {
                var now = Environment.TickCount64;
                if (this.firstByteReceived == false)
                {
                    this.firstByteReceived = true;
                    this.windowStartTicks = now;
                    this.windowBytes = read;
                }
                else
                {
                    this.windowBytes += read;
                    var elapsed = now - this.windowStartTicks;
                    if (elapsed >= (long)throughputWindow.TotalMilliseconds)
                    {
                        if (this.windowBytes < minBytesPerWindow)
                        {
                            this.ReportFailure();
                            throw new IOException($"到{this.endPoint.Host}({this.address})的连接吞吐过低（{this.windowBytes}字节/{elapsed}ms）", new TimeoutException());
                        }

                        this.windowStartTicks = now;
                        this.windowBytes = 0;
                    }
                }
            }

            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            this.WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await this.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(writeTimeout);
            try
            {
                await this.inner.WriteAsync(buffer, timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == false)
            {
                this.ReportFailure();
                throw new IOException($"向{this.endPoint.Host}({this.address})发送请求超时", new TimeoutException());
            }
            catch (IOException)
            {
                this.ReportFailure();
                throw;
            }
        }

        private void ReportFailure()
        {
            if (Interlocked.Exchange(ref this.failureReported, 1) == 0)
            {
                try
                {
                    this.domainResolver.ReportFailure(this.endPoint, this.address);
                }
                catch (Exception)
                {
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing == true)
            {
                this.inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await this.inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}