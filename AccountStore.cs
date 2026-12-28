using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace PeakRoomStatus
{
    internal sealed class SteamAccount
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string SessionFile { get; set; } = "";
        public string SteamId { get; set; } = "";
        public double Weight { get; set; } = 1;
        public int Priority { get; set; } = 10;   // 优先级模式：数字越低优先级越高
        public bool Enabled { get; set; } = true;
        public bool Primary { get; set; } = false;
    }

    internal sealed class AccountsConfig
    {
        public string Mode { get; set; } = "failover";   // failover(主备) | balance(负载均衡)
        public List<SteamAccount> Accounts { get; set; } = new();
    }

    /// <summary>
    /// 多 Steam 账号与负载模式配置（accounts.json，位于会话缓存同目录；`ROOMCHECK_ACCOUNTS_FILE` 可覆盖）。
    /// 首次启动时会把旧的单账号会话缓存（STEAM_SESSION_FILE）迁移为默认账号。
    /// </summary>
    internal static class AccountStore
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static AccountsConfig _cfg = new();

        public static string AccountsFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_ACCOUNTS_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "accounts.json" : Path.Combine(dir, "accounts.json");
                }
                catch { return "accounts.json"; }
            }
        }

        private static string BaseDir
        {
            get
            {
                try
                {
                    string? d = Path.GetDirectoryName(Path.GetFullPath(AccountsFile));
                    return string.IsNullOrEmpty(d) ? "." : d;
                }
                catch { return "."; }
            }
        }

        public static string NewSessionPath(string id) => Path.Combine(BaseDir, "accounts", id + ".json");

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = AccountsFile;
                if (File.Exists(path))
                {
                    var cfg = JsonSerializer.Deserialize<AccountsConfig>(File.ReadAllText(path));
                    if (cfg != null)
                    {
                        cfg.Accounts ??= new List<SteamAccount>();
                        if (cfg.Mode != "balance" && cfg.Mode != "priority") cfg.Mode = "failover";
                        _cfg = cfg;
                        if (_cfg.Accounts.Count > 0 && !_cfg.Accounts.Any(a => a.Primary))
                            _cfg.Accounts[0].Primary = true;
                        return;
                    }
                }
            }
            catch { }

            // 迁移旧单账号会话
            try
            {
                var cache = SteamAuthSession.LoadCache(CheckService.SessionFile);
                if (cache != null && !string.IsNullOrEmpty(cache.RefreshToken))
                {
                    string name = (cache.Account ?? "").Trim();
                    if (name.Length == 0) name = "default";
                    _cfg.Accounts.Add(new SteamAccount
                    {
                        Id = "default",
                        Name = name,
                        SessionFile = Path.GetFullPath(CheckService.SessionFile),
                        Weight = 1,
                        Enabled = true,
                        Primary = true
                    });
                    SaveLocked();
                }
            }
            catch { }
        }

        private static void SaveLocked()
        {
            try
            {
                string path = AccountsFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(_cfg, new JsonSerializerOptions { WriteIndented = true }));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) { Console.WriteLine("[accounts] 保存失败: " + ex.Message); }
        }

        private static SteamAccount Copy(SteamAccount a) => new()
        {
            Id = a.Id,
            Name = a.Name,
            SessionFile = a.SessionFile,
            SteamId = a.SteamId,
            Weight = a.Weight,
            Priority = a.Priority,
            Enabled = a.Enabled,
            Primary = a.Primary
        };

        public static AccountsConfig Snapshot()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                var list = new List<SteamAccount>();
                foreach (var a in _cfg.Accounts) list.Add(Copy(a));
                return new AccountsConfig { Mode = _cfg.Mode, Accounts = list };
            }
        }

        public static SteamAccount? FindByName(string name)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                    if (string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) return Copy(a);
                return null;
            }
        }

        public static SteamAccount? FindById(string id)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                    if (a.Id == id) return Copy(a);
                return null;
            }
        }

        /// <summary>登录成功后调用：按账号名找到或创建账号，返回账号（含 SessionFile）。</summary>
        public static SteamAccount RegisterLogin(string name)
        {
            name = (name ?? "").Trim();
            if (name.Length == 0) name = "default";
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                {
                    if (string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) return Copy(a);
                }
                string id = "acc_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
                var acc = new SteamAccount
                {
                    Id = id,
                    Name = name,
                    SessionFile = NewSessionPath(id),
                    Weight = 1,
                    Enabled = true,
                    Primary = _cfg.Accounts.Count == 0
                };
                _cfg.Accounts.Add(acc);
                SaveLocked();
                return Copy(acc);
            }
        }

        public static void SetSteamId(string id, string steamId)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                    if (a.Id == id) { a.SteamId = steamId; SaveLocked(); return; }
            }
        }

        public static void SetMode(string mode)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _cfg.Mode = mode == "balance" || mode == "priority" ? mode : "failover";
                SaveLocked();
            }
        }

        public static bool SetPriority(string id, int priority)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                    if (a.Id == id) { a.Priority = priority; SaveLocked(); return true; }
                return false;
            }
        }

        public static bool SetPrimary(string id)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                bool found = false;
                foreach (var a in _cfg.Accounts)
                    if (a.Id == id) found = true;
                if (!found) return false;
                foreach (var a in _cfg.Accounts) a.Primary = a.Id == id;
                SaveLocked();
                return true;
            }
        }

        public static bool SetWeight(string id, double weight)
        {
            if (weight <= 0 || double.IsNaN(weight) || double.IsInfinity(weight)) return false;
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                    if (a.Id == id) { a.Weight = weight; SaveLocked(); return true; }
                return false;
            }
        }

        public static bool SetEnabled(string id, bool enabled)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                foreach (var a in _cfg.Accounts)
                    if (a.Id == id) { a.Enabled = enabled; SaveLocked(); return true; }
                return false;
            }
        }

        /// <summary>移除账号并返回被移除的账号（调用方负责删会话文件/重置连接）。</summary>
        public static SteamAccount? Remove(string id)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                for (int i = 0; i < _cfg.Accounts.Count; i++)
                {
                    if (_cfg.Accounts[i].Id != id) continue;
                    var removed = Copy(_cfg.Accounts[i]);
                    _cfg.Accounts.RemoveAt(i);
                    if (removed.Primary && _cfg.Accounts.Count > 0) _cfg.Accounts[0].Primary = true;
                    SaveLocked();
                    return removed;
                }
                return null;
            }
        }
    }
}
