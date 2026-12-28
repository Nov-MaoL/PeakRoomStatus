using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;

namespace PeakRoomStatus
{
    /// <summary>
    /// PUN RPC 事件解析：event code 200，CustomData 是 Hashtable：
    /// 0=viewID，1=prefix，3=方法名（字符串；若走快捷索引则只有 5=byte），4=object[] 参数。
    /// </summary>
    internal sealed class PunRpcMessage
    {
        public string Method = "";
        public object[] Args = Array.Empty<object>();

        public static PunRpcMessage? TryParse(byte code, object? customData)
        {
            if (code != 200 || customData is not Hashtable ht) return null;
            string? method = ht.ContainsKey((byte)3) ? ht[(byte)3] as string : null;
            if (string.IsNullOrEmpty(method) && ht.ContainsKey((byte)5))
            {
                // 快捷索引：0..255 → PUN PhotonServerSettings.RpcList 里的方法名
                object? sv = ht[(byte)5];
                int idx = -1;
                try { if (sv != null) idx = Convert.ToInt32(sv); } catch { }
                if (idx >= 0) method = PeakRpcList.NameAt(idx);
            }
            if (string.IsNullOrEmpty(method)) return null;
            object[]? args = ht.ContainsKey((byte)4) ? ht[(byte)4] as object[] : null;
            return new PunRpcMessage { Method = method!, Args = args ?? Array.Empty<object>() };
        }
    }

    /// <summary>PEAK 的 RunSettingSyncData 反序列化结果（只解析头部与索引-值对）。</summary>
    internal sealed class RunSettingsInfo
    {
        public bool Ok;
        public bool IsCustom;
        public int Count;
        public List<(ushort Index, int Value)> Values = new();
    }

    /// <summary>PEAK 游戏侧数据映射/解析（难度层级、地图段、自定义 RunSettings 字节）。</summary>
    internal static class PeakGameData
    {
        /// <summary>PEAK Segment 枚举（0=Beach … 6=Void；地图进行中时 currentSegment 不含 Peak 偏移）。</summary>
        public static string SegmentName(int segment) => segment switch
        {
            0 => "Beach",
            1 => "Tropics",
            2 => "Alpine",
            3 => "Caldera",
            4 => "TheKiln",
            5 => "Peak",
            6 => "Void",
            _ => "Unknown"
        };

        /// <summary>
        /// 解析主机 RPC_SyncRunSettings 发来的字节：
        /// bool isCustomRun(1B) + ushort count(LE) + count × (ushort index(LE) + int value(LE))。
        /// 名称映射需要 PEAK 的 alphabetizedIndices（含全部物品名，不随游戏包携带），这里只解出是否自定义与原始索引值。
        /// </summary>
        public static RunSettingsInfo ParseRunSettings(byte[]? raw)
        {
            var info = new RunSettingsInfo();
            if (raw == null || raw.Length < 3) return info;
            info.IsCustom = raw[0] != 0;
            int count = raw[1] | (raw[2] << 8);
            int offset = 3;
            int avail = Math.Max(0, raw.Length - offset);
            int read = Math.Min(count, avail / 6);
            for (int i = 0; i < read; i++)
            {
                ushort idx = (ushort)(raw[offset] | (raw[offset + 1] << 8));
                int val = raw[offset + 2] | (raw[offset + 3] << 8) | (raw[offset + 4] << 16) | (raw[offset + 5] << 24);
                info.Values.Add((idx, val));
                offset += 6;
            }
            info.Count = count;
            info.Ok = read == count;
            return info;
        }

        /// <summary>模板用的人话描述；参数拿不到时返回空串（占位符不显示内容）。</summary>
        public static string RunSettingsText(bool hasRunSettings, bool isCustom)
            => !hasRunSettings ? "" : (isCustom ? "自定义" : "标准");

        public static string AscentText(bool hasAscent, int ascent)
            => hasAscent ? ascent.ToString() : "";

        /// <summary>难度名称（玩家常用叫法）：-1=菜鸟萌新，0=顶峰，1~8=天阶1~8；拿不到返回空串。</summary>
        public static string DifficultyText(bool hasAscent, int ascent)
        {
            if (!hasAscent) return "";
            if (ascent < 0) return "菜鸟萌新";
            if (ascent == 0) return "顶峰";
            return "天阶" + ascent;
        }
    }
}
