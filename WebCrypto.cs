using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PeakRoomStatus
{
    /// <summary>
    /// 前端输入加密（无 TLS 时保护敏感表单字段）：
    /// 服务端生成 RSA-2048 密钥对，/api/crypto 下发公钥（n/e 与 PEM）；页面用纯 JS RSA-OAEP(SHA-256) 加密字段，
    /// 提交时加 "enc:" 前缀（base64 密文），服务端用私钥解密。可在管理员页面查看/复制公钥并重置密钥对。
    /// 私钥持久化到数据目录 webcrypto_key.pem（0600，ROOMCHECK_WEBCRYPTO_KEY_FILE 可覆盖）：
    /// 仅首次启动生成，之后重启保持不变；只有手动点「重置密钥」才重新生成。
    /// </summary>
    internal static class WebCrypto
    {
        private static readonly object Gate = new();
        private static RSA? _rsa;
        private const string Prefix = "enc:";

        private static string KeyFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_WEBCRYPTO_KEY_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "webcrypto_key.pem" : Path.Combine(dir, "webcrypto_key.pem");
                }
                catch { return "webcrypto_key.pem"; }
            }
        }

        private static void EnsureKeyLocked()
        {
            if (_rsa != null) return;
            try
            {
                string path = KeyFile;
                if (File.Exists(path))
                {
                    string pem = File.ReadAllText(path);
                    if (!string.IsNullOrWhiteSpace(pem))
                    {
                        var loaded = RSA.Create();
                        loaded.ImportFromPem(pem);
                        _rsa = loaded;
                        return;
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("[crypto] 读取密钥文件失败，将重新生成: " + ex.Message); }
            _rsa = RSA.Create(2048);
            SaveKeyLocked();
        }

        private static void SaveKeyLocked()
        {
            try
            {
                string path = KeyFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, _rsa!.ExportPkcs8PrivateKeyPem());
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine("[crypto] RSA 密钥已写入: " + Path.GetFullPath(path));
            }
            catch (Exception ex) { Console.WriteLine("[crypto] 保存密钥失败: " + ex.Message); }
        }

        public static (string n, string e) PublicKey()
        {
            lock (Gate)
            {
                EnsureKeyLocked();
                var p = _rsa!.ExportParameters(false);
                return (Convert.ToBase64String(p.Modulus!), Convert.ToBase64String(p.Exponent!));
            }
        }

        public static string PublicKeyPem()
        {
            lock (Gate)
            {
                EnsureKeyLocked();
                return ToPem(_rsa!.ExportSubjectPublicKeyInfo());
            }
        }

        /// <summary>重置密钥对：生成新密钥并持久化；旧的 enc: 密文全部失效，页面需重新获取公钥。</summary>
        public static (string n, string e) ResetKey()
        {
            lock (Gate)
            {
                try { _rsa?.Dispose(); } catch { }
                _rsa = RSA.Create(2048);
                SaveKeyLocked();
                var p = _rsa.ExportParameters(false);
                return (Convert.ToBase64String(p.Modulus!), Convert.ToBase64String(p.Exponent!));
            }
        }

        private static string ToPem(byte[] der)
        {
            string b64 = Convert.ToBase64String(der);
            var sb = new StringBuilder();
            sb.Append("-----BEGIN PUBLIC KEY-----\n");
            for (int i = 0; i < b64.Length; i += 64)
                sb.Append(b64, i, Math.Min(64, b64.Length - i)).Append('\n');
            sb.Append("-----END PUBLIC KEY-----");
            return sb.ToString();
        }

        /// <summary>解密 "enc:base64" 字段；不带前缀的原样返回（兼容脚本调用）。</summary>
        public static bool TryDecrypt(string? value, out string plain, out string error)
        {
            plain = value ?? "";
            error = "";
            if (!plain.StartsWith(Prefix, StringComparison.Ordinal)) return true;
            try
            {
                byte[] data = Convert.FromBase64String(plain.Substring(Prefix.Length));
                byte[] dec;
                lock (Gate)
                {
                    EnsureKeyLocked();
                    dec = _rsa!.Decrypt(data, RSAEncryptionPadding.OaepSHA256);
                }
                plain = Encoding.UTF8.GetString(dec);
                return true;
            }
            catch (Exception)
            {
                plain = "";
                error = "输入解密失败（可能是页面已过期，请刷新后重试）";
                return false;
            }
        }
    }
}
