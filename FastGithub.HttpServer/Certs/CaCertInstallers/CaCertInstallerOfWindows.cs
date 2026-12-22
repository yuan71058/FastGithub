using Microsoft.Extensions.Logging;
using System;
using System.Security.Cryptography.X509Certificates;

namespace FastGithub.HttpServer.Certs.CaCertInstallers
{
    sealed class CaCertInstallerOfWindows : ICaCertInstaller
    {
        private readonly ILogger<CaCertInstallerOfWindows> logger;

        public CaCertInstallerOfWindows(ILogger<CaCertInstallerOfWindows> logger)
        {
            this.logger = logger;
        }

        /// <summary>
        /// 是否支持
        /// </summary>
        /// <returns></returns>
        public bool IsSupported()
        {
            return OperatingSystem.IsWindows();
        }

        /// <summary>
        /// 安装ca证书
        /// 管理员写入本机受信任根；无管理员PAC降级模式退回到当前用户受信任根
        /// </summary>
        /// <param name="caCertFilePath">证书文件路径</param>
        public void Install(string caCertFilePath)
        {
            if (InstallToStore(caCertFilePath, StoreLocation.LocalMachine) == true)
            {
                return;
            }

            if (InstallToStore(caCertFilePath, StoreLocation.CurrentUser) == true)
            {
                this.logger.LogInformation("已将CA证书安装到当前用户的受信任根证书存储");
                return;
            }

            this.logger.LogWarning($"请手动安装CA证书{caCertFilePath}到“将所有的证书都放入下列存储”\\“受信任的根证书颁发机构”");
        }

        /// <summary>
        /// 写入指定证书存储
        /// </summary>
        /// <param name="caCertFilePath"></param>
        /// <param name="location"></param>
        /// <returns></returns>
        private static bool InstallToStore(string caCertFilePath, StoreLocation location)
        {
            try
            {
                using var store = new X509Store(StoreName.Root, location);
                store.Open(OpenFlags.ReadWrite);

                var caCert = new X509Certificate2(caCertFilePath);
                var subjectName = caCert.Subject[3..];
                foreach (var item in store.Certificates.Find(X509FindType.FindBySubjectName, subjectName, false))
                {
                    if (item.Thumbprint != caCert.Thumbprint)
                    {
                        store.Remove(item);
                    }
                }
                if (store.Certificates.Find(X509FindType.FindByThumbprint, caCert.Thumbprint, true).Count == 0)
                {
                    store.Add(caCert);
                }
                store.Close();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}