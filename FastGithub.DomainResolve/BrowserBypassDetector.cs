using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace FastGithub.DomainResolve
{
    /// <summary>
    /// 通过系统TCP连接表检测浏览器是否绕过FastGithub直连GitHub真实IP
    /// 浏览器内部缓存了GitHub真实IP时，发起的连接不会经过FastGithub，只能从连接表发现
    /// </summary>
    sealed class BrowserBypassDetector : IBrowserBypassDetector
    {
        private const int AF_INET = 2;
        private const int TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;

        private static readonly HashSet<string> browserNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome",
            "msedge",
            "firefox",
            "brave",
            "opera",
            "vivaldi",
            "chromium",
            "360chrome",
            "360se",
            "qqbrowser",
            "sogouexplorer",
            "ucbrowser",
        };

        private readonly GitHubMetaService metaService;
        private readonly Dictionary<int, string?> processNames = new();

        public BrowserBypassDetector(GitHubMetaService metaService)
        {
            this.metaService = metaService;
        }

        /// <summary>
        /// 检测到浏览器直连GitHub真实IP时返回结果，否则返回null
        /// </summary>
        /// <returns></returns>
        public BrowserBypassResult? Detect()
        {
            if (OperatingSystem.IsWindows() == false)
            {
                return null;
            }

            foreach (var row in ReadConnections())
            {
                if (row.State == 2 || row.RemoteAddr == 0)
                {
                    continue;
                }

                var port = (ushort)IPAddress.NetworkToHostOrder((short)(row.RemotePort & 0xFFFF));
                if (port != 443)
                {
                    continue;
                }

                var address = new IPAddress(BitConverter.GetBytes(row.RemoteAddr));
                if (IPAddress.IsLoopback(address) == true || this.metaService.IsGitHubAddress(address) == false)
                {
                    continue;
                }

                var processName = this.GetProcessName(row.OwningPid);
                if (processName != null && browserNames.Contains(processName) == true)
                {
                    return new BrowserBypassResult(processName, address.ToString());
                }
            }

            return null;
        }

        /// <summary>
        /// 读取当前TCP连接表
        /// </summary>
        private static List<MIB_TCPROW_OWNER_PID> ReadConnections()
        {
            var size = 0;
            var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
            if (result != ERROR_INSUFFICIENT_BUFFER || size <= 0)
            {
                return new List<MIB_TCPROW_OWNER_PID>();
            }

            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
                if (result != 0)
                {
                    return new List<MIB_TCPROW_OWNER_PID>();
                }

                var count = Marshal.ReadInt32(buffer);
                var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                var rows = new List<MIB_TCPROW_OWNER_PID>(count);
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(IntPtr.Add(buffer, 4 + i * rowSize));
                    rows.Add(row);
                }
                return rows;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// 获取进程名，结果缓存避免每次查询进程信息
        /// </summary>
        private string? GetProcessName(int pid)
        {
            if (this.processNames.TryGetValue(pid, out var cached) == true)
            {
                return cached;
            }

            string? name = null;
            try
            {
                using var process = Process.GetProcessById(pid);
                name = process.ProcessName;
            }
            catch (Exception)
            {
            }

            this.processNames[pid] = name;
            return name;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW_OWNER_PID
        {
            public uint State;
            public uint LocalAddr;
            public uint LocalPort;
            public uint RemoteAddr;
            public uint RemotePort;
            public int OwningPid;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);
    }
}
