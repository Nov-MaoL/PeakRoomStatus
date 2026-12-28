using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PeakRoomStatus
{
    internal sealed class MapRotationEntry
    {
        public int[] Biomes = Array.Empty<int>();
        public string[] Variants = Array.Empty<string>();
        public bool[] TombOpen = Array.Empty<bool>();
    }

    /// <summary>
    /// 地图轮替表：数据来自 PeakAMap mod（MIT, snowybunny）的 map_rotation(shortened)-3.2.0.txt，
    /// 每行对应一个场景 Level_i（顺序与 PEAK MapBaker.ScenePaths 一致）：
    ///   biomeTypes | variantNames | openTombFlags
    /// 例如 Level_145 → 0,7,2,3|RedBeach,Default,Default,None|False,False,False,False
    /// </summary>
    internal static class MapRotationTable
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static readonly Dictionary<int, MapRotationEntry> ByIndex = new();

        public static string FilePath
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_MAP_ROTATION_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    if (!string.IsNullOrEmpty(dir))
                    {
                        string p = Path.Combine(dir, "map_rotation.txt");
                        if (File.Exists(p)) return p;
                    }
                }
                catch { }
                return Path.Combine(AppContext.BaseDirectory, "map_rotation.txt");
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
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line == "null") continue;
                    string[] parts = line.Split('|');
                    if (parts.Length < 2) continue;
                    string[] biomeParts = parts[0].Split(',');
                    var biomes = new List<int>();
                    foreach (var bp in biomeParts)
                        if (int.TryParse(bp.Trim(), out int b)) biomes.Add(b);
                    string[] variants = parts[1].Split(',').Select(v => v.Trim()).ToArray();
                    bool[] tomb = new bool[variants.Length];
                    if (parts.Length >= 3)
                    {
                        string[] tombParts = parts[2].Split(',');
                        for (int k = 0; k < tombParts.Length && k < tomb.Length; k++)
                            tomb[k] = tombParts[k].Trim().Equals("True", StringComparison.OrdinalIgnoreCase);
                    }
                    ByIndex[i] = new MapRotationEntry
                    {
                        Biomes = biomes.ToArray(),
                        Variants = variants,
                        TombOpen = tomb
                    };
                }
            }
            catch { }
        }

        /// <summary>按场景名（Level_N）查轮替条目；不是 Level_N 或没有数据返回 null。</summary>
        public static MapRotationEntry? Lookup(string? sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return null;
            string s = sceneName!.Trim();
            if (!s.StartsWith("Level_", StringComparison.OrdinalIgnoreCase)) return null;
            if (!int.TryParse(s.AsSpan(6), out int idx)) return null;
            lock (Gate)
            {
                EnsureLoadedLocked();
                return ByIndex.TryGetValue(idx, out var e) ? e : null;
            }
        }

        public static int IndexOfScene(string? sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return -1;
            string s = sceneName!.Trim();
            if (!s.StartsWith("Level_", StringComparison.OrdinalIgnoreCase)) return -1;
            return int.TryParse(s.AsSpan(6), out int idx) ? idx : -1;
        }

        /// <summary>PEAK Biome.BiomeType 枚举值 → 英文名（官方本地化键同名）。</summary>
        public static string BiomeName(int biome) => biome switch
        {
            0 => "Shore",
            1 => "Tropics",
            2 => "Alpine",
            3 => "Volcano",
            4 => "Biome4",     // 枚举未使用
            5 => "Peak",
            6 => "Mesa",
            7 => "Roots",
            8 => "Swamp",
            9 => "Temple",
            10 => "Grasslands",
            11 => "Ocean",
            12 => "Skyblock",
            13 => "Hell",
            14 => "Heaven",
            15 => "Mars",
            16 => "Wisconsin",
            17 => "Void",
            _ => "Biome" + biome
        };
    }
}
