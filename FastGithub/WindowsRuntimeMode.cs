using System;
using System.Runtime.InteropServices;

namespace FastGithub
{
    /// <summary>
    /// Windows运行时模式
    /// 无管理员权限时无法加载WinDivert驱动，自动降级为本地HTTP代理+PAC模式
    /// </summary>
    static class WindowsRuntimeMode
    {
        /// <summary>
        /// 是否强制PAC降级模式（用于管理员环境下验证无管理员路径）
        /// </summary>
        private static readonly bool forcePacFallback =
            string.Equals(Environment.GetEnvironmentVariable("FASTGITHUB_PAC_FALLBACK"), "1", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 当前是否运行在PAC降级模式
        /// </summary>
        public static bool PacFallback { get; } = OperatingSystem.IsWindows() && (forcePacFallback || IsAdministrator() == false);

        /// <summary>
        /// 当前进程是否拥有管理员权限
        /// </summary>
        /// <returns></returns>
        public static bool IsAdministrator()
        {
            if (OperatingSystem.IsWindows() == false)
            {
                return false;
            }

            try
            {
                return IsUserAnAdmin();
            }
            catch (Exception)
            {
                return false;
            }
        }

        [DllImport("shell32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsUserAnAdmin();
    }
}