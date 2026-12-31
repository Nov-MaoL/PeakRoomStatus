using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PeakRoomStatus
{
    /// <summary>
    /// 下游 AI WebSocket 双向桥（本程序作为客户端连接下游 AI 的 ws 地址）：
    ///   - 出：群聊被 @ 且消息里没有合规房间码（含 @ 后无内容/只有空格）时，把完整 OneBot 事件 JSON 原样转发给 AI
    ///   - 入：AI 可发送 OneBot 11 动作 JSON（{"action":"send_group_msg","params":{...},"echo":...}），
    ///         本程序通过当前活跃的 OneBot 连接执行，并把 OneBot 响应（echo 换成 AI 的 echo）返回给 AI
    /// 配置：数据目录 ai.config.json（url/token；url 为空 = 停用），或环境变量 AI_WS_URL / AI_ACCESS_TOKEN
    /// </summary>
    internal static class AiBridge
    {
        private static readonly object Gate = new();
        private static CancellationTokenSource? _cts;
        private static ClientWebSocket? _ws;
        private static readonly SemaphoreSlim SendLock = new(1, 1);
        private static volatile string _url = "";
        private static volatile string _token = "";
        private static volatile bool _connected;
        private static volatile string _lastError = "";

        public static bool IsConnected => _connected;

        public static void StartIfConfigured()
        {
            lock (Gate)
            {
                LoadConfig(out string url, out string token);
                _url = url;
                _token = token;
                RestartLocked();
            }
            if (_url.Length > 0) Console.WriteLine("[ai] 下游 AI WebSocket 已配置: " + _url);
        }

        public static void UpdateConfig(string url, string? token, bool clearToken = false)
        {
            url = (url ?? "").Trim();
            lock (Gate)
            {
                LoadConfig(out _, out string oldToken);
                string newToken = clearToken ? "" : (string.IsNullOrWhiteSpace(token) ? oldToken : token!.Trim());
                SaveConfig(url, newToken);
                _url = url;
                _token = newToken;
                RestartLocked();
            }
        }

        public static object GetState() => new Dictionary<string, object?>
        {
            ["url"] = _url,
            ["hasToken"] = _token.Length > 0,
            ["configured"] = _url.Length > 0,
            ["connected"] = _connected,
            ["error"] = _lastError
        };

        private static void RestartLocked()
        {
            try { _cts?.Cancel(); } catch { }
            try { _ws?.Abort(); } catch { }
            _cts = new CancellationTokenSource();
            _connected = false;
            _lastError = "";
            if (_url.Length == 0) return;
            var ct = _cts.Token;
            string url = _url, token = _token;
            Console.WriteLine("[ai] 正在连接下游 AI: " + url);
            _ = Task.Run(() => RunLoopAsync(url, token, ct));
        }

        private static string ConfigFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("AI_CONFIG_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                try
                {
                    string dir = Path.GetDirectoryName(Path.GetFullPath(CheckService.SessionFile)) ?? ".";
                    return Path.Combine(dir, "ai.config.json");
                }
                catch { return "ai.config.json"; }
            }
        }

        private static void LoadConfig(out string url, out string token)
        {
            url = (Environment.GetEnvironmentVariable("AI_WS_URL") ?? "").Trim();
            token = (Environment.GetEnvironmentVariable("AI_ACCESS_TOKEN") ?? "").Trim();
            try
            {
                string path = ConfigFile;
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("url", out var ue) && ue.ValueKind == JsonValueKind.String) url = (ue.GetString() ?? "").Trim();
                    if (root.TryGetProperty("token", out var te) && te.ValueKind == JsonValueKind.String) token = (te.GetString() ?? "").Trim();
                }
            }
            catch (Exception ex) { Console.WriteLine("[ai] 读取配置失败: " + ex.Message); }
        }

        private static void SaveConfig(string url, string token)
        {
            try
            {
                string path = ConfigFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var d = new Dictionary<string, string> { ["url"] = url, ["token"] = token };
                File.WriteAllText(path, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine("[ai] 配置已保存: " + Path.GetFullPath(path));
            }
            catch (Exception ex) { Console.WriteLine("[ai] 写入配置失败: " + ex.Message); }
        }

        private static async Task RunLoopAsync(string url, string token, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                ClientWebSocket? ws = null;
                try
                {
                    ws = new ClientWebSocket();
                    if (token.Length > 0) ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(new Uri(url), connectCts.Token);
                    lock (Gate) _ws = ws;
                    _connected = true;
                    _lastError = "";
                    Console.WriteLine("[ai] 已连接下游 AI WebSocket");
                    using var reg = ct.Register(() => { try { ws.Abort(); } catch { } });
                    await ReceiveLoopAsync(ws, ct);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (!ct.IsCancellationRequested) Console.WriteLine("[ai] 连接/接收异常: " + ex.Message);
                }
                finally
                {
                    _connected = false;
                    lock (Gate) { if (ReferenceEquals(_ws, ws)) _ws = null; }
                    try { ws?.Dispose(); } catch { }
                }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }

        private static async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            var ms = new MemoryStream();
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > 8 * 1024 * 1024) { ms.SetLength(0); break; }
                } while (!result.EndOfMessage);
                string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                _ = Task.Run(() => HandleInboundAsync(text));
            }
        }

        /// <summary>转发完整 OneBot 事件到下游 AI；成功返回 true（未配置/未连接/发送失败返回 false，让调用方走原逻辑）。</summary>
        public static async Task<bool> TryForwardEventAsync(string rawOneBotEventJson)
        {
            if (_url.Length == 0) return false;
            if (!_connected)
            {
                Console.WriteLine("[ai] 下游 AI 未连接，跳过转发");
                return false;
            }
            try
            {
                await SendTextAsync(rawOneBotEventJson);
                Console.WriteLine("[ai] 已转发 OneBot 事件到下游 AI");
                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Console.WriteLine("[ai] 转发事件失败: " + ex.Message);
                return false;
            }
        }

        private static async Task SendTextAsync(string text)
        {
            var ws = _ws;
            if (ws == null || ws.State != WebSocketState.Open) throw new Exception("WebSocket 未连接");
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await SendLock.WaitAsync();
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally { SendLock.Release(); }
        }

        private static async Task HandleInboundAsync(string text)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                string action = root.TryGetProperty("action", out var ae) && ae.ValueKind == JsonValueKind.String ? ae.GetString() ?? "" : "";
                if (action.Length == 0) return;   // 只处理 OneBot 动作

                JsonElement? parameters = root.TryGetProperty("params", out var pe) && pe.ValueKind == JsonValueKind.Object ? pe.Clone() : null;
                JsonElement? aiEcho = root.TryGetProperty("echo", out var ee) ? ee.Clone() : null;

                var conn = OneBotConnection.FindActive();
                if (conn == null)
                {
                    string err = JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["status"] = "failed",
                        ["retcode"] = 503,
                        ["message"] = "无活跃 OneBot 连接",
                        ["data"] = null,
                        ["echo"] = aiEcho
                    });
                    await SendTextAsync(err);
                    return;
                }

                JsonElement resp = await conn.InvokeActionAsync(action, parameters);
                var outObj = new Dictionary<string, object?>();
                foreach (var prop in resp.EnumerateObject())
                {
                    if (prop.NameEquals("echo")) continue;
                    outObj[prop.Name] = prop.Value.Clone();
                }
                outObj["echo"] = aiEcho;
                await SendTextAsync(JsonSerializer.Serialize(outObj));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ai] 处理入站消息失败: " + ex.Message);
            }
        }
    }
}
