using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PeakRoomStatus
{
    /// <summary>
    /// 下游 AI WebSocket 双向桥：支持正向（本程序连接 AI 的 ws 地址）与反向（AI 连接本程序监听的端口）。
    ///   - 出：群聊被 @ 且按 A-E 规则需要转发时，把完整 OneBot 事件 JSON 原样转发给所有已连接的下游 AI
    ///   - 入：AI 可发送 OneBot 11 动作 JSON（{"action":"send_group_msg","params":{...},"echo":...}），
    ///         本程序通过当前活跃的 OneBot 连接执行，并把 OneBot 响应（echo 换成 AI 的 echo）返回给 AI
    /// 配置：数据目录 ai.config.json：
    ///   url/token（正向）；reverseEnabled/reversePort（反向，默认 18082）；reverseToken（仅首次启动自动生成并保存，重启不变，可手动重置）
    /// 环境变量初始值：AI_WS_URL / AI_ACCESS_TOKEN / AI_REVERSE_ENABLED / AI_REVERSE_PORT / AI_REVERSE_TOKEN
    /// </summary>
    internal static class AiBridge
    {
        private static readonly object Gate = new();
        private static readonly object ConnGate = new();
        private static CancellationTokenSource? _fwdCts;
        private static CancellationTokenSource? _revCts;
        private static ClientWebSocket? _fwdWs;
        private static TcpListener? _revListener;
        private static readonly ConcurrentDictionary<AiConn, byte> Connections = new();
        private static volatile string _url = "";
        private static volatile string _token = "";
        private static volatile bool _reverseEnabled;
        private static volatile int _reversePort = 18082;
        private static volatile string _reverseToken = "";
        private static volatile bool _fwdConnected;
        private static volatile bool _revConnected;
        private static volatile string _lastError = "";
        private static volatile string _selfIdCfg = "";

        private sealed class AiConn
        {
            public WebSocket Ws = null!;
            public bool IsForward;
            public readonly SemaphoreSlim SendLock = new(1, 1);
        }

        public static void StartIfConfigured()
        {
            lock (Gate)
            {
                var cfg = LoadConfig();
                // 反向 Token 仅首次（配置里还没有时）自动生成并保存；之后重启沿用旧 Token，只有手动重置才换新
                if (string.IsNullOrEmpty(cfg.ReverseToken))
                {
                    cfg.ReverseToken = GenerateToken();
                    SaveConfig(cfg);
                }
                ApplyLocked(cfg, announce: false);
            }
        }

        public static void UpdateConfig(string url, string? token, bool clearToken = false,
            bool? reverseEnabled = null, int? reversePort = null)
        {
            url = (url ?? "").Trim();
            lock (Gate)
            {
                var cfg = LoadConfig();
                cfg.Url = url;
                cfg.Token = clearToken ? "" : (string.IsNullOrWhiteSpace(token) ? _token : token!.Trim());
                if (reverseEnabled.HasValue) cfg.ReverseEnabled = reverseEnabled.Value;
                if (reversePort.HasValue) cfg.ReversePort = reversePort.Value;
                if (string.IsNullOrEmpty(cfg.ReverseToken)) cfg.ReverseToken = GenerateToken();
                SaveConfig(cfg);
                ApplyLocked(cfg, announce: true);
            }
        }

        public static string ResetReverseToken()
        {
            lock (Gate)
            {
                var cfg = LoadConfig();
                cfg.ReverseToken = GenerateToken();
                SaveConfig(cfg);
                ApplyLocked(cfg, announce: false);
                Console.WriteLine("[ai] 反向 Token 已重置");
                return cfg.ReverseToken;
            }
        }

        public static object GetState()
        {
            bool any = Connections.Count > 0;
            return new Dictionary<string, object?>
            {
                ["url"] = _url,
                ["hasToken"] = _token.Length > 0,
                ["forwardConnected"] = _fwdConnected,
                ["reverseEnabled"] = _reverseEnabled,
                ["reversePort"] = _reversePort,
                ["reverseToken"] = _reverseToken,
                ["reverseConnected"] = _revConnected,
                ["configured"] = _url.Length > 0 || _reverseEnabled,
                ["connected"] = any,
                ["error"] = _lastError
            };
        }

        private sealed class Config
        {
            public string Url = "";
            public string Token = "";
            public bool ReverseEnabled;
            public int ReversePort = 18082;
            public string ReverseToken = "";
            public string SelfId = "";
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

        private static Config LoadConfig()
        {
            var cfg = new Config
            {
                Url = (Environment.GetEnvironmentVariable("AI_WS_URL") ?? "").Trim(),
                Token = (Environment.GetEnvironmentVariable("AI_ACCESS_TOKEN") ?? "").Trim(),
                ReverseEnabled = (Environment.GetEnvironmentVariable("AI_REVERSE_ENABLED") ?? "").Trim() == "1",
                ReversePort = int.TryParse((Environment.GetEnvironmentVariable("AI_REVERSE_PORT") ?? "").Trim(), out int ep) && ep > 0 && ep <= 65535 ? ep : 18082,
                ReverseToken = (Environment.GetEnvironmentVariable("AI_REVERSE_TOKEN") ?? "").Trim(),
                SelfId = (Environment.GetEnvironmentVariable("AI_SELF_ID") ?? "").Trim()
            };
            try
            {
                string path = ConfigFile;
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    if (root.TryGetProperty("url", out var ue) && ue.ValueKind == JsonValueKind.String) cfg.Url = (ue.GetString() ?? "").Trim();
                    if (root.TryGetProperty("token", out var te) && te.ValueKind == JsonValueKind.String) cfg.Token = (te.GetString() ?? "").Trim();
                    if (root.TryGetProperty("reverseEnabled", out var re) && (re.ValueKind == JsonValueKind.True || re.ValueKind == JsonValueKind.False))
                        cfg.ReverseEnabled = re.GetBoolean();
                    if (root.TryGetProperty("reversePort", out var rp) && rp.ValueKind == JsonValueKind.Number && rp.TryGetInt32(out int port) && port > 0 && port <= 65535)
                        cfg.ReversePort = port;
                    if (root.TryGetProperty("reverseToken", out var rt) && rt.ValueKind == JsonValueKind.String)
                        cfg.ReverseToken = (rt.GetString() ?? "").Trim();
                    if (root.TryGetProperty("selfId", out var si) && si.ValueKind == JsonValueKind.String)
                        cfg.SelfId = (si.GetString() ?? "").Trim();
                }
            }
            catch (Exception ex) { Console.WriteLine("[ai] 读取配置失败: " + ex.Message); }
            return cfg;
        }

        private static void SaveConfig(Config cfg)
        {
            try
            {
                string path = ConfigFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var d = new Dictionary<string, object?>
                {
                    ["url"] = cfg.Url,
                    ["token"] = cfg.Token,
                    ["reverseEnabled"] = cfg.ReverseEnabled,
                    ["reversePort"] = cfg.ReversePort,
                    ["reverseToken"] = cfg.ReverseToken,
                    ["selfId"] = cfg.SelfId
                };
                File.WriteAllText(path, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine("[ai] 配置已保存: " + Path.GetFullPath(path));
            }
            catch (Exception ex) { Console.WriteLine("[ai] 写入配置失败: " + ex.Message); }
        }

        private static string GenerateToken()
            => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        private static void ApplyLocked(Config cfg, bool announce)
        {
            try { _fwdCts?.Cancel(); } catch { }
            try { _revCts?.Cancel(); } catch { }
            try { _revListener?.Stop(); } catch { }
            try { _fwdWs?.Abort(); } catch { }
            CloseAllConnections();
            _fwdCts = new CancellationTokenSource();
            _revCts = new CancellationTokenSource();
            _url = cfg.Url;
            _token = cfg.Token;
            _reverseEnabled = cfg.ReverseEnabled;
            _reversePort = cfg.ReversePort;
            _reverseToken = cfg.ReverseToken;
            _selfIdCfg = cfg.SelfId;
            _fwdConnected = false;
            _revConnected = false;
            _lastError = "";
            if (_url.Length > 0)
            {
                if (announce) Console.WriteLine("[ai] 正向 WS 已启用: " + _url);
                var ct = _fwdCts.Token;
                string url = _url, token = _token;
                _ = Task.Run(() => ForwardLoopAsync(url, token, ct));
            }
            if (_reverseEnabled)
            {
                Console.WriteLine("[ai] 反向 WS 已启用: ws://0.0.0.0:" + _reversePort + "/");
                var ct = _revCts.Token;
                _ = Task.Run(() => ReverseLoopAsync(_reversePort, _reverseToken, ct));
            }
        }

        private static void CloseAllConnections()
        {
            foreach (var c in Connections.Keys)
            {
                Connections.TryRemove(c, out _);
                try { c.Ws.Abort(); } catch { }
                try { c.Ws.Dispose(); } catch { }
            }
        }

        // ---------- 正向 WS 客户端 ----------

        private static async Task ForwardLoopAsync(string url, string token, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                ClientWebSocket? ws = null;
                AiConn? conn = null;
                try
                {
                    ws = new ClientWebSocket();
                    if (token.Length > 0) ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
                    // OneBot v11 反向 WS 握手头（AstrBot aiocqhttp 等服务端要求 X-Self-ID / X-Client-Role）
                    string selfId = await ResolveSelfIdAsync(ct);
                    ws.Options.SetRequestHeader("X-Self-ID", selfId);
                    ws.Options.SetRequestHeader("X-Client-Role", "Universal");
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(new Uri(url), connectCts.Token);
                    conn = new AiConn { Ws = ws, IsForward = true };
                    lock (ConnGate)
                    {
                        if (ct.IsCancellationRequested) { try { ws.Abort(); } catch { } break; }
                        _fwdWs = ws;
                        Connections[conn] = 0;
                        _fwdConnected = true;
                    }
                    _lastError = "";
                    Console.WriteLine("[ai] 正向 WS 已连接下游 AI");
                    using var reg = ct.Register(() => { try { ws.Abort(); } catch { } });
                    await ReceiveLoopAsync(ws, ct);
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _lastError = ex.Message;
                        Console.WriteLine("[ai] 正向连接/接收异常: " + ex.Message);
                    }
                }
                finally
                {
                    if (conn != null)
                    {
                        Connections.TryRemove(conn, out _);
                        try { conn.SendLock.Dispose(); } catch { }
                    }
                    lock (ConnGate)
                    {
                        if (ReferenceEquals(_fwdWs, ws)) _fwdWs = null;
                        _fwdConnected = false;
                    }
                    try { ws?.Dispose(); } catch { }
                }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }

        private static async Task<string> ResolveSelfIdAsync(CancellationToken ct)
        {
            long sid = OneBotConnection.GetKnownSelfId();
            for (int i = 0; i < 30 && sid <= 0 && !ct.IsCancellationRequested; i++)
            {
                try { await Task.Delay(100, ct); } catch { break; }
                sid = OneBotConnection.GetKnownSelfId();
            }
            if (sid <= 0) long.TryParse((_selfIdCfg ?? "").Trim(), out sid);
            return sid > 0 ? sid.ToString() : "0";
        }

        // ---------- 反向 WS 服务端 ----------

        private static async Task ReverseLoopAsync(int port, string token, CancellationToken ct)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                lock (ConnGate) _revListener = listener;
                Console.WriteLine("[ai] 反向 WS 监听中: ws://0.0.0.0:" + port + "/");
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(); }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested) break;
                        _lastError = "反向 WS 接受连接失败: " + ex.Message;
                        try { await Task.Delay(500, ct); } catch { break; }
                        continue;
                    }
                    _ = Task.Run(() => HandleReverseClientAsync(client, token, ct));
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    _lastError = $"反向 WS 启动失败(端口 {port}): {ex.Message}";
                    Console.WriteLine("[ai] " + _lastError);
                }
            }
            finally
            {
                try { listener?.Stop(); } catch { }
                lock (ConnGate) { if (ReferenceEquals(_revListener, listener)) _revListener = null; }
            }
        }

        private static string? ExtractAccessToken(string? authorization, string requestLine)
        {
            if (!string.IsNullOrEmpty(authorization))
            {
                string a = authorization.Trim();
                if (a.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return a.Substring(7).Trim();
                if (a.StartsWith("Token ", StringComparison.OrdinalIgnoreCase)) return a.Substring(6).Trim();
            }
            int q = requestLine.IndexOf('?');
            if (q >= 0)
            {
                string query = requestLine.Substring(q + 1);
                int sp = query.IndexOf(' ');
                if (sp >= 0) query = query.Substring(0, sp);
                foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!part.Substring(0, eq).Equals("access_token", StringComparison.OrdinalIgnoreCase)) continue;
                    return WebUtility.UrlDecode(part.Substring(eq + 1)) ?? "";
                }
            }
            return null;
        }

        private static async Task WriteHttpResponse(Stream stream, string statusLine)
        {
            byte[] resp = Encoding.ASCII.GetBytes($"HTTP/1.1 {statusLine}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            try { await stream.WriteAsync(resp); await stream.FlushAsync(); } catch { }
        }

        private static async Task HandleReverseClientAsync(TcpClient client, string expectedToken, CancellationToken ct)
        {
            try
            {
                using var clientScope = client;
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                var ms = new MemoryStream();
                var buf = new byte[4096];
                int headerEnd = -1;
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                while (ms.Length < 16384)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), timeoutCts.Token);
                    if (n <= 0) return;
                    ms.Write(buf, 0, n);
                    var cur = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    headerEnd = cur.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd >= 0) break;
                }
                if (headerEnd < 0) return;
                byte[] raw = ms.ToArray();
                string head = Encoding.ASCII.GetString(raw, 0, headerEnd);
                string[] lines = head.Split("\r\n");
                string requestLine = lines.Length > 0 ? lines[0] : "";
                if (!requestLine.StartsWith("GET ", StringComparison.OrdinalIgnoreCase)) { await WriteHttpResponse(stream, "400 Bad Request"); return; }
                var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int c = lines[i].IndexOf(':');
                    if (c > 0) hdrs[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
                }
                if (!hdrs.TryGetValue("Sec-WebSocket-Key", out var key) || string.IsNullOrEmpty(key))
                {
                    await WriteHttpResponse(stream, "400 Bad Request");
                    return;
                }
                hdrs.TryGetValue("Authorization", out var auth);
                string? provided = ExtractAccessToken(auth, requestLine);
                if (expectedToken.Length > 0)
                {
                    byte[] a = Encoding.UTF8.GetBytes(provided ?? "");
                    byte[] b = Encoding.UTF8.GetBytes(expectedToken);
                    if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
                    {
                        Console.WriteLine("[ai] 反向 WS 拒绝：token 不匹配");
                        await WriteHttpResponse(stream, "401 Unauthorized");
                        return;
                    }
                }
                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                string resp = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), timeoutCts.Token);
                await stream.FlushAsync(timeoutCts.Token);

                Stream wsStream = stream;
                int extraStart = headerEnd + 4;
                if (extraStart < raw.Length)
                    wsStream = new PrefixStream(raw.AsSpan(extraStart).ToArray(), stream);
                using var ws = WebSocket.CreateFromStream(wsStream, new WebSocketCreationOptions { IsServer = true });
                var conn = new AiConn { Ws = ws, IsForward = false };
                lock (ConnGate)
                {
                    if (ct.IsCancellationRequested) return;
                    Connections[conn] = 0;
                    _revConnected = true;
                }
                _lastError = "";
                Console.WriteLine("[ai] 反向 WS 已连接下游 AI");
                using var reg = ct.Register(() => { try { ws.Abort(); } catch { } });
                try { await ReceiveLoopAsync(ws, ct); }
                finally
                {
                    Connections.TryRemove(conn, out _);
                    lock (ConnGate) { _revConnected = false; }
                    try { conn.SendLock.Dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Console.WriteLine("[ai] 反向连接处理异常: " + ex.Message);
            }
        }

        /// <summary>把握手时多读的字节放在最前面，再转发给底层流。</summary>
        private sealed class PrefixStream : Stream
        {
            private readonly byte[] _prefix;
            private int _pos;
            private readonly Stream _inner;
            public PrefixStream(byte[] prefix, Stream inner) { _prefix = prefix; _inner = inner; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_pos < _prefix.Length)
                {
                    int n = Math.Min(count, _prefix.Length - _pos);
                    Array.Copy(_prefix, _pos, buffer, offset, n);
                    _pos += n;
                    return n;
                }
                return _inner.Read(buffer, offset, count);
            }
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_pos < _prefix.Length)
                {
                    int n = Math.Min(buffer.Length, _prefix.Length - _pos);
                    _prefix.AsMemory(_pos, n).CopyTo(buffer);
                    _pos += n;
                    return n;
                }
                return await _inner.ReadAsync(buffer, ct);
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
                => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _inner.WriteAsync(buffer, ct);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.WriteAsync(buffer, offset, count, ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { if (disposing) { try { _inner.Dispose(); } catch { } } base.Dispose(disposing); }
            public override async ValueTask DisposeAsync() { try { await _inner.DisposeAsync(); } catch { } await base.DisposeAsync(); }
        }

        // ---------- 收发 ----------

        private static async Task ReceiveLoopAsync(WebSocket ws, CancellationToken ct)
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

        /// <summary>把完整 OneBot 事件转发给所有已连接的下游 AI；无连接/全部失败返回 false。</summary>
        public static async Task<bool> TryForwardEventAsync(string rawOneBotEventJson)
        {
            var conns = Connections.Keys;
            if (conns.Count == 0) return false;
            bool any = false;
            foreach (var c in conns)
            {
                try { await SendTextAsync(c, rawOneBotEventJson); any = true; }
                catch (Exception ex) { _lastError = ex.Message; Console.WriteLine("[ai] 转发事件失败: " + ex.Message); }
            }
            if (any) Console.WriteLine("[ai] 已转发 OneBot 事件到下游 AI");
            return any;
        }

        private static async Task SendTextAsync(AiConn conn, string text)
        {
            if (conn.Ws.State != WebSocketState.Open) throw new Exception("WebSocket 未连接");
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await conn.SendLock.WaitAsync();
            try { await conn.Ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None); }
            finally { conn.SendLock.Release(); }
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
                    await BroadcastAsync(err);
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
                await BroadcastAsync(JsonSerializer.Serialize(outObj));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[ai] 处理入站消息失败: " + ex.Message);
            }
        }

        private static async Task BroadcastAsync(string text)
        {
            foreach (var c in Connections.Keys)
            {
                try { await SendTextAsync(c, text); } catch { }
            }
        }
    }
}
