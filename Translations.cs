using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PeakRoomStatus
{
    /// <summary>
    /// 英文参数的人工翻译表（key=英文原文 → 译文），持久化到会话缓存同目录 translations.json；
    /// 用于回复模板里的 {map} / {scene} / {difficulty} 等占位符。
    /// </summary>
    internal static class Translations
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);

        // 官方简体中文翻译（取自游戏 Localized_Text 本地化表；玩家可在网页翻译栏覆盖/清空）
        private static readonly Dictionary<string, string> Defaults = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Shore"] = "海岸",
            ["Beach"] = "海岸",
            ["Tropics"] = "雨林",
            ["Alpine"] = "雪山",
            ["Caldera"] = "火山",
            ["Volcano"] = "火山",
            ["TheKiln"] = "熔炉",
            ["The Kiln"] = "熔炉",
            ["Peak"] = "顶峰",
            ["Void"] = "天底",
            ["NADIR"] = "天底",
            ["Mesa"] = "方山",
            ["Roots"] = "森蕈",
            ["Airport"] = "机场",
        };

        public static string FilePath
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_TRANSLATIONS_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "translations.json" : Path.Combine(dir, "translations.json");
                }
                catch { return "translations.json"; }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            foreach (var kv in Defaults) Map[kv.Key] = kv.Value;
            try
            {
                string path = FilePath;
                if (!File.Exists(path)) return;
                var d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (d == null) return;
                foreach (var kv in d)
                    if (!string.IsNullOrWhiteSpace(kv.Key)) Map[kv.Key.Trim()] = kv.Value ?? "";
            }
            catch { }
        }

        /// <summary>翻译一个参数值：先整体匹配，再按空格分词逐词匹配（用于 "Ascent 3" 这类）。值留空 = 不显示翻译（用原文）。</summary>
        public static string Translate(string? value)
        {
            if (string.IsNullOrEmpty(value)) return value ?? "";
            lock (Gate)
            {
                EnsureLoadedLocked();
                if (Map.TryGetValue(value, out var whole)) return string.IsNullOrEmpty(whole) ? value : whole;
                if (value.IndexOf(' ') < 0) return value;
                var parts = value.Split(' ');
                bool changed = false;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (Map.TryGetValue(parts[i], out var w))
                    {
                        if (string.IsNullOrEmpty(w)) continue;
                        parts[i] = w;
                        changed = true;
                    }
                }
                return changed ? string.Join(" ", parts) : value;
            }
        }

        /// <summary>翻译值为空 = 在 {biomes} 等列表里隐藏该项。</summary>
        public static bool IsHidden(string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            lock (Gate)
            {
                EnsureLoadedLocked();
                return Map.TryGetValue(value, out var t) && string.IsNullOrEmpty(t);
            }
        }

        public static Dictionary<string, string> Snapshot()
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                return new Dictionary<string, string>(Map, StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>导出成可编辑文本：每行 key=value。</summary>
        public static string ToText()
        {
            var snap = Snapshot();
            var sb = new StringBuilder();
            foreach (var kv in snap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append(kv.Key).Append('=').Append(kv.Value.Replace("\n", "\\n")).Append('\n');
            return sb.ToString();
        }

        /// <summary>从文本更新：每行 key=value（# 开头为注释）。</summary>
        public static bool UpdateFromText(string text)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line[..eq].Trim();
                string v = line[(eq + 1)..].Trim().Replace("\\n", "\n");
                if (k.Length == 0) continue;
                dict[k] = v;
            }
            lock (Gate)
            {
                EnsureLoadedLocked();
                Map.Clear();
                foreach (var kv in Defaults) Map[kv.Key] = kv.Value;
                foreach (var kv in dict) Map[kv.Key] = kv.Value;
                try
                {
                    string path = FilePath;
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex) { Console.WriteLine("[translations] 保存失败: " + ex.Message); return false; }
                return true;
            }
        }
    }
}
