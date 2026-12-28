using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace PeakRoomStatus
{
    /// <summary>
    /// 可在 Web 管理页面配置的时间限制（持久化到 settings.json，位于会话缓存同目录；
    /// 环境变量作为默认值，`ROOMCHECK_SETTINGS_FILE` 可覆盖文件路径）。改动立即生效。
    /// </summary>
    internal static class RoomSettings
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static double _queueWaitSeconds;
        private static double _accountCooldownSeconds;
        private static double _groupMultiCooldownSeconds;
        private static double _deadCacheTtlSeconds;
        private static double _codeCacheTtlSeconds;
        private static double _adminSessionDays;
        private static double _checkConcurrency;
        private static double _prewarmRegions;

        private sealed class Data
        {
            public double? QueueWaitSeconds { get; set; }
            public double? AccountCooldownSeconds { get; set; }
            public double? GroupMultiCooldownSeconds { get; set; }
            public double? DeadCacheTtlSeconds { get; set; }
            public double? CodeCacheTtlSeconds { get; set; }
            public double? AdminSessionDays { get; set; }
            public double? CheckConcurrency { get; set; }
            public double? PrewarmRegions { get; set; }
        }

        public static string SettingsFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_SETTINGS_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "settings.json" : Path.Combine(dir, "settings.json");
                }
                catch { return "settings.json"; }
            }
        }

        private static double EnvNum(string name, double def)
        {
            string s = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0) return v;
            return def;
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            double qw = EnvNum("ROOMCHECK_QUEUE_WAIT_SECONDS", 30);
            double ac = EnvNum("ROOMCHECK_ACCOUNT_COOLDOWN_SECONDS", 30);
            double gm = EnvNum("ROOMCHECK_GROUP_MULTI_COOLDOWN_SECONDS", 0);
            double dc = EnvNum("ROOMCHECK_DEAD_TTL_SECONDS", 86400);
            double cc = EnvNum("ROOMCHECK_CODE_TTL_SECONDS", 86400);
            double ad = EnvNum("ROOMCHECK_ADMIN_SESSION_DAYS", 7);
            double conc = EnvNum("ROOMCHECK_CONCURRENCY", 3);
            if (conc < 1) conc = 1;
            double prewarm = EnvNum("ROOMCHECK_PREWARM", 1);   // 默认：启动后预热所有 Photon 区域
            try
            {
                string path = SettingsFile;
                if (File.Exists(path))
                {
                    var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(path));
                    if (d != null)
                    {
                        if (d.QueueWaitSeconds is double v1 && v1 > 0) qw = v1;
                        if (d.AccountCooldownSeconds is double v2 && v2 >= 0) ac = v2;
                        if (d.GroupMultiCooldownSeconds is double v3 && v3 >= 0) gm = v3;
                        if (d.DeadCacheTtlSeconds is double v4 && v4 > 0) dc = v4;
                        if (d.CodeCacheTtlSeconds is double v5 && v5 > 0) cc = v5;
                        if (d.AdminSessionDays is double v6 && v6 > 0) ad = v6;
                        if (d.CheckConcurrency is double v7 && v7 >= 1) conc = v7;
                        if (d.PrewarmRegions is double v8 && v8 >= 0) prewarm = v8;
                    }
                }
            }
            catch { }
            _queueWaitSeconds = qw;
            _accountCooldownSeconds = ac;
            _groupMultiCooldownSeconds = gm;
            _deadCacheTtlSeconds = dc;
            _codeCacheTtlSeconds = cc;
            _adminSessionDays = ad;
            _checkConcurrency = Math.Clamp(conc, 1, 50);
            _prewarmRegions = prewarm >= 0.5 ? 1 : 0;
        }

        public static double QueueWaitSeconds { get { lock (Gate) { EnsureLoadedLocked(); return _queueWaitSeconds; } } }
        public static double AccountCooldownSeconds { get { lock (Gate) { EnsureLoadedLocked(); return _accountCooldownSeconds; } } }
        public static double GroupMultiCooldownSeconds { get { lock (Gate) { EnsureLoadedLocked(); return _groupMultiCooldownSeconds; } } }
        public static double DeadCacheTtlSeconds { get { lock (Gate) { EnsureLoadedLocked(); return _deadCacheTtlSeconds; } } }
        public static double CodeCacheTtlSeconds { get { lock (Gate) { EnsureLoadedLocked(); return _codeCacheTtlSeconds; } } }
        public static double AdminSessionDays { get { lock (Gate) { EnsureLoadedLocked(); return _adminSessionDays; } } }
        public static int CheckConcurrency { get { lock (Gate) { EnsureLoadedLocked(); return (int)Math.Clamp(_checkConcurrency, 1, 50); } } }
        public static bool PrewarmRegions { get { lock (Gate) { EnsureLoadedLocked(); return _prewarmRegions >= 0.5; } } }

        /// <summary>Web 保存：全部字段更新并持久化（之后环境变量不再生效，以此文件为准）。</summary>
        public static bool Update(double queueWaitSeconds, double accountCooldownSeconds, double groupMultiCooldownSeconds,
            double deadCacheTtlSeconds, double codeCacheTtlSeconds, double adminSessionDays, double checkConcurrency = 3,
            double prewarmRegions = 1)
        {
            if (queueWaitSeconds <= 0 || accountCooldownSeconds < 0 || groupMultiCooldownSeconds < 0 ||
                deadCacheTtlSeconds <= 0 || codeCacheTtlSeconds <= 0 || adminSessionDays <= 0 ||
                checkConcurrency < 1)
                return false;

            lock (Gate)
            {
                EnsureLoadedLocked();
                _queueWaitSeconds = queueWaitSeconds;
                _accountCooldownSeconds = accountCooldownSeconds;
                _groupMultiCooldownSeconds = groupMultiCooldownSeconds;
                _deadCacheTtlSeconds = deadCacheTtlSeconds;
                _codeCacheTtlSeconds = codeCacheTtlSeconds;
                _adminSessionDays = adminSessionDays;
                _checkConcurrency = Math.Clamp(checkConcurrency, 1, 50);
                _prewarmRegions = prewarmRegions >= 0.5 ? 1 : 0;
                try
                {
                    var d = new Data
                    {
                        QueueWaitSeconds = _queueWaitSeconds,
                        AccountCooldownSeconds = _accountCooldownSeconds,
                        GroupMultiCooldownSeconds = _groupMultiCooldownSeconds,
                        DeadCacheTtlSeconds = _deadCacheTtlSeconds,
                        CodeCacheTtlSeconds = _codeCacheTtlSeconds,
                        AdminSessionDays = _adminSessionDays,
                        CheckConcurrency = _checkConcurrency,
                        PrewarmRegions = _prewarmRegions
                    };
                    string path = SettingsFile;
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex) { Console.WriteLine("[settings] 保存失败: " + ex.Message); return false; }
                return true;
            }
        }
    }
}
