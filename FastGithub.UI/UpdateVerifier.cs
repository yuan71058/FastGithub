using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FastGithub.UI
{
    /// <summary>
    /// 升级包签名校验
    /// 发布目录中的SHA256SUMS.txt使用项目私钥签名生成SHA256SUMS.txt.sig，
    /// 这里内置对应公钥：先验签校验文件，再比对升级包SHA-256，全部通过才认为包可信
    /// </summary>
    public static class UpdateVerifier
    {
        private const string PUBLIC_KEY_XML = "<RSAKeyValue><Modulus>2FqcS9tKFe3QKA1rdYWogaTYJkI2JTiTg7SHRgTP2ILTjfd8u+cM+dZF0THlowHJO5n5C9z4Lzzz899yOTlxDjYAe2Rb88zJyn45hpyXLrJfxPkt/S1yC6QvyzMGvUBPbIPScqwCTL4vQKk6cemJInjpIowzG8G9E9OcbPf7WKQd1F+h2W07DyezD9tbbLLXVTa98sXkjXhXkkYwZ8CA4ZI3CK2ckmZDOgQ/L9RrGxxu5mP8yuNz7/d5rqyZkIB8dgOsH+dqNp+zM4CkvjdmgwvN9cDYAXFXNfSGTwAFaujj8tJNvC49vUXpQQatE9qkd9wPY4OI3JODz4cMIs9ePQ==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

        /// <summary>
        /// 校验升级包
        /// </summary>
        /// <param name="zipPath">升级包zip路径；同目录下需要有SHA256SUMS.txt与SHA256SUMS.txt.sig</param>
        /// <param name="message">结果说明</param>
        /// <returns></returns>
        public static bool VerifyPackage(string zipPath, out string message)
        {
            message = string.Empty;
            if (File.Exists(zipPath) == false)
            {
                message = $"升级包不存在：{zipPath}";
                return false;
            }

            var directory = Path.GetDirectoryName(zipPath) ?? string.Empty;
            var sumsPath = Path.Combine(directory, "SHA256SUMS.txt");
            var signaturePath = sumsPath + ".sig";
            if (File.Exists(sumsPath) == false || File.Exists(signaturePath) == false)
            {
                message = "未找到同目录下的 SHA256SUMS.txt 或 SHA256SUMS.txt.sig，无法完成签名校验。请从发布页同时下载这两个文件。";
                return false;
            }

            try
            {
                var sumsBytes = File.ReadAllBytes(sumsPath);
                var signatureBytes = Convert.FromBase64String(File.ReadAllText(signaturePath).Trim());
                using (var rsa = new RSACryptoServiceProvider())
                {
                    rsa.PersistKeyInCsp = false;
                    rsa.FromXmlString(PUBLIC_KEY_XML);
                    var validSignature = rsa.VerifyData(sumsBytes, CryptoConfig.MapNameToOID("SHA256"), signatureBytes);
                    if (validSignature == false)
                    {
                        message = "SHA256SUMS.txt 签名无效：校验文件可能被篡改，请勿使用该升级包。";
                        return false;
                    }
                }

                var fileName = Path.GetFileName(zipPath);
                var expectedHash = FindExpectedHash(Encoding.UTF8.GetString(sumsBytes), fileName);
                if (expectedHash == null)
                {
                    message = $"SHA256SUMS.txt 中没有找到 {fileName} 的校验值，无法确认该升级包是否来自官方发布。";
                    return false;
                }

                string actualHash;
                using (var sha256 = SHA256.Create())
                using (var stream = File.OpenRead(zipPath))
                {
                    actualHash = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
                }

                if (string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase) == false)
                {
                    message = $"升级包内容校验失败：{fileName} 的 SHA-256 与签名校验文件不一致。\r\n期望：{expectedHash}\r\n实际：{actualHash}";
                    return false;
                }

                message = $"校验通过：{fileName}\r\nSHA-256：{actualHash}\r\n校验文件签名有效，升级包与官方发布记录一致。";
                return true;
            }
            catch (Exception ex)
            {
                message = $"升级包校验异常：{ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 从校验文件内容中查找文件名对应的SHA-256
        /// 支持"hash  filename"与"hash *filename"两种常见格式
        /// </summary>
        /// <param name="content"></param>
        /// <param name="fileName"></param>
        /// <returns></returns>
        private static string? FindExpectedHash(string content, string fileName)
        {
            foreach (var rawLine in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                var index = line.IndexOf(' ');
                if (index <= 0)
                {
                    continue;
                }

                var hash = line.Substring(0, index).Trim();
                var name = line.Substring(index + 1).Trim().TrimStart('*');
                if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase) == true && hash.Length == 64)
                {
                    return hash;
                }
            }
            return null;
        }
    }
}