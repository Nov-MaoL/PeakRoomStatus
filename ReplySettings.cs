using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PeakRoomStatus
{
    /// <summary>
    /// OneBot 回复语句模板（Web 管理页面可配置；持久化到会话缓存同目录 replies.json，
    /// `ROOMCHECK_REPLY_FILE` 可覆盖）。
    /// 占位符：{code} 房间码；{playersText} 人数（如 "2人" / "人数未知"）；
    /// {count} 活跃房间数；{cooldown} 冷却时长描述；{retry} 剩余秒数。
    /// </summary>
    internal static class ReplySettings
    {
        private static readonly object Gate = new();
        private static bool _loaded;

        private static string _singleAlive = "{reply}{at}\n{hostName} 在线:{PlayerNumber} {difficulty}\n{biomes} \n当前:{scene}{map}\n玩家:{playerNames}";
        private static string _singleDead = "{reply}房间已离线或不存在";
        private static string _activeHeader = "{reply}{at}\n当前活跃房间:";
        private static string _activeLine = "{hostName} {code} {PlayerNumber} {difficulty}";
        private static string _noActive = "{reply}当前没有活跃房间（未找到房间码）";
        private static string _accountCooldown = "{reply}同账号每 {cooldown} 只能查询一次，请 {retry} 秒后再试";
        private static string _groupCooldown = "{reply}{at}\n本群多码查询每 {cooldown} 只能查询一次，请 {retry} 秒后再试";
        private static string _overload = "{reply}{at}\n当前服务拥堵,请稍后重试";
        private static string _playersUnknown = "人数未知";

        private sealed class Data
        {
            public string? SingleAlive { get; set; }
            public string? SingleDead { get; set; }
            public string? ActiveHeader { get; set; }
            public string? ActiveLine { get; set; }
            public string? NoActive { get; set; }
            public string? AccountCooldown { get; set; }
            public string? GroupCooldown { get; set; }
            public string? Overload { get; set; }
            public string? PlayersUnknown { get; set; }
        }

        public static string RepliesFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_REPLY_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "replies.json" : Path.Combine(dir, "replies.json");
                }
                catch { return "replies.json"; }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = RepliesFile;
                if (!File.Exists(path)) return;
                var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(path));
                if (d == null) return;
                if (d.SingleAlive != null) _singleAlive = d.SingleAlive;
                if (d.SingleDead != null) _singleDead = d.SingleDead;
                if (d.ActiveHeader != null) _activeHeader = d.ActiveHeader;
                if (d.ActiveLine != null) _activeLine = d.ActiveLine;
                if (d.NoActive != null) _noActive = d.NoActive;
                if (d.AccountCooldown != null) _accountCooldown = d.AccountCooldown;
                if (d.GroupCooldown != null) _groupCooldown = d.GroupCooldown;
                if (d.Overload != null) _overload = d.Overload;
                if (d.PlayersUnknown != null) _playersUnknown = d.PlayersUnknown;

                // 旧版 replies.json 没有把默认的引用/@ 写进模板：读入时自动补上 {reply}{at}\n（与旧行为一致）
                _singleAlive = MigrateLegacyPrefix(_singleAlive);
                _singleDead = MigrateLegacyPrefix(_singleDead);
                _activeHeader = MigrateLegacyPrefix(_activeHeader);
                _noActive = MigrateLegacyPrefix(_noActive);
                _accountCooldown = MigrateLegacyPrefix(_accountCooldown);
                _groupCooldown = MigrateLegacyPrefix(_groupCooldown);
                _overload = MigrateLegacyPrefix(_overload);
            }
            catch { }
        }

        private static string MigrateLegacyPrefix(string v)
        {
            if (string.IsNullOrEmpty(v)) return v;
            if (v.Contains("{reply}", StringComparison.OrdinalIgnoreCase) || v.Contains("{at", StringComparison.OrdinalIgnoreCase))
                return v;
            return "{reply}{at}\n" + v;
        }

        public static string SingleAlive { get { lock (Gate) { EnsureLoadedLocked(); return _singleAlive; } } }
        public static string SingleDead { get { lock (Gate) { EnsureLoadedLocked(); return _singleDead; } } }
        public static string ActiveHeader { get { lock (Gate) { EnsureLoadedLocked(); return _activeHeader; } } }
        public static string ActiveLine { get { lock (Gate) { EnsureLoadedLocked(); return _activeLine; } } }
        public static string NoActive { get { lock (Gate) { EnsureLoadedLocked(); return _noActive; } } }
        public static string AccountCooldown { get { lock (Gate) { EnsureLoadedLocked(); return _accountCooldown; } } }
        public static string GroupCooldown { get { lock (Gate) { EnsureLoadedLocked(); return _groupCooldown; } } }
        public static string Overload { get { lock (Gate) { EnsureLoadedLocked(); return _overload; } } }
        public static string PlayersUnknown { get { lock (Gate) { EnsureLoadedLocked(); return _playersUnknown; } } }

        public static bool Update(string singleAlive, string singleDead, string activeHeader, string activeLine,
            string noActive, string accountCooldown, string groupCooldown, string overload, string playersUnknown)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _singleAlive = singleAlive;
                _singleDead = singleDead;
                _activeHeader = activeHeader;
                _activeLine = activeLine;
                _noActive = noActive;
                _accountCooldown = accountCooldown;
                _groupCooldown = groupCooldown;
                _overload = overload;
                _playersUnknown = playersUnknown;
                try
                {
                    var d = new Data
                    {
                        SingleAlive = _singleAlive,
                        SingleDead = _singleDead,
                        ActiveHeader = _activeHeader,
                        ActiveLine = _activeLine,
                        NoActive = _noActive,
                        AccountCooldown = _accountCooldown,
                        GroupCooldown = _groupCooldown,
                        Overload = _overload,
                        PlayersUnknown = _playersUnknown
                    };
                    string path = RepliesFile;
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex) { Console.WriteLine("[replies] 保存失败: " + ex.Message); return false; }
                return true;
            }
        }

        // 没传值/拿不到参数的占位符一律删掉（{reply}、{at}、{at:QQ} 是消息段标记，保留给发送阶段处理）
        private static readonly Regex UnresolvedPlaceholder =
            new(@"\{(?!reply(?::\d+)?\}|\s*at(?::\d+)?\})[A-Za-z_][A-Za-z0-9_:\-]*\}", RegexOptions.Compiled);

        /// <summary>
        /// 把 {key} 替换成 value；参数成对传入：key1, value1, key2, value2 …
        /// 支持 {newline}/{nl} 以及 \n、\t、\r 转义（模板里可以写真实换行，也可以写 \n）。
        /// 没有提供值的占位符不显示（替换为空）。
        /// </summary>
        public static string Format(string template, params string[] kv)
        {
            string s = (template ?? "").Replace("{newline}", "\n").Replace("{nl}", "\n");
            for (int i = 0; i + 1 < kv.Length; i += 2)
                s = s.Replace("{" + kv[i] + "}", kv[i + 1] ?? "");
            s = UnresolvedPlaceholder.Replace(s, "");
            s = s.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\r", "\r");
            return s;
        }
    }
}
