using System;
using System.IO;
using System.Text.Json;

namespace PeakRoomStatus
{
    /// <summary>MCP 服务开关：默认开启，状态持久化到会话缓存同目录的 mcp.json。</summary>
    internal static class McpSettings
    {
        private static readonly object Gate = new();
        private static bool _loaded;
        private static bool _enabled = true;

        private static string FilePath
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ROOMCHECK_MCP_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile));
                    return string.IsNullOrEmpty(dir) ? "mcp.json" : Path.Combine(dir, "mcp.json");
                }
                catch { return "mcp.json"; }
            }
        }

        private static void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                string path = FilePath;
                if (!File.Exists(path)) { _enabled = true; return; }
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("enabled", out var v)
                    && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                {
                    _enabled = v.GetBoolean();
                }
            }
            catch { _enabled = true; }
        }

        public static bool Enabled
        {
            get { lock (Gate) { EnsureLoadedLocked(); return _enabled; } }
        }

        public static void SetEnabled(bool enabled)
        {
            lock (Gate)
            {
                EnsureLoadedLocked();
                _enabled = enabled;
                try
                {
                    string path = FilePath;
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var cfg = new { enabled };
                    File.WriteAllText(path, JsonSerializer.Serialize(cfg));
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    Console.WriteLine($"[mcp] 服务已{(enabled ? "开启" : "关闭")}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[mcp] 保存开关失败: " + ex.Message);
                }
            }
        }
    }
}
