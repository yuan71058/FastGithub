using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ToolTipIcon = System.Windows.Forms.ToolTipIcon;

namespace FastGithub.UI
{
    /// <summary>
    /// 更新过程的反馈
    /// </summary>
    sealed class UpdateEventArgs : EventArgs
    {
        public UpdateEventArgs(string message, ToolTipIcon icon, bool isFinal)
        {
            this.Message = message;
            this.Icon = icon;
            this.IsFinal = isFinal;
        }

        public string Message { get; }

        public ToolTipIcon Icon { get; }

        public bool IsFinal { get; }
    }

    /// <summary>
    /// update-channel 清单结构
    /// </summary>
    sealed class UpdateManifest
    {
        [JsonProperty("app")]
        public string? App { get; set; }

        [JsonProperty("version")]
        public string? Version { get; set; }

        [JsonProperty("channel")]
        public string? Channel { get; set; }

        [JsonProperty("tag")]
        public string? Tag { get; set; }

        [JsonProperty("notes")]
        public string? Notes { get; set; }

        [JsonProperty("allowDowngrade")]
        public bool AllowDowngrade { get; set; }

        [JsonProperty("assets")]
        public List<UpdateAsset>? Assets { get; set; }
    }

    /// <summary>
    /// update-channel 清单里的资产
    /// </summary>
    sealed class UpdateAsset
    {
        [JsonProperty("name")]
        public string? Name { get; set; }

        [JsonProperty("platform")]
        public string? Platform { get; set; }

        [JsonProperty("variant")]
        public string? Variant { get; set; }

        [JsonProperty("size")]
        public long Size { get; set; }

        [JsonProperty("sha256")]
        public string? Sha256 { get; set; }

        [JsonProperty("url")]
        public string? Url { get; set; }
    }

    /// <summary>
    /// 已下载并解压好的升级计划
    /// </summary>
    sealed class UpdatePlan
    {
        public UpdatePlan(string version, string? notes, string zipPath, string sourceDirectory, string tempDirectory)
        {
            this.Version = version;
            this.Notes = notes ?? string.Empty;
            this.ZipPath = zipPath;
            this.SourceDirectory = sourceDirectory;
            this.TempDirectory = tempDirectory;
        }

        public string Version { get; }

        public string Notes { get; }

        public string ZipPath { get; }

        public string SourceDirectory { get; }

        public string TempDirectory { get; }
    }

    /// <summary>
    /// 一次检查更新的结果
    /// </summary>
    sealed class UpdateCheckResult
    {
        public bool Busy { get; set; }

        public bool Failed { get; set; }

        public bool HasUpdate { get; set; }

        public string? Version { get; set; }

        public string Message { get; set; } = string.Empty;

        public UpdatePlan? Plan { get; set; }
    }

    /// <summary>
    /// 基于 update-channel 清单的自动升级服务
    /// 清单固定地址、国内镜像回退、断点续传、大小与 SHA-256 校验、退出后由独立脚本替换并重启
    /// </summary>
    static class UpdateService
    {
        private const string AppId = "fastgithub";
        private const string UpdateChannelRaw = "https://raw.githubusercontent.com/yuan71058/update-channel/main/latest.json";
        private const string UpdateChannelRelease = "https://github.com/yuan71058/update-channel/releases/latest/download/latest.json";
        private const string UserAgent = "FastGithub.AutoUpdater/2.7";

        /// <summary>
        /// 与 update-channel 示例配置一致的国内镜像，只在 GitHub 域名上套用
        /// </summary>
        private static readonly string[] mirrors = new[]
        {
            "https://ghgo.de5.net",
            "https://gh-proxy.com",
            "https://www.gh-proxy.cn/github",
            "https://fastgit.cc",
            "https://gh.07150721.xyz",
            "https://gh.nxnow.top",
            "https://ghproxy.net"
        };

        private static readonly HashSet<string> githubHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "github.com",
            "raw.githubusercontent.com",
            "objects.githubusercontent.com",
            "codeload.github.com"
        };

        private static readonly object stateLock = new object();
        private static bool isRunning;

        /// <summary>
        /// 更新过程与结果反馈
        /// </summary>
        public static event EventHandler<UpdateEventArgs>? Reported;

        /// <summary>
        /// 是否有检查更新正在进行
        /// </summary>
        public static bool IsRunning
        {
            get
            {
                lock (stateLock)
                {
                    return isRunning;
                }
            }
        }

        static UpdateService()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                ServicePointManager.Expect100Continue = false;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 当前程序版本（取 InformationalVersion 中 '+' 前的部分）
        /// </summary>
        public static string CurrentVersion
        {
            get
            {
                var assembly = Assembly.GetExecutingAssembly();
                var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (string.IsNullOrWhiteSpace(informational) == false)
                {
                    var plus = informational!.IndexOf('+');
                    return (plus > 0 ? informational.Substring(0, plus) : informational).Trim();
                }
                var version = assembly.GetName().Version;
                return version == null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
            }
        }

        /// <summary>
        /// 检查清单、下载并校验升级包，成功时返回已解压好的升级计划；无新版本返回 HasUpdate=false
        /// </summary>
        public static async Task<UpdateCheckResult> CheckAndPrepareAsync()
        {
            lock (stateLock)
            {
                if (isRunning == true)
                {
                    return new UpdateCheckResult { Busy = true, Message = "正在检查更新，请稍候…" };
                }
                isRunning = true;
            }

            try
            {
                Report("正在检查更新…", ToolTipIcon.Info, false);
                var manifest = await FetchManifestAsync();
                var current = CurrentVersion;
                var latest = manifest.Version!.Trim();
                if (IsNewer(latest, current) == false)
                {
                    return new UpdateCheckResult
                    {
                        HasUpdate = false,
                        Version = latest,
                        Message = $"当前已是最新版本 v{current}（更新通道最新 v{latest}）。"
                    };
                }

                var asset = SelectAsset(manifest);
                Report($"发现新版本 v{latest}，正在下载升级包…", ToolTipIcon.Info, false);
                var zipPath = await DownloadAssetAsync(asset, latest);
                Report("升级包下载完成，正在解压校验…", ToolTipIcon.Info, false);
                var sourceDirectory = ExtractPackage(zipPath);
                var tempDirectory = Path.GetDirectoryName(sourceDirectory) ?? Path.GetDirectoryName(zipPath) ?? Path.GetTempPath();
                var plan = new UpdatePlan(latest, manifest.Notes, zipPath, sourceDirectory, tempDirectory);
                return new UpdateCheckResult
                {
                    HasUpdate = true,
                    Version = latest,
                    Message = $"发现新版本 v{latest}，升级包已下载并通过校验。",
                    Plan = plan
                };
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult
                {
                    Failed = true,
                    Message = $"检查更新失败：{ex.Message}"
                };
            }
            finally
            {
                lock (stateLock)
                {
                    isRunning = false;
                }
            }
        }

        /// <summary>
        /// 手动检查更新：直接使用 update-channel 清单，不再跳转浏览器
        /// </summary>
        public static async Task RunManualAsync(Window? owner)
        {
            var result = await CheckAndPrepareAsync();
            if (result.Busy == true)
            {
                ShowMessage(owner, result.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (result.Failed == true)
            {
                ShowMessage(owner, result.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (result.HasUpdate == false || result.Plan == null)
            {
                ShowMessage(owner, result.Message, "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var notes = string.IsNullOrWhiteSpace(result.Plan.Notes) ? string.Empty : $"\n\n更新说明：\n{result.Plan.Notes}";
            var message = $"发现新版本 v{result.Version}{notes}\n\n升级包已下载并通过 SHA-256 校验，是否立即重启并完成升级？";
            var answer = ShowMessage(owner, message, "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                Cleanup(result.Plan);
                return;
            }

            try
            {
                LaunchApplyScript(result.Plan);
                System.Windows.Application.Current?.Shutdown();
            }
            catch (Exception ex)
            {
                Cleanup(result.Plan);
                ShowMessage(owner, $"无法启动升级程序：{ex.Message}", "检查更新", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// 清理未应用的临时升级文件
        /// </summary>
        public static void Cleanup(UpdatePlan? plan)
        {
            if (plan == null)
            {
                return;
            }
            try
            {
                if (Directory.Exists(plan.TempDirectory))
                {
                    Directory.Delete(plan.TempDirectory, true);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 启动独立的升级脚本；脚本等待当前进程退出后替换程序文件并重新启动
        /// </summary>
        public static void LaunchApplyScript(UpdatePlan plan)
        {
            var targetDirectory = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            EnsureWritable(targetDirectory);

            var scriptPath = Path.Combine(plan.TempDirectory, "apply-update.ps1");
            var script = BuildApplyScript();
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));

            var arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
                $"-SourceDir \"{plan.SourceDirectory}\" -TargetDir \"{targetDirectory}\" -WaitPid {Process.GetCurrentProcess().Id}";
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = plan.TempDirectory
            };
            Process.Start(startInfo);
        }

        /// <summary>
        /// 把更新失败/过程信息写入日志
        /// </summary>
        public static void Log(string message)
        {
            try
            {
                var directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs");
                Directory.CreateDirectory(directory);
                var file = Path.Combine(directory, "update.log");
                File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        private static void Report(string message, ToolTipIcon icon, bool isFinal)
        {
            Reported?.Invoke(null, new UpdateEventArgs(message, icon, isFinal));
        }

        private static MessageBoxResult ShowMessage(Window? owner, string message, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            return owner == null
                ? MessageBox.Show(message, caption, button, icon)
                : MessageBox.Show(owner, message, caption, button, icon);
        }

        private static async Task<UpdateManifest> FetchManifestAsync()
        {
            var urls = new List<string>();
            var overridden = Environment.GetEnvironmentVariable("FASTGITHUB_UPDATE_MANIFEST_URL");
            if (string.IsNullOrWhiteSpace(overridden) == false)
            {
                urls.Add(overridden!.Trim());
            }
            else
            {
                urls.Add(UpdateChannelRaw);
                urls.Add(UpdateChannelRelease);
            }

            Exception? lastError = null;
            var deadline = DateTime.UtcNow.AddSeconds(35d);
            foreach (var url in urls)
            {
                foreach (var candidate in GetCandidates(url))
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }
                    var target = candidate;
                    if (target.IndexOf("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var unix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                        target += (target.IndexOf('?') >= 0 ? "&" : "?") + "t=" + unix;
                    }

                    try
                    {
                        var timeout = remaining < TimeSpan.FromSeconds(8d) ? remaining : TimeSpan.FromSeconds(8d);
                        using var cts = new CancellationTokenSource(timeout);
                        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
                        using var response = await http.GetAsync(target, cts.Token);
                        if (response.IsSuccessStatusCode == false)
                        {
                            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                        }

                        var json = await response.Content.ReadAsStringAsync();
                        var manifest = JsonConvert.DeserializeObject<UpdateManifest>(json);
                        if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version) || manifest.Assets == null)
                        {
                            throw new InvalidOperationException("清单缺少 version 或 assets");
                        }
                        if (string.IsNullOrWhiteSpace(manifest.App) == false &&
                            string.Equals(manifest.App, AppId, StringComparison.OrdinalIgnoreCase) == false)
                        {
                            throw new InvalidOperationException($"清单 app 为 {manifest.App}，不是 {AppId}");
                        }
                        return manifest;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                    }
                }
                if (DateTime.UtcNow >= deadline)
                {
                    break;
                }
            }

            throw new InvalidOperationException($"所有更新清单地址都失败：{lastError?.Message}");
        }

        private static UpdateAsset SelectAsset(UpdateManifest manifest)
        {
            var assets = new List<UpdateAsset>();
            foreach (var item in manifest.Assets!)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Name) || Path.GetFileName(item.Name!) != item.Name)
                {
                    throw new InvalidOperationException("清单中的资产缺少 name 或文件名非法");
                }
                if (string.IsNullOrWhiteSpace(item.Url) || Regex.IsMatch(item.Url!, "^https?://", RegexOptions.IgnoreCase) == false)
                {
                    throw new InvalidOperationException($"资产 {item.Name} 的 url 非法");
                }
                if (string.IsNullOrWhiteSpace(item.Sha256) || Regex.IsMatch(item.Sha256!.Trim(), "^[0-9a-fA-F]{64}$") == false)
                {
                    throw new InvalidOperationException($"资产 {item.Name} 的 sha256 缺失或格式非法");
                }
                if (item.Size <= 0)
                {
                    throw new InvalidOperationException($"资产 {item.Name} 的 size 非法");
                }
                item.Sha256 = item.Sha256!.Trim().ToUpperInvariant();
                assets.Add(item);
            }

            if (assets.Count == 0)
            {
                throw new InvalidOperationException("清单里没有可用的升级资产");
            }

            var chosen = assets.Where(item => NormalizePlatform(item.Platform) == "win-x64").ToList();
            if (chosen.Count == 0)
            {
                chosen = assets.Where(item => NormalizeName(item.Name!).Contains("win-x64")).ToList();
            }
            if (chosen.Count == 0)
            {
                chosen = assets.Where(item => NormalizePlatform(item.Platform) == "any").ToList();
            }
            if (chosen.Count == 0)
            {
                throw new InvalidOperationException("清单中没有适用于 win-x64 的升级包");
            }
            if (chosen.Count > 1)
            {
                throw new InvalidOperationException($"有 {chosen.Count} 个 win-x64 升级包并列匹配：{string.Join(", ", chosen.Select(item => item.Name))}");
            }
            return chosen[0];
        }

        private static async Task<string> DownloadAssetAsync(UpdateAsset asset, string version)
        {
            var directory = Path.Combine(Path.GetTempPath(), "FastGithubUpdate", "v" + SanitizeFileName(version));
            Directory.CreateDirectory(directory);

            var dest = Path.Combine(directory, asset.Name!);
            if (File.Exists(dest) && IsValidFile(dest, asset))
            {
                return dest;
            }
            if (File.Exists(dest))
            {
                File.Delete(dest);
            }

            var part = dest + ".part";
            Exception? lastError = null;
            foreach (var candidate in GetCandidates(asset.Url!))
            {
                try
                {
                    var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                    using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                    using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
                    request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                    if (have > 0)
                    {
                        request.Headers.Range = new RangeHeaderValue(have, null);
                    }

                    HttpResponseMessage response;
                    using (var headerCts = new CancellationTokenSource(TimeSpan.FromSeconds(25d)))
                    {
                        response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                    }

                    using (response)
                    {
                        if (response.IsSuccessStatusCode == false)
                        {
                            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                        }

                        var append = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                        if (have > 0 && append == false)
                        {
                            have = 0;
                        }

                        using (var stream = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                        using (var body = await response.Content.ReadAsStreamAsync())
                        using (var copyCts = new CancellationTokenSource(TimeSpan.FromMinutes(10d)))
                        {
                            await body.CopyToAsync(stream, 81920, copyCts.Token);
                        }
                    }

                    var length = new FileInfo(part).Length;
                    if (length != asset.Size)
                    {
                        TryDelete(part);
                        throw new InvalidOperationException($"升级包大小不匹配：期望 {asset.Size}，实际 {length}");
                    }

                    var hash = ComputeSha256(part);
                    if (string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase) == false)
                    {
                        TryDelete(part);
                        throw new InvalidOperationException($"升级包 SHA-256 不匹配：期望 {asset.Sha256}，实际 {hash}");
                    }

                    if (File.Exists(dest))
                    {
                        File.Delete(dest);
                    }
                    File.Move(part, dest);
                    return dest;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            throw new InvalidOperationException($"所有下载地址都失败：{lastError?.Message}");
        }

        private static string ExtractPackage(string zipPath)
        {
            var extractDirectory = Path.Combine(Path.GetDirectoryName(zipPath) ?? Path.GetTempPath(), "extract");
            if (Directory.Exists(extractDirectory))
            {
                Directory.Delete(extractDirectory, true);
            }
            Directory.CreateDirectory(extractDirectory);
            ZipFile.ExtractToDirectory(zipPath, extractDirectory);

            var uiExe = Directory.GetFiles(extractDirectory, "FastGithub.UI.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (uiExe == null)
            {
                throw new InvalidOperationException("升级包中未找到 FastGithub.UI.exe");
            }
            var sourceDirectory = Path.GetDirectoryName(uiExe);
            if (sourceDirectory == null || File.Exists(Path.Combine(sourceDirectory, "fastgithub.exe")) == false)
            {
                throw new InvalidOperationException("升级包中缺少 fastgithub.exe");
            }
            return sourceDirectory;
        }

        private static bool IsValidFile(string path, UpdateAsset asset)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length != asset.Size)
                {
                    return false;
                }
                return string.Equals(ComputeSha256(path), asset.Sha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string ComputeSha256(string path)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty).ToUpperInvariant();
        }

        private static void EnsureWritable(string directory)
        {
            var probe = Path.Combine(directory, ".fastgithub-update-test");
            try
            {
                File.WriteAllText(probe, "test");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"程序目录不可写：{directory}，请以管理员身份运行或手动覆盖升级包。{ex.Message}");
            }
            finally
            {
                TryDelete(probe);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        private static IEnumerable<string> GetCandidates(string url)
        {
            var uri = new Uri(url);
            if (githubHosts.Contains(uri.Host) == false)
            {
                yield return url;
                yield break;
            }

            var hostPath = Regex.Replace(url, "^https?://", string.Empty, RegexOptions.IgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mirror in mirrors)
            {
                var baseUrl = mirror.TrimEnd('/');
                if (url.StartsWith(baseUrl + "/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var first = baseUrl + "/" + url;
                if (seen.Add(first))
                {
                    yield return first;
                }
                var second = baseUrl + "/" + hostPath;
                if (seen.Add(second))
                {
                    yield return second;
                }
            }

            if (seen.Add(url))
            {
                yield return url;
            }
        }

        private static string NormalizePlatform(string? platform)
        {
            if (string.IsNullOrWhiteSpace(platform))
            {
                return string.Empty;
            }

            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "windows", "win" },
                { "win64", "win-x64" },
                { "win32", "win-x86" },
                { "amd64", "x64" },
                { "x86-64", "x64" },
                { "x86_64", "x64" },
                { "aarch64", "arm64" },
                { "darwin", "mac" },
                { "macos", "mac" },
                { "osx", "mac" }
            };

            var normalized = platform!.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
            var parts = normalized.Split(new[] { '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => aliases.TryGetValue(part, out var alias) ? alias : part);
            return string.Join("-", parts);
        }

        private static string NormalizeName(string name)
        {
            return Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        }

        private static bool IsNewer(string remote, string local)
        {
            var remoteVersion = ParseVersion(remote);
            var localVersion = ParseVersion(local);
            for (var i = 0; i < 4; i++)
            {
                if (remoteVersion[i] > localVersion[i])
                {
                    return true;
                }
                if (remoteVersion[i] < localVersion[i])
                {
                    return false;
                }
            }
            return false;
        }

        private static int[] ParseVersion(string? version)
        {
            var result = new int[4];
            if (string.IsNullOrWhiteSpace(version))
            {
                return result;
            }

            var text = version!.Trim().TrimStart('v', 'V');
            var cut = text.IndexOfAny(new[] { '-', '+' });
            if (cut >= 0)
            {
                text = text.Substring(0, cut);
            }
            var parts = text.Split('.');
            for (var i = 0; i < 4 && i < parts.Length; i++)
            {
                var digits = new string(parts[i].TakeWhile(char.IsDigit).ToArray());
                int.TryParse(digits, out result[i]);
            }
            return result;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(invalid, '_');
            }
            return name;
        }

        private static string BuildApplyScript()
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FastGithub.UI.UpdateApply.ps1");
            if (stream == null)
            {
                throw new InvalidOperationException("缺少升级脚本资源 UpdateApply.ps1");
            }
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            return reader.ReadToEnd();
        }
    }
}
