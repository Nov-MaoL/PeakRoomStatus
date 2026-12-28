using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PeakRoomStatus
{
    /// <summary>
    /// API 访问密钥（MCP / 脚本调用用）：自动生成、持久化到会话缓存同目录 apikey.txt（0600，
    /// `ROOMCHECK_APIKEY_FILE` 可覆盖），管理员登录后可在页面查看/复制/重置。
    /// 请求头携带：`X-API-Key: &lt;key&gt;` 或 `Authorization: Bearer &lt;key&gt;`；不正确或缺失一律拒绝。
    /// </summary>
    internal static class ApiKeyStore
    {
        private static readonly object Gate = new();
        private static string _key = "";

        private static string KeyFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_APIKEY_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "apikey.txt" : Path.Combine(dir, "apikey.txt");
                }
                catch { return "apikey.txt"; }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_key.Length > 0) return;
            try
            {
                string path = KeyFile;
                if (File.Exists(path))
                {
                    string s = File.ReadAllText(path).Trim();
                    if (s.Length > 0) { _key = s; return; }
                }
            }
            catch { }
            _key = Generate();
            SaveLocked();
        }

        private static string Generate()
            => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        private static void SaveLocked()
        {
            try
            {
                string path = KeyFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, _key);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine("[apikey] 已写入密钥文件: " + Path.GetFullPath(path));
            }
            catch (Exception ex) { Console.WriteLine("[apikey] 保存失败: " + ex.Message); }
        }

        public static string Key
        {
            get { lock (Gate) { EnsureLoadedLocked(); return _key; } }
        }

        public static string Reset()
        {
            lock (Gate) { _key = Generate(); SaveLocked(); return _key; }
        }

        public static bool Validate(string? supplied)
        {
            if (string.IsNullOrEmpty(supplied)) return false;
            lock (Gate)
            {
                EnsureLoadedLocked();
                byte[] a = Encoding.UTF8.GetBytes(supplied);
                byte[] b = Encoding.UTF8.GetBytes(_key);
                return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
            }
        }

        /// <summary>从请求头读取密钥：X-API-Key 优先，其次 Authorization: Bearer xxx。</summary>
        public static string? Extract(HttpListenerRequest req)
        {
            string k = (req.Headers["X-API-Key"] ?? "").Trim();
            if (k.Length > 0) return k;
            string auth = (req.Headers["Authorization"] ?? "").Trim();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return auth.Substring(7).Trim();
            return null;
        }
    }
}
