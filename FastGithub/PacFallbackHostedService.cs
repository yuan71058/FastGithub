using FastGithub.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FastGithub
{
    /// <summary>
    /// 无管理员PAC降级模式后台服务
    /// 不加载WinDivert驱动，而是只修改当前用户的WinINet自动代理脚本（AutoConfigURL），
    /// 让浏览器和系统组件把GitHub域名交给本地HTTP代理端口
    /// </summary>
    sealed class PacFallbackHostedService : BackgroundService
    {
        private const string INTERNET_SETTINGS = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        private const string STATE_FILE = "pac-fallback.state";
        private readonly ILogger<PacFallbackHostedService> logger;
        private readonly int proxyPort;

        public PacFallbackHostedService(IOptions<FastGithubOptions> options, ILogger<PacFallbackHostedService> logger)
        {
            this.proxyPort = options.Value.HttpProxyPort;
            this.logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (WindowsRuntimeMode.PacFallback == false)
            {
                return;
            }

            try
            {
                this.Apply();
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                this.logger.LogWarning($"无管理员PAC降级模式启用失败：{ex.Message}");
            }
            finally
            {
                this.Restore();
            }
        }

        /// <summary>
        /// 设置当前用户PAC地址
        /// </summary>
        private void Apply()
        {
            var pacUrl = $"http://127.0.0.1:{GlobalListener.UiHttpPort}/proxy.pac";
            using var key = Registry.CurrentUser.OpenSubKey(INTERNET_SETTINGS, writable: true);
            if (key == null)
            {
                this.logger.LogWarning("未找到当前用户的Internet Settings，PAC降级模式未启用");
                return;
            }

            if (File.Exists(STATE_FILE) == false)
            {
                var autoConfig = key.GetValue("AutoConfigURL");
                var proxyEnable = key.GetValue("ProxyEnable");
                var lines = new[]
                {
                    $"autoSet={(autoConfig != null ? "1" : "0")}",
                    $"auto={autoConfig}",
                    $"proxySet={(proxyEnable != null ? "1" : "0")}",
                    $"proxy={proxyEnable}",
                };
                File.WriteAllLines(STATE_FILE, lines);
            }

            key.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            NotifySettingsChanged();
            this.logger.LogInformation($"已进入无管理员PAC降级模式：AutoConfigURL={pacUrl}，代理端口{this.proxyPort}");
        }

        /// <summary>
        /// 恢复原代理设置
        /// </summary>
        private void Restore()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(INTERNET_SETTINGS, writable: true);
                if (key == null)
                {
                    return;
                }

                if (File.Exists(STATE_FILE) == false)
                {
                    // 没有状态文件时只清理指向自己的PAC，避免误删用户其它设置
                    if (key.GetValue("AutoConfigURL") is string current &&
                        current.StartsWith($"http://127.0.0.1:{GlobalListener.UiHttpPort}/proxy.pac", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        key.DeleteValue("AutoConfigURL", false);
                    }
                    NotifySettingsChanged();
                    return;
                }

                var autoSet = false;
                var autoValue = string.Empty;
                var proxySet = false;
                var proxyValue = 0;
                foreach (var line in File.ReadAllLines(STATE_FILE))
                {
                    var index = line.IndexOf('=');
                    if (index <= 0)
                    {
                        continue;
                    }

                    var name = line[..index];
                    var value = line[(index + 1)..];
                    if (name == "autoSet")
                    {
                        autoSet = value == "1";
                    }
                    else if (name == "auto")
                    {
                        autoValue = value;
                    }
                    else if (name == "proxySet")
                    {
                        proxySet = value == "1";
                    }
                    else if (name == "proxy" && int.TryParse(value, out var parsed) == true)
                    {
                        proxyValue = parsed;
                    }
                }

                if (autoSet == true)
                {
                    key.SetValue("AutoConfigURL", autoValue, RegistryValueKind.String);
                }
                else
                {
                    key.DeleteValue("AutoConfigURL", false);
                }

                if (proxySet == true)
                {
                    key.SetValue("ProxyEnable", proxyValue, RegistryValueKind.DWord);
                }
                else
                {
                    key.DeleteValue("ProxyEnable", false);
                }

                File.Delete(STATE_FILE);
                NotifySettingsChanged();
                this.logger.LogInformation("已退出PAC降级模式并恢复原代理设置");
            }
            catch (Exception ex)
            {
                this.logger.LogWarning($"恢复PAC降级模式代理设置失败：{ex.Message}");
            }
        }

        private static void NotifySettingsChanged()
        {
            try
            {
                InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0); // INTERNET_OPTION_SETTINGS_CHANGED
                InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0); // INTERNET_OPTION_REFRESH
            }
            catch (Exception)
            {
            }
        }

        [DllImport("wininet.dll", SetLastError = true)]
        private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
    }
}