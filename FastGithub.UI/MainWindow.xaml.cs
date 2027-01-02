using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Newtonsoft.Json;

namespace FastGithub.UI
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly System.Windows.Forms.NotifyIcon notifyIcon;
        private readonly DispatcherTimer autoRefreshTimer;
        private readonly DispatcherTimer autoUpdateTimer;
        private readonly DispatcherTimer browserBypassTimer;
        private readonly HttpClient browserBypassClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2d) };
        private DateTime lastBrowserBypassTipTime = DateTime.MinValue;
        private const string FASTGITHUB_UI = "FastGithub.UI";

        /// <summary>
        /// 检测浏览器是否绕过FastGithub直连GitHub真实IP的间隔
        /// </summary>
        private static readonly TimeSpan browserBypassInterval = TimeSpan.FromSeconds(10d);

        /// <summary>
        /// 浏览器直连提示的最小间隔，避免持续直连时反复弹气泡
        /// </summary>
        private static readonly TimeSpan browserBypassTipCooldown = TimeSpan.FromMinutes(5d);

        /// <summary>
        /// 启动后自动更新IP前的等待时间，留出后端加载驱动与首轮初始化的时间
        /// </summary>
        private static readonly TimeSpan startupRefreshDelay = TimeSpan.FromSeconds(15d);

        /// <summary>
        /// 启动后自动检查更新的等待时间
        /// </summary>
        private static readonly TimeSpan startupUpdateDelay = TimeSpan.FromSeconds(30d);

        /// <summary>
        /// 后台自动检查更新的间隔
        /// </summary>
        private static readonly TimeSpan autoUpdateInterval = TimeSpan.FromHours(12d);

        public MainWindow()
        {
            InitializeComponent();

            var upgrade = new System.Windows.Forms.MenuItem("检查更新(&U)");
            upgrade.Click += async (s, e) => await UpdateService.RunManualAsync(this);

            var refreshIp = new System.Windows.Forms.MenuItem("更新IP(&R)");
            refreshIp.Click += async (s, e) => await IpRefreshService.RunAsync();

            var settings = new System.Windows.Forms.MenuItem("设置(&S)");
            settings.Click += (s, e) =>
            {
                var settingsWindow = new SettingsWindow();
                settingsWindow.Owner = this.IsVisible ? this : null;
                settingsWindow.ShowDialog();
            };

            var exit = new System.Windows.Forms.MenuItem("关闭应用(&C)");
            exit.Click += (s, e) => this.Close();

            var version = this.GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0];
            this.Title = $"{FASTGITHUB_UI} v{version}";
            this.textBlockVersion.Text = $"{FASTGITHUB_UI} v{version}";
            this.notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Visible = true,
                Text = FASTGITHUB_UI,
                ContextMenu = new System.Windows.Forms.ContextMenu(new[] { refreshIp, upgrade, settings, exit }),
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath)
            };

            this.notifyIcon.MouseClick += (s, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    this.Show();
                    this.Activate();
                    this.WindowState = WindowState.Normal;
                }
            };

            // 托盘气泡会先判断设置里的开关，所以先把订阅挂上再触发任何刷新
            IpRefreshService.Reported += this.OnRefreshReported;
            UpdateService.Reported += this.OnUpdateReported;
            // ApplicationSettingsBase 的 PropertyChanged 是显式实现，必须转成接口再订阅
            ((INotifyPropertyChanged)Properties.Settings.Default).PropertyChanged += this.OnSettingChanged;

            this.autoRefreshTimer = new DispatcherTimer();
            this.autoRefreshTimer.Tick += async (s, e) => await this.OnAutoRefreshTickAsync();
            this.ResetAutoRefreshTimer();

            this.autoUpdateTimer = new DispatcherTimer();
            this.autoUpdateTimer.Tick += async (s, e) => await this.OnAutoUpdateTickAsync();
            this.ResetAutoUpdateTimer();

            this.browserBypassTimer = new DispatcherTimer { Interval = browserBypassInterval };
            this.browserBypassTimer.Tick += async (s, e) => await this.CheckBrowserBypassAsync();
            this.browserBypassTimer.Start();

            if (Properties.Settings.Default.StartMinimized)
            {
                this.Hide();
            }

            if (Properties.Settings.Default.AutoRefreshOnStart)
            {
                this.RunStartupRefreshAsync();
            }
        }

        /// <summary>
        /// 启动后延迟自动更新一次IP
        /// </summary>
        /// <returns></returns>
        private async void RunStartupRefreshAsync()
        {
            await Task.Delay(startupRefreshDelay);
            await IpRefreshService.RunAsync();
        }

        /// <summary>
        /// 自动更新间隔到点
        /// </summary>
        /// <returns></returns>
        private async Task OnAutoRefreshTickAsync()
        {
            // 手动刷新期间不叠加另一次刷新
            if (IpRefreshService.IsRunning == true)
            {
                return;
            }

            await IpRefreshService.RunAsync();
        }

        /// <summary>
        /// 按当前设置重建自动更新定时器
        /// </summary>
        private void ResetAutoRefreshTimer()
        {
            this.autoRefreshTimer.Stop();

            var hours = Properties.Settings.Default.AutoRefreshHours;
            if (hours <= 0)
            {
                return;
            }

            this.autoRefreshTimer.Interval = TimeSpan.FromHours(hours);
            this.autoRefreshTimer.Start();
        }

        /// <summary>
        /// 自动检查更新间隔到点
        /// </summary>
        private async Task OnAutoUpdateTickAsync()
        {
            if (Properties.Settings.Default.AutoUpdate == false)
            {
                this.autoUpdateTimer.Stop();
                return;
            }

            // 首次启动等待结束后切到固定间隔
            this.autoUpdateTimer.Interval = autoUpdateInterval;
            if (UpdateService.IsRunning == true)
            {
                return;
            }

            await this.RunAutoUpdateAsync();
        }

        /// <summary>
        /// 后台静默检查更新，发现新版本后自动下载、校验、替换并重启
        /// </summary>
        private async Task RunAutoUpdateAsync()
        {
            var result = await UpdateService.CheckAndPrepareAsync();
            if (result.Failed == true)
            {
                UpdateService.Log(result.Message);
                return;
            }
            if (result.HasUpdate == false || result.Plan == null)
            {
                return;
            }

            if (Properties.Settings.Default.ShowBalloon == true)
            {
                this.notifyIcon.ShowBalloonTip(3000, FASTGITHUB_UI, $"发现新版本 v{result.Version}，正在自动升级并重启…", System.Windows.Forms.ToolTipIcon.Info);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(1200d));
            try
            {
                UpdateService.LaunchApplyScript(result.Plan);
                System.Windows.Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                UpdateService.Log($"自动升级失败：{ex.Message}");
                UpdateService.Cleanup(result.Plan);
                this.ShowStatus($"自动升级失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 重建自动检查更新定时器
        /// </summary>
        private void ResetAutoUpdateTimer()
        {
            this.autoUpdateTimer.Stop();
            if (Properties.Settings.Default.AutoUpdate == false)
            {
                return;
            }

            this.autoUpdateTimer.Interval = startupUpdateDelay;
            this.autoUpdateTimer.Start();
        }

        /// <summary>
        /// 设置项变化时同步定时器
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void OnSettingChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Properties.Settings.Default.AutoRefreshHours))
            {
                this.Dispatcher.Invoke(new Action(this.ResetAutoRefreshTimer));
            }
            else if (e.PropertyName == nameof(Properties.Settings.Default.AutoUpdate))
            {
                this.Dispatcher.Invoke(new Action(this.ResetAutoUpdateTimer));
            }
        }

        /// <summary>
        /// 检测浏览器是否缓存了GitHub真实IP而绕过FastGithub直连，只提示不结束浏览器
        /// </summary>
        /// <returns></returns>
        private async Task CheckBrowserBypassAsync()
        {
            if (Properties.Settings.Default.BrowserBypassTip == false)
            {
                return;
            }

            try
            {
                var baseUri = await UiApi.GetBaseUriAsync();
                var json = await this.browserBypassClient.GetStringAsync($"{baseUri}/browserBypass");
                var info = JsonConvert.DeserializeObject<BrowserBypassInfo>(json);
                if (info == null || info.Bypass == false)
                {
                    return;
                }

                if (DateTime.Now - this.lastBrowserBypassTipTime < browserBypassTipCooldown)
                {
                    return;
                }

                this.lastBrowserBypassTipTime = DateTime.Now;
                var message = "检测到浏览器正在直连GitHub旧IP，如页面打不开请完全关闭并重新打开浏览器";
                this.ShowStatus(message);
                if (Properties.Settings.Default.ShowBalloon == true)
                {
                    this.notifyIcon.ShowBalloonTip(8000, FASTGITHUB_UI, message, System.Windows.Forms.ToolTipIcon.Warning);
                }
            }
            catch (Exception)
            {
            }
        }

        private sealed class BrowserBypassInfo
        {
            public bool Bypass { get; set; }

            public string Process { get; set; } = string.Empty;

            public string Address { get; set; } = string.Empty;
        }

        /// <summary>
        /// 更新过程反馈
        /// </summary>
        private void OnUpdateReported(object sender, UpdateEventArgs e)
        {
            this.ShowStatus(e.Message);
        }

        /// <summary>
        /// IP刷新的反馈统一显示在状态栏，必要时弹托盘气泡
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void OnRefreshReported(object sender, IpRefreshEventArgs e)
        {
            this.ShowStatus(e.Message);

            if (e.IsFinal == true && Properties.Settings.Default.ShowBalloon == true)
            {
                this.notifyIcon.ShowBalloonTip(5000, FASTGITHUB_UI, e.Message, e.Icon);
            }
        }

        /// <summary>
        /// 在主窗口底部显示状态
        /// </summary>
        /// <param name="message"></param>
        private void ShowStatus(string message)
        {
            var text = $"{DateTime.Now:HH:mm:ss} {message}";
            this.Dispatcher.Invoke(new Action(() =>
            {
                this.textBlockStatus.Text = text;
                this.borderStatus.Visibility = Visibility.Visible;
            }));
        }

        /// <summary>
        /// 拦截最小化事件
        /// </summary>
        /// <param name="e"></param>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwndSource = (HwndSource)PresentationSource.FromVisual(this);
            hwndSource.AddHook(WndProc);

            IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
            {
                const int WM_SYSCOMMAND = 0x112;
                const int SC_MINIMIZE = 0xf020;
                const int SC_CLOSE = 0xf060;

                if (msg == WM_SYSCOMMAND)
                {
                    if (wParam.ToInt32() == SC_MINIMIZE || wParam.ToInt32() == SC_CLOSE)
                    {
                        this.Hide();
                        handled = true;
                    }
                }
                return IntPtr.Zero;
            }
        }

        /// <summary>
        /// 关闭时
        /// </summary>
        /// <param name="e"></param>
        protected override void OnClosed(EventArgs e)
        {
            this.autoRefreshTimer.Stop();
            this.autoUpdateTimer.Stop();
            this.browserBypassTimer.Stop();
            this.browserBypassClient.Dispose();
            IpRefreshService.Reported -= this.OnRefreshReported;
            UpdateService.Reported -= this.OnUpdateReported;
            ((INotifyPropertyChanged)Properties.Settings.Default).PropertyChanged -= this.OnSettingChanged;
            this.notifyIcon.Icon = null;
            this.notifyIcon.Dispose();
            base.OnClosed(e);
        }
    }
}
