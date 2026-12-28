using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace PeakRoomStatus
{
    /// <summary>管理员密码（PBKDF2 存储）与管理会话（内存 token + Cookie）。</summary>
    internal static class AdminAuth
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<string, DateTime> Sessions = new();

        private sealed class AdminData
        {
            public string Salt { get; set; } = "";
            public string Hash { get; set; } = "";
            public int Iterations { get; set; } = 120000;
        }

        private static string FilePath
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_ADMIN_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "admin.json" : Path.Combine(dir, "admin.json");
                }
                catch { return "admin.json"; }
            }
        }

        private static AdminData? Load()
        {
            try
            {
                string path = FilePath;
                if (!File.Exists(path)) return null;
                var d = JsonSerializer.Deserialize<AdminData>(File.ReadAllText(path));
                if (d == null || string.IsNullOrEmpty(d.Salt) || string.IsNullOrEmpty(d.Hash)) return null;
                return d;
            }
            catch { return null; }
        }

        public static bool IsInitialized => Load() != null;

        public static bool Setup(string password)
        {
            lock (Gate)
            {
                if (IsInitialized) return false;
                byte[] salt = RandomNumberGenerator.GetBytes(16);
                const int iterations = 120000;
                byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
                var d = new AdminData
                {
                    Salt = Convert.ToBase64String(salt),
                    Hash = Convert.ToBase64String(hash),
                    Iterations = iterations
                };
                string path = FilePath;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(d));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return true;
            }
        }

        public static bool Verify(string password)
        {
            var d = Load();
            if (d == null) return false;
            try
            {
                byte[] salt = Convert.FromBase64String(d.Salt);
                byte[] expected = Convert.FromBase64String(d.Hash);
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Math.Max(1, d.Iterations), HashAlgorithmName.SHA256, expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch { return false; }
        }

        public static string CreateSession()
        {
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            lock (Gate)
            {
                PruneLocked();
                Sessions[token] = DateTime.UtcNow.AddDays(RoomSettings.AdminSessionDays);
            }
            return token;
        }

        public static bool ValidateSession(string? token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            lock (Gate)
            {
                PruneLocked();
                return Sessions.TryGetValue(token, out var exp) && exp > DateTime.UtcNow;
            }
        }

        public static void RemoveSession(string? token)
        {
            if (string.IsNullOrEmpty(token)) return;
            lock (Gate) Sessions.Remove(token);
        }

        private static void PruneLocked()
        {
            var now = DateTime.UtcNow;
            List<string>? dead = null;
            foreach (var kv in Sessions)
                if (kv.Value <= now) (dead ??= new List<string>()).Add(kv.Key);
            if (dead != null)
                foreach (var k in dead) Sessions.Remove(k);
        }
    }
}
