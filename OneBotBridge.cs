using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PeakRoomStatus
{
    /// <summary>
    /// OneBot 11 桥：
    ///   - 正向 WebSocket 客户端：连接 onebot.config.json 里的 url（如 ws://127.0.0.1:3001/ws）
    ///   - 反向 WebSocket 服务端：在 reversePort 上监听，OneBot 实现（NapCat/Lagrange 等）反向连接本程序；
    ///     握手需带 Authorization: Bearer &lt;reverseToken&gt; 或 ?access_token=&lt;reverseToken&gt;
    ///     反向 Token 首次启动自动生成并持久化，重启保持不变；可在网页点「重置反向 Token」换新
    ///   - 本地滚动缓存 24 小时内的群聊/私聊消息（不限制条数，按时间清理）
    ///   - 群里被 @ 时：@ 消息本身带 8 位大写字母/数字房间码 → 只查该码；否则扫本群 24h 缓存里的房间码
    ///   - 私聊：只查该用户 24h 内发过的房间码
    /// </summary>
    internal static class OneBotBridge
    {
        private static readonly object _ctlLock = new();
        private static CancellationTokenSource? _cts;
        private static CancellationTokenSource? _reverseCts;
        private static volatile string _url = "";
        private static volatile string _token = "";
        private static volatile bool _forwardConnected;
        private static volatile bool _reverseEnabled;
        private static volatile int _reversePort = 18081;
        private static volatile string _reverseToken = "";
        private static volatile bool _reverseConnected;
        private static volatile string _lastError = "";
        private static TcpListener? _reverseListener;

        private sealed class Config
        {
            public string Url = "";
            public string Token = "";
            public bool ReverseEnabled;
            public int ReversePort = 18081;
            public string ReverseToken = "";
        }

        public static bool ReverseEnabled => _reverseEnabled;
        public static int ReversePort => _reversePort;

        public static void StartIfConfigured()
        {
            var cfg = LoadConfig();
            lock (_ctlLock)
            {
                // 仅首次（配置里还没有反向 Token）时自动生成并保存；之后重启沿用旧 Token，只有手动重置才换新
                if (string.IsNullOrEmpty(cfg.ReverseToken))
                {
                    cfg.ReverseToken = GenerateToken();
                    SaveConfig(cfg);
                }
                ApplyLocked(cfg, announce: false);
            }
        }

        /// <summary>
        /// 网页修改配置：持久化到 onebot.config.json 并立即重连。
        /// token 为空字符串时保持原正向 token；clearToken=true 时清空正向 token。
        /// </summary>
        public static void UpdateConfig(string url, string? token, bool clearToken = false,
            bool? reverseEnabled = null, int? reversePort = null)
        {
            url = (url ?? "").Trim();
            lock (_ctlLock)
            {
                var cfg = CurrentConfigLocked();
                cfg.Url = url;
                cfg.Token = clearToken ? "" : (string.IsNullOrWhiteSpace(token) ? _token : token!.Trim());
                if (reverseEnabled.HasValue) cfg.ReverseEnabled = reverseEnabled.Value;
                if (reversePort.HasValue) cfg.ReversePort = reversePort.Value;
                if (string.IsNullOrEmpty(cfg.ReverseToken)) cfg.ReverseToken = GenerateToken();
                SaveConfig(cfg);
                ApplyLocked(cfg, announce: true);
            }
        }

        /// <summary>手动重置反向 WS Token（生成新的、保存、重启反向监听）。</summary>
        public static string ResetReverseToken()
        {
            lock (_ctlLock)
            {
                var cfg = CurrentConfigLocked();
                cfg.ReverseToken = GenerateToken();
                SaveConfig(cfg);
                ApplyLocked(cfg, announce: false);
                Console.WriteLine("[onebot] 反向 Token 已重置");
                return cfg.ReverseToken;
            }
        }

        private static Config CurrentConfigLocked()
        {
            return new Config
            {
                Url = _url,
                Token = _token,
                ReverseEnabled = _reverseEnabled,
                ReversePort = _reversePort <= 0 ? 18081 : _reversePort,
                ReverseToken = _reverseToken
            };
        }

        public static object GetState()
            => new Dictionary<string, object?>
            {
                ["url"] = _url,
                ["hasToken"] = _token.Length > 0,
                ["connected"] = _forwardConnected || _reverseConnected,
                ["forwardConnected"] = _forwardConnected,
                ["reverseEnabled"] = _reverseEnabled,
                ["reversePort"] = _reversePort,
                ["reverseToken"] = _reverseToken,
                ["reverseConnected"] = _reverseConnected,
                ["error"] = _lastError
            };

        private static string GenerateToken()
        {
            var bytes = RandomNumberGenerator.GetBytes(24);
            return Convert.ToHexString(bytes).ToLowerInvariant();   // 48 位 hex
        }

        private static void ApplyLocked(Config cfg, bool announce)
        {
            try { _cts?.Cancel(); } catch { }
            try { _reverseCts?.Cancel(); } catch { }
            try { _reverseListener?.Stop(); } catch { }
            _cts = new CancellationTokenSource();
            _reverseCts = new CancellationTokenSource();
            _url = cfg.Url;
            _token = cfg.Token;
            _reverseEnabled = cfg.ReverseEnabled;
            _reversePort = cfg.ReversePort;
            _reverseToken = cfg.ReverseToken;
            _forwardConnected = false;
            _reverseConnected = false;
            _lastError = "";
            var fct = _cts.Token;
            if (_url.Length > 0)
            {
                if (announce) Console.WriteLine($"[onebot] 正向 WS 已启用：{_url}");
                _ = Task.Run(() => RunLoopAsync(_url, _token, fct));
            }
            if (_reverseEnabled)
            {
                var rct = _reverseCts.Token;
                Console.WriteLine($"[onebot] 反向 WS 已启用：ws://0.0.0.0:{_reversePort}/");
                _ = Task.Run(() => ReverseLoopAsync(_reversePort, _reverseToken, rct));
            }
        }

        private static Config LoadConfig()
        {
            var cfg = new Config
            {
                Url = (Environment.GetEnvironmentVariable("ONEBOT_WS_URL") ?? "").Trim(),
                Token = (Environment.GetEnvironmentVariable("ONEBOT_ACCESS_TOKEN") ?? "").Trim(),
                ReverseEnabled = (Environment.GetEnvironmentVariable("ONEBOT_REVERSE_ENABLED") ?? "").Trim() == "1",
                ReversePort = int.TryParse((Environment.GetEnvironmentVariable("ONEBOT_REVERSE_PORT") ?? "").Trim(), out int ep) && ep > 0 && ep <= 65535 ? ep : 18081,
                ReverseToken = (Environment.GetEnvironmentVariable("ONEBOT_REVERSE_TOKEN") ?? "").Trim()
            };
            try
            {
                string path = ConfigFile;
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    string u = root.TryGetProperty("url", out var ue) && ue.ValueKind == JsonValueKind.String ? ue.GetString() ?? "" : null;
                    string t = root.TryGetProperty("token", out var te) && te.ValueKind == JsonValueKind.String ? te.GetString() ?? "" : null;
                    if (u != null) cfg.Url = u.Trim();
                    if (t != null) cfg.Token = t.Trim();
                    if (root.TryGetProperty("reverseEnabled", out var re) && (re.ValueKind == JsonValueKind.True || re.ValueKind == JsonValueKind.False))
                        cfg.ReverseEnabled = re.GetBoolean();
                    if (root.TryGetProperty("reversePort", out var rp) && rp.ValueKind == JsonValueKind.Number && rp.TryGetInt32(out int port) && port > 0 && port <= 65535)
                        cfg.ReversePort = port;
                    if (root.TryGetProperty("reverseToken", out var rt) && rt.ValueKind == JsonValueKind.String)
                        cfg.ReverseToken = (rt.GetString() ?? "").Trim();
                }
            }
            catch (Exception ex) { Console.WriteLine("[onebot] 读取配置文件失败: " + ex.Message); }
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
                    ["reverseToken"] = cfg.ReverseToken
                };
                File.WriteAllText(path, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine($"[onebot] 配置已保存: {Path.GetFullPath(path)}");
            }
            catch (Exception ex) { Console.WriteLine("[onebot] 写入配置文件失败: " + ex.Message); }
        }

        private static string ConfigFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("ONEBOT_CONFIG_FILE") ?? "").Trim();
                if (f.Length > 0) return f;
                string session = (Environment.GetEnvironmentVariable("STEAM_SESSION_FILE") ?? "").Trim();
                if (session.Length > 0)
                {
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(session));
                    if (!string.IsNullOrEmpty(dir)) return Path.Combine(dir, "onebot.config.json");
                }
                return "onebot.config.json";
            }
        }

        private static async Task RunLoopAsync(string url, string token, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                ClientWebSocket? ws = null;
                try
                {
                    ws = new ClientWebSocket();
                    if (token.Length > 0)
                        ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                    await ws.ConnectAsync(new Uri(url), connectCts.Token);
                    _forwardConnected = true;
                    _lastError = "";
                    Console.WriteLine("[onebot] WebSocket 已连接");
                    using var reg = ct.Register(() => { try { ws.Abort(); } catch { } });
                    await new OneBotConnection(ws).RunAsync();
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (!ct.IsCancellationRequested)
                        Console.WriteLine("[onebot] 连接/接收异常: " + ex.Message);
                }
                finally
                {
                    _forwardConnected = false;
                    try { ws?.Dispose(); } catch { }
                }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }

        // ---------- 反向 WebSocket 服务端 ----------

        private static async Task ReverseLoopAsync(int port, string token, CancellationToken ct)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _reverseListener = listener;
                Console.WriteLine($"[onebot] 反向 WS 监听中：ws://0.0.0.0:{port}/");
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
                    Console.WriteLine("[onebot] " + _lastError);
                }
            }
            finally
            {
                try { listener?.Stop(); } catch { }
                if (ReferenceEquals(_reverseListener, listener)) _reverseListener = null;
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
                    string v = WebUtility.UrlDecode(part.Substring(eq + 1)) ?? "";
                    return v;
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
                using var _ = client;
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();

                // 读 HTTP 握手请求头（上限 16KB）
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
                        Console.WriteLine("[onebot] 反向 WS 拒绝：token 不匹配");
                        await WriteHttpResponse(stream, "401 Unauthorized");
                        return;
                    }
                }
                string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                string resp = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), timeoutCts.Token);
                await stream.FlushAsync(timeoutCts.Token);

                // 握手后可能有多读进来的帧字节，用 PrefixStream 接回去
                Stream wsStream = stream;
                int extraStart = headerEnd + 4;
                if (extraStart < raw.Length)
                    wsStream = new PrefixStream(raw.AsSpan(extraStart).ToArray(), stream);
                using var ws = WebSocket.CreateFromStream(wsStream, new WebSocketCreationOptions { IsServer = true });
                _reverseConnected = true;
                _lastError = "";
                Console.WriteLine("[onebot] 反向 WebSocket 已连接");
                using var reg = ct.Register(() => { try { ws.Abort(); } catch { } });
                try { await new OneBotConnection(ws).RunAsync(); }
                finally { _reverseConnected = false; }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Console.WriteLine("[onebot] 反向连接处理异常: " + ex.Message);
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
    }

    internal sealed class OneBotConnection
    {
        private static readonly Regex RoomCodeRegex =
            new(@"(?<![A-Za-z0-9])([A-Z0-9]{8})(?![A-Za-z0-9])", RegexOptions.Compiled);
        private static readonly Regex CqCodeRegex = new(@"\[CQ:[^\]]*\]", RegexOptions.Compiled);

        private const long WindowSeconds = 24 * 3600;
        private const int MaxCodesPerQuery = 50;   // 单次触发最多查多少个不同的码（缓存不限制条数）

        private readonly WebSocket _ws;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly SemaphoreSlim _handleLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
        // 防止同一个死码被多个触发同时后台复检
        private static readonly ConcurrentDictionary<string, byte> RecheckingCodes = new(StringComparer.OrdinalIgnoreCase);

        private sealed class CodeRef
        {
            public string Code = "";
            public long SenderId;
            public string SenderName = "";
            public long MessageId;
        }

        // 事件去重（同一条消息重复推送只处理一次；不是聊天记录缓存）
        // 静态共享：正向 + 反向同时开启时，同一条事件可能从两条连接各来一次，也要只处理一次
        private static readonly object SeenLock = new();
        private static readonly HashSet<long> SeenMessages = new();
        // 当前活跃的 OneBot 连接（正向/反向任一），供下游 AI 的 OneBot 动作回传使用
        private static readonly ConcurrentDictionary<OneBotConnection, byte> LiveConnections = new();

        internal static OneBotConnection? FindActive()
        {
            foreach (var c in LiveConnections.Keys)
            {
                try { if (c._ws.State == WebSocketState.Open) return c; } catch { }
            }
            return null;
        }

        internal static long GetKnownSelfId()
        {
            foreach (var c in LiveConnections.Keys)
            {
                try { long s = c._selfId; if (s > 0) return s; } catch { }
            }
            return 0;
        }

        internal async Task<JsonElement> InvokeActionAsync(string action, JsonElement? parameters)
        {
            var dict = new Dictionary<string, object?>();
            if (parameters.HasValue && parameters.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in parameters.Value.EnumerateObject()) dict[p.Name] = p.Value.Clone();
            }
            return await CallActionAsync(action, dict);
        }

        private long _selfId;
        private int _echoSeq;
        private volatile bool _closed;

        public OneBotConnection(WebSocket ws) => _ws = ws;

        public async Task RunAsync()
        {
            var buffer = new byte[64 * 1024];
            var ms = new MemoryStream();
            LiveConnections[this] = 0;
            try
            {
                while (_ws.State == WebSocketState.Open && !_closed)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch { }
                            return;
                        }
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    try { OnPayload(text); }
                    catch (Exception ex) { Console.WriteLine("[onebot] 处理数据异常: " + ex.Message); }
                }
            }
            finally
            {
                _closed = true;
                LiveConnections.TryRemove(this, out _);
                foreach (var kv in _pending)
                    kv.Value.TrySetException(new Exception("WebSocket 已断开"));
                _pending.Clear();
            }
        }

        private void OnPayload(string text)
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("echo", out var echoEl) && !root.TryGetProperty("post_type", out _))
            {
                string key = echoEl.ValueKind == JsonValueKind.String ? echoEl.GetString() ?? "" : echoEl.ToString();
                if (_pending.TryRemove(key, out var tcs)) tcs.TrySetResult(root.Clone());
                return;
            }

            OnEvent(root);
        }

        private void OnEvent(JsonElement root)
        {
            string postType = GetString(root, "post_type");
            if (postType == "meta_event")
            {
                if (GetString(root, "meta_event_type") == "lifecycle")
                {
                    long sid = GetLong(root, "self_id");
                    if (sid != 0) _selfId = sid;
                }
                return;
            }
            if (postType != "message") return;

            string messageType = GetString(root, "message_type");
            long selfId = GetLong(root, "self_id");
            if (selfId == 0) selfId = _selfId;
            else _selfId = selfId;
            if (selfId == 0) return;

            long userId = GetLong(root, "user_id");
            if (userId == selfId) return;   // 忽略自己发的

            long messageId = GetLong(root, "message_id");
            string text = ExtractText(root);
            string senderName = GetSenderName(root, userId);
            string rawEvent = root.GetRawText();
            bool hasNonText = HasNonTextContent(root);

            if (!MarkMessage(messageId)) return;   // 同一条消息重复推送只处理一次

            // 每条新消息都尝试提取：只有符合规则的房间码才会被缓存（不存聊天文本，只存发送者信息）
            var codes = ExtractRoomCodes(text);

            if (messageType == "group")
            {
                long groupId = GetLong(root, "group_id");
                if (groupId == 0) return;
                bool atBot = IsAtBot(root, selfId);
                bool cacheCodes = codes.Count > 0;
                // E 类（带合规码但还有其他文字/图片等、被 @）不接管、只转发下游 AI：不把其中的码写入群 24h 缓存
                if (atBot && cacheCodes && (hasNonText || !HasOnlyRoomCodesAndSpaces(text))) cacheCodes = false;
                if (cacheCodes) OneBotCodeCache.Cache(isGroup: true, groupId, codes, userId, senderName, messageId);
                if (!atBot) return;
                _ = Task.Run(() => HandleGroupMentionAsync(groupId, userId, senderName, messageId, text, rawEvent, hasNonText));
            }
            else if (messageType == "private")
            {
                // 私聊 E 类（有码 + 其他文字/图片等）不接管、只转发 AI：不缓存其中的码
                if (codes.Count > 0 && !hasNonText && HasOnlyRoomCodesAndSpaces(text))
                    OneBotCodeCache.Cache(isGroup: false, userId, codes, userId, senderName, messageId);
                _ = Task.Run(() => HandlePrivateAsync(userId, senderName, messageId, text, rawEvent, hasNonText));
            }
        }

        /// <summary>发送者显示名：群名片 → 昵称 → QQ 号。</summary>
        private static string GetSenderName(JsonElement root, long userId)
        {
            if (root.TryGetProperty("sender", out var sender) && sender.ValueKind == JsonValueKind.Object)
            {
                string card = GetString(sender, "card");
                if (card.Length > 0) return card;
                string nickname = GetString(sender, "nickname");
                if (nickname.Length > 0) return nickname;
            }
            return userId.ToString();
        }

        private static bool MarkMessage(long messageId)
        {
            if (messageId == 0) return true;
            lock (SeenLock)
            {
                if (!SeenMessages.Add(messageId)) return false;
                if (SeenMessages.Count > 10000) SeenMessages.Clear();
                return true;
            }
        }

        // ---------- 24h 房间码缓存（持久化到数据目录 code_cache.json） ----------

        private static List<CodeRef> SnapshotCodes(bool isGroup, long key)
        {
            var list = new List<CodeRef>();
            foreach (var e in OneBotCodeCache.Snapshot(isGroup, key))
                list.Add(new CodeRef { Code = e.Code, SenderId = e.SenderId, SenderName = e.SenderName, MessageId = e.MessageId });
            return list;
        }

        /// <summary>
        /// 死码复活检测：已命中死码缓存、本次只回“不存在”的码，后台静默重查（绕过死码缓存）；
        /// 若查到存活（exit 0，CheckService 会自动删除死码缓存）则另发一条在线语句。
        /// </summary>
        private async Task RecheckDeadCodesAsync(List<CodeRef> deadRefs, bool isGroup, long groupId, long userId, string userName, long messageId)
        {
            var seen = new HashSet<string>();
            foreach (var cr in deadRefs)
            {
                if (!seen.Add(cr.Code)) continue;
                if (!RecheckingCodes.TryAdd(cr.Code, 0)) continue;
                try
                {
                    if (!CheckService.IsDeadCodeCached(cr.Code)) continue;
                    var r = await CheckService.CheckAsync(cr.Code, priority: false, ignoreDeadCache: true);
                    if (r == null || !r.Alive) continue;
                    var a = new ActiveRoom
                    {
                        Code = cr.Code, Players = r.PlayerCount, MaxPlayers = r.MaxPlayers, Full = r.Full,
                        SenderId = cr.SenderId, SenderName = cr.SenderName, SenderMessageId = cr.MessageId,
                        HasAscent = r.HasAscent, Ascent = r.Ascent,
                        HasRunSettings = r.HasRunSettings, RunSettingsCustom = r.RunSettingsCustom,
                        HasMap = r.HasMap, MapSegment = r.MapSegment,
                        HasScene = r.HasScene, SceneName = r.SceneName,
                        HasRotation = r.HasRotation, RotationIndex = r.RotationIndex,
                        Biomes = r.Biomes, BiomeVariants = r.BiomeVariants,
                        HostName = r.HostName, HostSteamId = r.HostSteamId, PlayerNames = r.PlayerNames
                    };
                    string text = ReplySettings.Format(ReplySettings.SingleAlive, RoomVars(a, userId, userName, 1, messageId).ToArray());
                    if (isGroup) await SendGroupTextAsync(groupId, userId, messageId, text, quote: true);
                    else await SendPrivateTextAsync(userId, messageId, text);
                    Console.WriteLine($"[onebot] 死码复活 {cr.Code}，已发送在线语句");
                }
                catch (Exception ex) { Console.WriteLine($"[onebot] 死码复检失败 {cr.Code}: {ex.Message}"); }
                finally { RecheckingCodes.TryRemove(cr.Code, out _); }
            }
        }

        // ---------- 群聊 @ 处理 ----------

        private async Task HandleGroupMentionAsync(long groupId, long userId, string senderName, long messageId, string messageText, string rawEventJson, bool hasNonText)
        {
            await _handleLock.WaitAsync();
            try
            {
                bool bypass = OneBotPolicy.IsBypass(userId);

                // @ 消息本身附带房间码 → 只查这些码，不扫缓存（发送者=查询者）
                var directRefs = ExtractRoomCodes(messageText)
                    .Select(c => new CodeRef { Code = c, SenderId = userId, SenderName = senderName, MessageId = messageId }).ToList();
                bool direct = directRefs.Count > 0;

                // 触发规则（@ 信息已由 ExtractText 排除；图片/视频/语音等非文本段也算内容）：
                //   A. 仅 @ + 空格/无内容 → 本项目接管，扫群 24h 缓存多码查询
                //   B. @ + 文字/非文本内容但没有合规房间码 → 不调用本项目功能，完整事件转发下游 AI
                //   C. @ + 恰好一个合规房间码且只有码和空格 → 本项目单码查询
                //   D. @ + 多个合规房间码且只有码和空格 → 每个码按单码依次回复
                //   E. 有合规房间码但还有其他文字/非文本内容 → 不接管，完整事件转发下游 AI
                if (direct)
                {
                    if (hasNonText || !HasOnlyRoomCodesAndSpaces(messageText))
                    {
                        Console.WriteLine("[onebot] 群 @ 含房间码但还有其他文字/内容 → 转发下游 AI");
                        await AiBridge.TryForwardEventAsync(rawEventJson);
                        return;
                    }
                }
                else if (hasNonText || !string.IsNullOrWhiteSpace(messageText))
                {
                    Console.WriteLine("[onebot] 群 @ 有文字/内容但无合规房间码 → 转发下游 AI");
                    await AiBridge.TryForwardEventAsync(rawEventJson);
                    return;
                }

                var codeRefs = direct ? directRefs : SnapshotCodes(isGroup: true, groupId);
                bool multi = !direct || codeRefs.Select(x => x.Code).Distinct().Count() > 1;

                if (multi && !bypass && OneBotPolicy.GroupMultiCooldownSeconds > 0
                    && !OneBotPolicy.CheckGroupMulti(groupId, out int retryGroup))
                {
                    await SendGroupTextAsync(groupId, userId, messageId, GroupCooldownReply(retryGroup, userId, senderName, messageId), quote: true);
                    return;
                }

                if (!bypass && !CheckService.TryAcquireAccountSlot("qq:" + userId, out int retryAfter))
                {
                    await SendGroupTextAsync(groupId, userId, messageId, AccountCooldownReply(retryAfter, userId, senderName, messageId), quote: true);
                    return;
                }

                if (multi && !bypass) OneBotPolicy.MarkGroupMulti(groupId);

                if (direct && codeRefs.Count > 1)
                {
                    // D. 多个合规房间码且无其他文字 → 每个码按单码依次查询并回复
                    foreach (var cr in codeRefs)
                    {
                        var one = new List<CodeRef> { cr };
                        var (a1, total1, notice1) = await CheckCodesAsync(one, priority: bypass);
                        string reply1 = notice1 != null
                            ? FormatQuerier(notice1, userId, senderName, messageId)
                            : BuildReply(a1, total1, true, cr.Code, userId, senderName, messageId);
                        await SendGroupTextAsync(groupId, userId, messageId, reply1, quote: true);
                        if (CheckService.IsDeadCodeCached(cr.Code))
                            _ = Task.Run(() => RecheckDeadCodesAsync(one, isGroup: true, groupId, userId, senderName, messageId));
                    }
                    return;
                }

                var (actives, total, notice) = await CheckCodesAsync(codeRefs, priority: bypass);
                string singleCode = direct && codeRefs.Count == 1 ? codeRefs[0].Code : "";
                // 房间码查询回复：默认引用触发消息 + @触发者；模板里写 {reply}/{at} 可自定义（见 BuildMessageSegments）
                string replyText = notice != null
                    ? FormatQuerier(notice, userId, senderName, messageId)
                    : BuildReply(actives, total, direct, singleCode, userId, senderName, messageId);
                await SendGroupTextAsync(groupId, userId, messageId, replyText, quote: true);
                var deadRefs = codeRefs.Where(x => CheckService.IsDeadCodeCached(x.Code)).ToList();
                if (deadRefs.Count > 0) _ = Task.Run(() => RecheckDeadCodesAsync(deadRefs, isGroup: true, groupId, userId, senderName, messageId));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[onebot] 处理群 @ 消息失败: " + ex.Message);
            }
            finally
            {
                _handleLock.Release();
            }
        }

        // ---------- 私聊处理 ----------

        private async Task HandlePrivateAsync(long userId, string senderName, long messageId, string messageText, string rawEventJson, bool hasNonText)
        {
            await _handleLock.WaitAsync();
            try
            {
                bool bypass = OneBotPolicy.IsBypass(userId);
                var directRefs = ExtractRoomCodes(messageText)
                    .Select(c => new CodeRef { Code = c, SenderId = userId, SenderName = senderName, MessageId = messageId }).ToList();
                bool direct = directRefs.Count > 0;

                // 私聊与群 @ 相同规则（无 @ 段；图片/视频/语音等非文本段也算内容）：
                //   B 有文字/内容但无合规房间码 / E 有码但还有其他文字/内容 → 不调用本项目功能，转发下游 AI
                //   空格/无内容 → 本项目扫该用户 24h 缓存多码查询
                //   仅一个合规码和空格 → 单码查询；仅多个合规码和空格 → 每码按单码依次回复
                if (direct)
                {
                    if (hasNonText || !HasOnlyRoomCodesAndSpaces(messageText))
                    {
                        Console.WriteLine("[onebot] 私聊含房间码但还有其他文字/内容 → 转发下游 AI");
                        await AiBridge.TryForwardEventAsync(rawEventJson);
                        return;
                    }
                }
                else if (hasNonText || !string.IsNullOrWhiteSpace(messageText))
                {
                    Console.WriteLine("[onebot] 私聊有文字/内容但无合规房间码 → 转发下游 AI");
                    await AiBridge.TryForwardEventAsync(rawEventJson);
                    return;
                }

                if (!bypass && !CheckService.TryAcquireAccountSlot("qq:" + userId, out int retryAfter))
                {
                    await SendPrivateTextAsync(userId, messageId, AccountCooldownReply(retryAfter, userId, senderName, messageId));
                    return;
                }

                var codeRefs = direct ? directRefs : SnapshotCodes(isGroup: false, userId);

                if (direct && codeRefs.Count > 1)
                {
                    foreach (var cr in codeRefs)
                    {
                        var one = new List<CodeRef> { cr };
                        var (a1, total1, notice1) = await CheckCodesAsync(one, priority: bypass);
                        string reply1 = notice1 != null
                            ? FormatQuerier(notice1, userId, senderName, messageId)
                            : BuildReply(a1, total1, true, cr.Code, userId, senderName, messageId);
                        await SendPrivateTextAsync(userId, messageId, reply1);
                        if (CheckService.IsDeadCodeCached(cr.Code))
                            _ = Task.Run(() => RecheckDeadCodesAsync(one, isGroup: false, 0, userId, senderName, messageId));
                    }
                    return;
                }

                var (actives, total, notice) = await CheckCodesAsync(codeRefs, priority: bypass);
                string singleCode = direct && codeRefs.Count == 1 ? codeRefs[0].Code : "";
                string replyText = notice != null
                    ? FormatQuerier(notice, userId, senderName, messageId)
                    : BuildReply(actives, total, direct, singleCode, userId, senderName, messageId);
                await SendPrivateTextAsync(userId, messageId, replyText);
                var deadRefs = codeRefs.Where(x => CheckService.IsDeadCodeCached(x.Code)).ToList();
                if (deadRefs.Count > 0) _ = Task.Run(() => RecheckDeadCodesAsync(deadRefs, isGroup: false, 0, userId, senderName, messageId));
            }
            catch (Exception ex)
            {
                Console.WriteLine("[onebot] 处理私聊消息失败: " + ex.Message);
            }
            finally
            {
                _handleLock.Release();
            }
        }

        private sealed class ActiveRoom
        {
            public string Code = "";
            public int Players = -1;
            public int MaxPlayers = -1;
            public bool Full;
            public long SenderId;
            public string SenderName = "";
            public bool HasAscent;
            public int Ascent = -1;
            public bool HasRunSettings;
            public bool RunSettingsCustom;
            public bool HasMap;
            public int MapSegment = -1;
            public bool HasScene;
            public string SceneName = "";
            public long SenderMessageId;
            public bool HasRotation;
            public int RotationIndex = -1;
            public string[] Biomes = Array.Empty<string>();
            public string[] BiomeVariants = Array.Empty<string>();
            public string HostName = "";
            public string HostSteamId = "";
            public string[] PlayerNames = Array.Empty<string>();
        }

        private static string CooldownText(double seconds)
        {
            if (seconds >= 60 && Math.Abs(seconds % 60) < 0.0001) return (seconds / 60).ToString("0") + " 分钟";
            return seconds.ToString("0.#") + " 秒";
        }

        private static string SenderDisplay(string? name, long id)
        {
            if (!string.IsNullOrEmpty(name)) return name!;
            return id > 0 ? id.ToString() : "";
        }

        /// <summary>给通用模板（冷却/拥堵等，没有房间上下文）补上查询者/发送者占位符。</summary>
        private static string FormatQuerier(string template, long querierId, string querierName, long querierMessageId = 0)
        {
            string qName = SenderDisplay(querierName, querierId);
            string qId = querierId > 0 ? querierId.ToString() : "";
            return ReplySettings.Format(template,
                "querier", qName, "querierId", qId, "querierName", querierName ?? "",
                "sender", qName, "senderId", qId, "senderName", querierName ?? "",
                "at:querier", querierId > 0 ? "{at:" + querierId + "}" : "",
                "reply:querier", querierMessageId > 0 ? "{reply:" + querierMessageId + "}" : "");
        }

        private static string AccountCooldownReply(int retryAfter, long querierId, string querierName, long querierMessageId = 0)
            => FormatQuerier(ReplySettings.Format(ReplySettings.AccountCooldown,
                "cooldown", CooldownText(RoomSettings.AccountCooldownSeconds), "retry", retryAfter.ToString()), querierId, querierName, querierMessageId);

        private static string GroupCooldownReply(int retryAfter, long querierId, string querierName, long querierMessageId = 0)
            => FormatQuerier(ReplySettings.Format(ReplySettings.GroupCooldown,
                "cooldown", CooldownText(RoomSettings.GroupMultiCooldownSeconds), "retry", retryAfter.ToString()), querierId, querierName, querierMessageId);

        private async Task<(List<ActiveRoom> actives, int total, string? notice)> CheckCodesAsync(List<CodeRef> codeRefs, bool priority = false)
        {
            var distinct = new List<CodeRef>();
            var seen = new HashSet<string>();
            foreach (var cr in codeRefs)
            {
                if (seen.Add(cr.Code))
                {
                    distinct.Add(cr);
                    if (distinct.Count >= MaxCodesPerQuery) break;
                }
            }

            // 死码一旦进过负缓存：不再查询，只查其余码
            var toQuery = new List<CodeRef>();
            foreach (var cr in distinct)
                if (!CheckService.IsDeadCodeCached(cr.Code)) toQuery.Add(cr);

            async Task<(CodeRef cr, RoomCheckResult? r)> CheckOneAsync(CodeRef cr)
            {
                try { return (cr, await CheckService.CheckAsync(cr.Code, priority)); }
                catch (Exception ex) { Console.WriteLine($"[onebot] 查码 {cr.Code} 失败: {ex.Message}"); return (cr, null); }
            }

            // 所有待查码同时入队（实际并发度由「查房并发数」设置决定）
            var results = await Task.WhenAll(toQuery.Select(CheckOneAsync));
            var actives = new List<ActiveRoom>();
            string? notice = null;
            foreach (var (cr, r) in results)
            {
                if (r == null) continue;
                if (r.Overloaded) { notice ??= ReplySettings.Overload; continue; }
                if (!r.Alive) continue;
                actives.Add(new ActiveRoom
                {
                    Code = cr.Code,
                    Players = r.PlayerCount,
                    MaxPlayers = r.MaxPlayers,
                    Full = r.Full,
                    SenderId = cr.SenderId,
                    SenderName = cr.SenderName,
                    HasAscent = r.HasAscent,
                    Ascent = r.Ascent,
                    HasRunSettings = r.HasRunSettings,
                    RunSettingsCustom = r.RunSettingsCustom,
                    HasMap = r.HasMap,
                    MapSegment = r.MapSegment,
                    HasScene = r.HasScene,
                    SceneName = r.SceneName,
                    SenderMessageId = cr.MessageId,
                    HasRotation = r.HasRotation,
                    RotationIndex = r.RotationIndex,
                    Biomes = r.Biomes,
                    BiomeVariants = r.BiomeVariants,
                    HostName = r.HostName,
                    HostSteamId = r.HostSteamId,
                    PlayerNames = r.PlayerNames
                });
            }
            return (actives, distinct.Count, notice);
        }

        private static string PlayersText(int players)
        {
            // 人数拿不到（-1）时不显示内容；满房人数已按 ROOMCHECK_MAX_PLAYERS（默认 4）填充
            if (players < 0) return "";
            return players + "人";
        }

        private static List<string> BaseVars(long querierId, string querierName, int count)
        {
            string qName = SenderDisplay(querierName, querierId);
            string qId = querierId > 0 ? querierId.ToString() : "";
            return new List<string>
            {
                "count", count.ToString(),
                "querier", qName, "querierId", qId, "querierName", querierName ?? ""
            };
        }

        private static string JoinList(string[]? items, bool hideable)
        {
            if (items == null || items.Length == 0) return "";
            var parts = new List<string>();
            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(it)) continue;
                if (hideable && Translations.IsHidden(it)) continue;
                parts.Add(Translations.Translate(it));
            }
            return string.Join("/", parts);
        }

        private static List<string> RoomVars(ActiveRoom a, long querierId, string querierName, int count, long querierMessageId = 0)
        {
            var kv = BaseVars(querierId, querierName, count);
            AddRoomVars(kv, a.Code, a.Players, a.SenderId, a.SenderName,
                a.HasAscent, a.Ascent, a.HasRunSettings, a.RunSettingsCustom, a.HasMap, a.MapSegment,
                a.HasScene, a.SceneName, a.Biomes, a.BiomeVariants, a.RotationIndex,
                querierId, querierMessageId, a.SenderMessageId, a.MaxPlayers, a.HostName, a.HostSteamId, a.PlayerNames, a.Full);
            return kv;
        }

        private static void AddRoomVars(List<string> kv, string code, int players, long senderId, string senderName,
            bool hasAscent, int ascent, bool hasRunSettings, bool runSettingsCustom, bool hasMap, int mapSegment,
            bool hasScene = false, string sceneName = "", string[]? biomes = null, string[]? variants = null, int rotationIndex = -1,
            long querierId = 0, long querierMessageId = 0, long senderMessageId = 0, int maxPlayers = -1,
            string hostName = "", string hostSteamId = "", string[]? playerNames = null, bool full = false)
        {
            string sName = SenderDisplay(senderName, senderId);
            string sId = senderId > 0 ? senderId.ToString() : "";
            // 场景是机场（大厅）时不输出地图段/难度相关参数：{map}/{mapRaw}/{ascent}/{difficulty}/{customRun}/{runSettings} 都为空
            bool inAirport = hasScene && string.Equals(sceneName, "Airport", StringComparison.OrdinalIgnoreCase);
            bool mapAvail = hasMap && !inAirport;
            bool ascentAvail = hasAscent && !inAirport;
            bool rsAvail = hasRunSettings && !inAirport;
            // 当前地图：优先用轮替群系表里该段的实际群系（如 Level_155 段1 = Roots 森蕈），否则退回通用 Segment 名
            string rawMap = "";
            if (mapAvail)
            {
                if (biomes != null && mapSegment >= 0 && mapSegment < biomes.Length && !string.IsNullOrEmpty(biomes[mapSegment]))
                    rawMap = biomes[mapSegment];
                else
                    rawMap = PeakGameData.SegmentName(mapSegment);
            }
            string rawScene = hasScene && !string.IsNullOrEmpty(sceneName) ? sceneName : "";
            kv.Add("code"); kv.Add(code);
            kv.Add("players"); kv.Add(full ? "满人" : (players >= 0 ? players.ToString() : ""));
            string playersText = full ? "满人" : PlayersText(players);
            string maxPlayersText = full ? "满人" : (maxPlayers > 0 ? maxPlayers + "人" : "");
            // {PlayerNumber} = 当前人数/人数上限（如 4/20）；任一条件不满足时回「未知」；满房显示 满人（不显示数字）
            string playerNumber = full ? "满人" : ((players >= 0 && maxPlayers > 0) ? players + "/" + maxPlayers : "未知");
            kv.Add("playersText"); kv.Add(playersText);
            kv.Add("maxPlayers"); kv.Add(full ? "满人" : (maxPlayers > 0 ? maxPlayers.ToString() : ""));
            kv.Add("maxPlayersText"); kv.Add(maxPlayersText);
            kv.Add("PlayerNumber"); kv.Add(playerNumber);
            kv.Add("playernumber"); kv.Add(playerNumber);
            kv.Add("full"); kv.Add(full ? "是" : "");
            kv.Add("host"); kv.Add(hostName ?? "");
            kv.Add("hostName"); kv.Add(hostName ?? "");
            kv.Add("hostId"); kv.Add(hostSteamId ?? "");
            kv.Add("playerNames"); kv.Add(playerNames == null || playerNames.Length == 0 ? "" : string.Join("、", playerNames));
            kv.Add("sender"); kv.Add(sName);
            kv.Add("senderId"); kv.Add(sId);
            kv.Add("senderName"); kv.Add(senderName ?? "");
            kv.Add("ascent"); kv.Add(ascentAvail ? PeakGameData.AscentText(true, ascent) : "");
            kv.Add("difficulty"); kv.Add(ascentAvail ? Translations.Translate(PeakGameData.DifficultyText(true, ascent)) : "");
            kv.Add("customRun"); kv.Add(!rsAvail ? "" : (runSettingsCustom ? "是" : "否"));
            kv.Add("runSettings"); kv.Add(rsAvail ? PeakGameData.RunSettingsText(true, runSettingsCustom) : "");
            kv.Add("map"); kv.Add(mapAvail ? Translations.Translate(rawMap) : "");
            kv.Add("mapRaw"); kv.Add(rawMap);
            kv.Add("scene"); kv.Add(hasScene && !string.IsNullOrEmpty(sceneName) ? Translations.Translate(rawScene) : "");
            kv.Add("sceneRaw"); kv.Add(rawScene);
            kv.Add("rotationIndex"); kv.Add(rotationIndex >= 0 ? rotationIndex.ToString() : "");
            kv.Add("biomes"); kv.Add(JoinList(biomes, hideable: true));
            kv.Add("biomesRaw"); kv.Add(biomes == null ? "" : string.Join("/", biomes));
            kv.Add("variants"); kv.Add(JoinList(variants, hideable: false));
            kv.Add("variantsRaw"); kv.Add(variants == null ? "" : string.Join("/", variants));
            // 消息段标记与人的搭配：{at:querier}/{reply:querier} 指向查询者，{at:sender}/{reply:sender} 指向该房间码发送者
            kv.Add("at:querier"); kv.Add(querierId > 0 ? "{at:" + querierId + "}" : "");
            kv.Add("reply:querier"); kv.Add(querierMessageId > 0 ? "{reply:" + querierMessageId + "}" : "");
            kv.Add("at:sender"); kv.Add(senderId > 0 ? "{at:" + senderId + "}" : "");
            kv.Add("reply:sender"); kv.Add(senderMessageId > 0 ? "{reply:" + senderMessageId + "}" : "");
        }

        private static string BuildReply(List<ActiveRoom> actives, int total, bool direct, string singleCode,
            long querierId, string querierName, long querierMessageId = 0)
        {
            // 只显示人数，不显示「已满」字样；消息本身直接带且只带一个房间码时回单码文案
            if (direct && total == 1)
            {
                if (actives.Count != 1)
                {
                    var kv = BaseVars(querierId, querierName, total);
                    AddRoomVars(kv, singleCode, -1, querierId, querierName, false, -1, false, false, false, -1,
                        querierId: querierId, querierMessageId: querierMessageId, senderMessageId: querierMessageId);
                    return ReplySettings.Format(ReplySettings.SingleDead, kv.ToArray());
                }
                var a = actives[0];
                return ReplySettings.Format(ReplySettings.SingleAlive, RoomVars(a, querierId, querierName, total, querierMessageId).ToArray());
            }

            if (actives.Count > 0)
            {
                var sb = new StringBuilder(ReplySettings.Format(ReplySettings.ActiveHeader, BaseVars(querierId, querierName, actives.Count).ToArray()));
                foreach (var a in actives)
                    sb.Append('\n').Append(ReplySettings.Format(ReplySettings.ActiveLine, RoomVars(a, querierId, querierName, actives.Count, querierMessageId).ToArray()));
                return sb.ToString();
            }
            return ReplySettings.Format(ReplySettings.NoActive, BaseVars(querierId, querierName, 0).ToArray());
        }

        // ---------- 发送 ----------

        private static Dictionary<string, object?> ReplySeg(long messageId)
            => new() { ["type"] = "reply", ["data"] = new Dictionary<string, object?> { ["id"] = messageId.ToString() } };

        private static Dictionary<string, object?> AtSeg(long qq)
            => new() { ["type"] = "at", ["data"] = new Dictionary<string, object?> { ["qq"] = qq.ToString() } };

        private static Dictionary<string, object?> TextSeg(string text)
            => new() { ["type"] = "text", ["data"] = new Dictionary<string, object?> { ["text"] = text } };

        /// <summary>
        /// 把渲染好的文本切成 OneBot 消息段。默认（没有显式标记）：群聊 = 引用 + @触发者 + 换行+文本，私聊 = 引用 + 文本；
        /// 模板里出现以下标记则按位置插入对应段（不再自动加默认的引用和@）：
        ///   {reply} 引用触发消息；{reply:消息ID} 引用指定消息（如 {reply:sender} 渲染后变成这个）；
        ///   {at} @触发者；{at:QQ号} @指定人（如 {at:sender}）。
        /// </summary>
        private static List<object> BuildMessageSegments(string? text, long userId, long messageId, bool group, bool defaultQuote)
        {
            text ??= "";
            var segs = new List<object>();
            var sb = new StringBuilder();
            int pos = 0;
            while (pos < text.Length)
            {
                int best = -1, kind = 0, end = -1;
                long target = 0;

                int r = text.IndexOf("{reply}", pos, StringComparison.OrdinalIgnoreCase);
                if (r >= 0) { best = r; kind = 1; end = r + "{reply}".Length; target = messageId; }

                int a = text.IndexOf("{at}", pos, StringComparison.OrdinalIgnoreCase);
                if (a >= 0 && (best < 0 || a < best)) { best = a; kind = 2; end = a + "{at}".Length; target = userId; }

                int aq = text.IndexOf("{at:", pos, StringComparison.OrdinalIgnoreCase);
                if (aq >= 0)
                {
                    int close = text.IndexOf('}', aq);
                    if (close > aq + 4 && long.TryParse(text.Substring(aq + 4, close - aq - 4).Trim(), out long qq) && qq > 0
                        && (best < 0 || aq < best))
                    {
                        best = aq; kind = 2; end = close + 1; target = qq;
                    }
                }

                int rq = text.IndexOf("{reply:", pos, StringComparison.OrdinalIgnoreCase);
                if (rq >= 0)
                {
                    int close = text.IndexOf('}', rq);
                    if (close > rq + 7 && long.TryParse(text.Substring(rq + 7, close - rq - 7).Trim(), out long rid) && rid != 0
                        && (best < 0 || rq < best))
                    {
                        best = rq; kind = 1; end = close + 1; target = rid;
                    }
                }

                if (best < 0)
                {
                    sb.Append(text, pos, text.Length - pos);
                    break;
                }
                if (best > pos) sb.Append(text, pos, best - pos);
                if (sb.Length > 0) { segs.Add(TextSeg(sb.ToString())); sb.Clear(); }
                if (kind == 1) { if (target != 0) segs.Add(ReplySeg(target)); }
                else { if (group && target > 0) segs.Add(AtSeg(target)); }   // 私聊不支持 @ 段，跳过
                pos = end;
            }
            if (sb.Length > 0)
            {
                string tail = sb.ToString();
                if (!group) tail = tail.TrimStart('\n');   // 私聊跳过 @ 段后，去掉模板前缀换行
                if (tail.Length > 0) segs.Add(TextSeg(tail));
            }
            if (segs.Count == 0) segs.Add(TextSeg(""));
            return segs;
        }

        private async Task SendGroupTextAsync(long groupId, long userId, long messageId, string text, bool quote)
        {
            var message = BuildMessageSegments(text, userId, messageId, group: true, defaultQuote: quote);

            try
            {
                var resp = await CallActionAsync("send_group_msg", new Dictionary<string, object?>
                {
                    ["group_id"] = groupId,
                    ["message"] = message
                });
                string status = GetString(resp, "status");
                long retcode = GetLong(resp, "retcode");
                if (status != "ok" && retcode != 0)
                    Console.WriteLine($"[onebot] send_group_msg retcode={retcode} status={status}");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[onebot] send_group_msg 失败: " + ex.Message);
            }
        }

        private async Task SendPrivateTextAsync(long userId, long messageId, string text)
        {
            var message = BuildMessageSegments(text, userId, messageId, group: false, defaultQuote: true);

            try
            {
                var resp = await CallActionAsync("send_private_msg", new Dictionary<string, object?>
                {
                    ["user_id"] = userId,
                    ["message"] = message
                });
                string status = GetString(resp, "status");
                long retcode = GetLong(resp, "retcode");
                if (status != "ok" && retcode != 0)
                    Console.WriteLine($"[onebot] send_private_msg retcode={retcode} status={status}");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[onebot] send_private_msg 失败: " + ex.Message);
            }
        }

        private async Task<JsonElement> CallActionAsync(string action, Dictionary<string, object?> parameters)
        {
            string echo = "rc-" + Interlocked.Increment(ref _echoSeq) + "-" + Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[echo] = tcs;

            var payload = new Dictionary<string, object?>
            {
                ["action"] = action,
                ["params"] = parameters,
                ["echo"] = echo
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);

            await _sendLock.WaitAsync();
            try
            {
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _pending.TryRemove(echo, out _);
                throw new Exception("发送 action 失败: " + ex.Message);
            }
            finally { _sendLock.Release(); }

            var winner = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            if (winner != tcs.Task)
            {
                _pending.TryRemove(echo, out _);
                throw new TimeoutException($"action {action} 超时");
            }
            return await tcs.Task;
        }

        // ---------- 解析 ----------

        private static bool CodeStrict
            => (Environment.GetEnvironmentVariable("ROOMCHECK_CODE_STRICT") ?? "").Trim() != "0";

        /// <summary>PEAK 房间码格式：区域字母 A-P + 平台/模组字母 A-Z + 6 位 A-Z/2-9。</summary>
        private static bool IsPeakRoomCode(string c)
        {
            if (c.Length != 8) return false;
            if (c[0] < 'A' || c[0] > 'P') return false;
            if (c[1] < 'A' || c[1] > 'Z') return false;
            for (int i = 2; i < 8; i++)
            {
                char ch = c[i];
                bool ok = (ch >= 'A' && ch <= 'Z') || (ch >= '2' && ch <= '9');
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>消息是否包含非文本内容段（图片/视频/语音/表情/文件/合并转发等；at/text/reply 不算）。</summary>
        private static bool HasNonTextContent(JsonElement root)
        {
            if (!root.TryGetProperty("message", out var msg)) return false;
            if (msg.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in msg.EnumerateArray())
                {
                    string type = GetString(seg, "type");
                    if (type == "at" || type == "text" || type == "reply") continue;
                    return true;
                }
                return false;
            }
            if (msg.ValueKind == JsonValueKind.String)
            {
                string s = msg.GetString() ?? "";
                foreach (Match m in CqCodeRegex.Matches(s))
                {
                    string code = m.Value;
                    if (code.StartsWith("[CQ:at,", StringComparison.OrdinalIgnoreCase)) continue;
                    if (code.StartsWith("[CQ:reply,", StringComparison.OrdinalIgnoreCase)) continue;
                    return true;
                }
            }
            return false;
        }

        /// <summary>文本（@ 信息已被 ExtractText 排除）是否只包含合规房间码和空白字符。</summary>
        private static bool HasOnlyRoomCodesAndSpaces(string text)
        {
            bool strict = CodeStrict;
            var sb = new StringBuilder();
            int last = 0;
            foreach (Match m in RoomCodeRegex.Matches(text))
            {
                string c = m.Groups[1].Value;
                if (strict && !IsPeakRoomCode(c)) continue;
                sb.Append(text, last, m.Index - last);
                last = m.Index + m.Length;
            }
            sb.Append(text, last, text.Length - last);
            return string.IsNullOrWhiteSpace(sb.ToString());
        }

        private static List<string> ExtractRoomCodes(string text)
        {
            var codes = new List<string>();
            if (string.IsNullOrEmpty(text)) return codes;
            var seen = new HashSet<string>();
            bool strict = CodeStrict;
            foreach (Match m in RoomCodeRegex.Matches(text))
            {
                string c = m.Groups[1].Value;
                if (strict && !IsPeakRoomCode(c)) continue;
                if (seen.Add(c)) codes.Add(c);
            }
            return codes;
        }

        private static bool IsAtBot(JsonElement root, long selfId)
        {
            string target = selfId.ToString();
            if (root.TryGetProperty("message", out var msg))
            {
                if (msg.ValueKind == JsonValueKind.Array)
                {
                    foreach (var seg in msg.EnumerateArray())
                    {
                        if (GetString(seg, "type") != "at") continue;
                        if (!seg.TryGetProperty("data", out var data)) continue;
                        if (GetString(data, "qq") == target) return true;
                    }
                }
                else if (msg.ValueKind == JsonValueKind.String)
                {
                    string s = msg.GetString() ?? "";
                    if (s.Contains($"[CQ:at,qq={selfId}]") || s.Contains($"[CQ:at,qq={selfId},")) return true;
                }
            }
            return false;
        }

        private static string ExtractText(JsonElement messageObj)
        {
            if (messageObj.TryGetProperty("message", out var msg))
            {
                if (msg.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var seg in msg.EnumerateArray())
                    {
                        if (GetString(seg, "type") == "text" && seg.TryGetProperty("data", out var d))
                        {
                            string t = GetString(d, "text");
                            if (t.Length > 0)
                            {
                                // 文本段之间加分隔，避免跨段拼出假的 8 位码
                                if (sb.Length > 0) sb.Append('\n');
                                sb.Append(t);
                            }
                        }
                    }
                    return sb.ToString();
                }
                if (msg.ValueKind == JsonValueKind.String)
                    return CqCodeRegex.Replace(msg.GetString() ?? "", " ");   // CQ 码里的 URL/参数不算聊天文本
            }
            return GetString(messageObj, "raw_message");
        }

        private static string GetString(JsonElement el, string name)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
                if (v.ValueKind == JsonValueKind.Number) return v.ToString();
            }
            return "";
        }

        private static long GetLong(JsonElement el, string name)
        {
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l)) return l;
                if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long l2)) return l2;
            }
            return 0;
        }
    }
}
