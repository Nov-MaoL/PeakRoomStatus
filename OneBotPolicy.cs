using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace PeakRoomStatus
{
    /// <summary>
    /// OneBot 查询策略：
    /// - 同一群聊的多码查询冷却默认 0（不限）；可在 Web 配置或 ROOMCHECK_GROUP_MULTI_COOLDOWN_SECONDS 调整
    /// - 免排队 QQ 名单（持久化到会话缓存同目录 bypass_qq.json）：查询优先插队、无 30s 账号冷却、不受群聊多码限制
    /// </summary>
    internal static class OneBotPolicy
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static HashSet<long> _bypass = new();

        private static string BypassFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_BYPASS_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "bypass_qq.json" : Path.Combine(dir, "bypass_qq.json");
                }
                catch { return "bypass_qq.json"; }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = BypassFile;
                if (!File.Exists(path)) return;
                var arr = JsonSerializer.Deserialize<List<long>>(File.ReadAllText(path));
                if (arr != null) _bypass = new HashSet<long>(arr);
            }
            catch { }
        }

        private static void SaveLocked()
        {
            try
            {
                string path = BypassFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var list = new List<long>(_bypass);
                list.Sort();
                File.WriteAllText(path, JsonSerializer.Serialize(list));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) { Console.WriteLine("[policy] 保存免排队名单失败: " + ex.Message); }
        }

        public static bool IsBypass(long userId)
        {
            lock (Gate) { EnsureLoadedLocked(); return _bypass.Contains(userId); }
        }

        public static List<long> GetBypass()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                var l = new List<long>(_bypass);
                l.Sort();
                return l;
            }
        }

        public static bool AddBypass(long qq)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (!_bypass.Add(qq)) return false;
                SaveLocked();
                return true;
            }
        }

        public static bool RemoveBypass(long qq)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (!_bypass.Remove(qq)) return false;
                SaveLocked();
                return true;
            }
        }

        // ---------- 群聊多码查询冷却 ----------

        private static readonly object GroupGate = new();
        private static readonly Dictionary<long, long> GroupMultiLast = new(); // groupId -> 上次多码查询 TickCount64(ms)

        public static int GroupMultiCooldownSeconds => (int)Math.Max(0, Math.Round(RoomSettings.GroupMultiCooldownSeconds));

        /// <summary>只看是否还在冷却（不写入）。返回 false 时 retryAfterSeconds 为剩余秒数。</summary>
        public static bool CheckGroupMulti(long groupId, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            long cdMs = GroupMultiCooldownSeconds * 1000L;
            long now = Environment.TickCount64;
            lock (GroupGate)
            {
                if (GroupMultiLast.TryGetValue(groupId, out long last))
                {
                    long elapsed = now - last;
                    if (elapsed < cdMs)
                    {
                        retryAfterSeconds = (int)Math.Ceiling((cdMs - elapsed) / 1000.0);
                        return false;
                    }
                }
                return true;
            }
        }

        public static void MarkGroupMulti(long groupId)
        {
            lock (GroupGate)
            {
                long now = Environment.TickCount64;
                GroupMultiLast[groupId] = now;
                if (GroupMultiLast.Count > 2000)
                {
                    long cutoff = now - GroupMultiCooldownSeconds * 1000L;
                    var dead = new List<long>();
                    foreach (var kv in GroupMultiLast)
                        if (kv.Value < cutoff) dead.Add(kv.Key);
                    foreach (var k in dead) GroupMultiLast.Remove(k);
                }
            }
        }
    }
}
