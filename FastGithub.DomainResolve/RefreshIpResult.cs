namespace FastGithub.DomainResolve
{
    /// <summary>
    /// IP刷新结果
    /// </summary>
    public sealed class RefreshIpResult
    {
        /// <summary>
        /// 参与测速的域名数量
        /// </summary>
        public int DomainCount { get; set; }

        /// <summary>
        /// 测速后可用的IP数量
        /// </summary>
        public int AddressCount { get; set; }

        /// <summary>
        /// 是否因超时提前结束（已完成的域名照常生效，其余保留原IP）
        /// </summary>
        public bool TimedOut { get; set; }

        /// <summary>
        /// 本次刷新是否未执行（例如后台测速未在让出窗口内释放刷新锁），未执行时不消耗自动刷新冷却
        /// </summary>
        public bool Skipped { get; set; }

        /// <summary>
        /// 刷新过程中的异常信息，无异常时为null
        /// </summary>
        public string? Error { get; set; }

        /// <summary>
        /// 在线hosts源是否更新成功
        /// </summary>
        public bool HostsUpdated { get; set; }

        /// <summary>
        /// 在线hosts源包含的域名数量
        /// </summary>
        public int HostsDomainCount { get; set; }

        /// <summary>
        /// 在线hosts源更新失败的原因
        /// </summary>
        public string? HostsError { get; set; }
    }
}
