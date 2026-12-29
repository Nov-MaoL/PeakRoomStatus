using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PeakRoomStatus
{
    internal sealed class CachedCodeEntry
    {
        public string Code = "";
        public long Expiry;
        public long SenderId;
        public string SenderName = "";
        public long MessageId;
    }

    /// <summary>
    /// OneBot 群聊/私聊 24h 房间码缓存（持久化到数据目录 code_cache.json，重启 / WS 重连不丢）：
    /// 只存房间码 + 过期时间 + 发送者 QQ/昵称 + 消息 ID，不存聊天文本。
    /// </summary>
    internal static class OneBotCodeCache
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static readonly Dictionary<long, Dictionary<string, CachedCodeEntry>> Groups = new();
        private static readonly Dictionary<long, Dictionary<string, CachedCodeEntry>> Privates = new();

        public static string FilePath
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_CODE_CACHE_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "code_cache.json" : Path.Combine(dir, "code_cache.json");
                }
                catch { return "code_cache.json"; }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = FilePath;
                if (!File.Exists(path)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.TryGetProperty("groups", out var g)) LoadSection(g, Groups);
                if (root.TryGetProperty("privates", out var p)) LoadSection(p, Privates);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                PruneLocked(Groups, now);
                PruneLocked(Privates, now);
            }
            catch (Exception ex) { Console.WriteLine("[onebot] 读取房间码缓存失败: " + ex.Message); }
        }

        private static void LoadSection(JsonElement el, Dictionary<long, Dictionary<string, CachedCodeEntry>> dict)
        {
            if (el.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in el.EnumerateObject())
            {
                if (!long.TryParse(prop.Name, out long key)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                var map = new Dictionary<string, CachedCodeEntry>();
                foreach (var it in prop.Value.EnumerateArray())
                {
                    try
                    {
                        string code = it.TryGetProperty("code", out var ce) && ce.ValueKind == JsonValueKind.String ? ce.GetString() ?? "" : "";
                        if (code.Length == 0) continue;
                        var e = new CachedCodeEntry
                        {
                            Code = code,
                            Expiry = it.TryGetProperty("expiry", out var xe) && xe.ValueKind == JsonValueKind.Number ? xe.GetInt64() : 0,
                            SenderId = it.TryGetProperty("senderId", out var se) && se.ValueKind == JsonValueKind.Number ? se.GetInt64() : 0,
                            SenderName = it.TryGetProperty("senderName", out var sne) && sne.ValueKind == JsonValueKind.String ? sne.GetString() ?? "" : "",
                            MessageId = it.TryGetProperty("messageId", out var me) && me.ValueKind == JsonValueKind.Number ? me.GetInt64() : 0
                        };
                        if (e.Expiry > 0) map[code] = e;
                    }
                    catch { }
                }
                if (map.Count > 0) dict[key] = map;
            }
        }

        private sealed class EntryDto
        {
            public string code { get; set; } = "";
            public long expiry { get; set; }
            public long senderId { get; set; }
            public string senderName { get; set; } = "";
            public long messageId { get; set; }
        }

        private static void SaveLocked()
        {
            try
            {
                string path = FilePath;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var root = new Dictionary<string, object?>
                {
                    ["groups"] = Groups.ToDictionary(kv => kv.Key.ToString(),
                        kv => kv.Value.Values.Select(e => new EntryDto { code = e.Code, expiry = e.Expiry, senderId = e.SenderId, senderName = e.SenderName, messageId = e.MessageId }).ToList()),
                    ["privates"] = Privates.ToDictionary(kv => kv.Key.ToString(),
                        kv => kv.Value.Values.Select(e => new EntryDto { code = e.Code, expiry = e.Expiry, senderId = e.SenderId, senderName = e.SenderName, messageId = e.MessageId }).ToList())
                };
                File.WriteAllText(path, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) { Console.WriteLine("[onebot] 保存房间码缓存失败: " + ex.Message); }
        }

        /// <summary>缓存提取到的房间码：每个码独立 TTL 过期；同一码再次出现会刷新过期时间和发送者。</summary>
        public static void Cache(bool isGroup, long key, IEnumerable<string> codes, long senderId, string senderName, long messageId)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expiry = now + (long)Math.Max(1, RoomSettings.CodeCacheTtlSeconds);
            lock (Gate)
            {
                EnsureLoadedLocked();
                var dict = isGroup ? Groups : Privates;
                if (!dict.TryGetValue(key, out var map)) { map = new Dictionary<string, CachedCodeEntry>(); dict[key] = map; }
                foreach (var code in codes)
                    map[code] = new CachedCodeEntry { Code = code, Expiry = expiry, SenderId = senderId, SenderName = senderName, MessageId = messageId };
                PruneLocked(dict, now);
                SaveLocked();
            }
        }

        /// <summary>取出该群/私聊用户缓存的所有房间码（含发送者；已过期的顺手清掉）。</summary>
        public static List<CachedCodeEntry> Snapshot(bool isGroup, long key)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (Gate)
            {
                EnsureLoadedLocked();
                var dict = isGroup ? Groups : Privates;
                bool changed = PruneLocked(dict, now);
                if (changed) SaveLocked();
                if (!dict.TryGetValue(key, out var map) || map.Count == 0) return new List<CachedCodeEntry>();
                var list = new List<CachedCodeEntry>(map.Count);
                foreach (var e in map.Values)
                    list.Add(new CachedCodeEntry { Code = e.Code, Expiry = e.Expiry, SenderId = e.SenderId, SenderName = e.SenderName, MessageId = e.MessageId });
                return list;
            }
        }

        private static bool PruneLocked(Dictionary<long, Dictionary<string, CachedCodeEntry>> dict, long now)
        {
            bool changed = false;
            List<long>? emptyKeys = null;
            foreach (var kv in dict)
            {
                var expired = kv.Value.Where(p => p.Value.Expiry <= now).Select(p => p.Key).ToList();
                foreach (var c in expired) { kv.Value.Remove(c); changed = true; }
                if (kv.Value.Count == 0) (emptyKeys ??= new List<long>()).Add(kv.Key);
            }
            if (emptyKeys != null) { foreach (var k in emptyKeys) dict.Remove(k); changed = true; }
            return changed;
        }
    }
}
