using System;
using System.Security.Cryptography;
using System.Text;

namespace PeakRoomStatus
{
    /// <summary>
    /// 前端输入加密（无 TLS 时保护敏感表单字段）：
    /// 服务端生成 RSA-2048 密钥对，/api/crypto 下发公钥（n/e 与 PEM）；页面用纯 JS RSA-OAEP(SHA-256) 加密字段，
    /// 提交时加 "enc:" 前缀（base64 密文），服务端用私钥解密。可在管理员页面查看/复制公钥并重置密钥对。
    /// </summary>
    internal static class WebCrypto
    {
        private static readonly object Gate = new();
        private static RSA _rsa = RSA.Create(2048);
        private const string Prefix = "enc:";

        public static (string n, string e) PublicKey()
        {
            lock (Gate)
            {
                var p = _rsa.ExportParameters(false);
                return (Convert.ToBase64String(p.Modulus!), Convert.ToBase64String(p.Exponent!));
            }
        }

        public static string PublicKeyPem()
        {
            lock (Gate)
            {
                return ToPem(_rsa.ExportSubjectPublicKeyInfo());
            }
        }

        /// <summary>重置密钥对：旧的 enc: 密文全部失效，页面需重新获取公钥。</summary>
        public static (string n, string e) ResetKey()
        {
            lock (Gate)
            {
                try { _rsa.Dispose(); } catch { }
                _rsa = RSA.Create(2048);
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
                lock (Gate) dec = _rsa.Decrypt(data, RSAEncryptionPadding.OaepSHA256);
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
