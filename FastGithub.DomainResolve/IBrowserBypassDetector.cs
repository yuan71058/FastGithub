namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 浏览器绕过FastGithub直连GitHub真实IP的检测器
    /// </summary>
    public interface IBrowserBypassDetector
    {
        /// <summary>
        /// 检测到浏览器直连GitHub真实IP时返回结果，否则返回null
        /// </summary>
        /// <returns></returns>
        BrowserBypassResult? Detect();
    }

    /// <summary>
    /// 浏览器直连GitHub真实IP的检测结果
    /// </summary>
    /// <param name="ProcessName">浏览器进程名</param>
    /// <param name="Address">目标IP地址</param>
    public sealed record BrowserBypassResult(string ProcessName, string Address);
}
