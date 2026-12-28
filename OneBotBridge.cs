using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PeakRoomStatus
{
    /// <summary>
    /// OneBot 11 正向 WebSocket 客户端：
    ///   - 环境变量 ONEBOT_WS_URL（如 ws://127.0.0.1:3001）启用；ONEBOT_ACCESS_TOKEN 可选
    ///   - 本地滚动缓存 24 小时内的群聊/私聊消息（不限制条数，按时间清理）
    ///   - 群里被 @ 时：@ 消息本身带 8 位大写字母/数字房间码 → 只查该码；否则扫本群 24h 缓存里的房间码
    ///   - 私聊：只查该用户 24h 内发过的房间码
    ///   - 活跃房间回复格式：每行 "当前活跃房间:房间码"
    /// </summary>
    internal static class OneBotBridge
    {
        private static readonly object _ctlLock = new();
        private static CancellationTokenSource? _cts;
        private static volatile string _url = "";
        private static volatile string _token = "";
        private static volatile bool _connected;
        private static volatile string _lastError = "";

        public static void StartIfConfigured()
        {
            var (url, token) = LoadConfig();
            lock (_ctlLock) { ApplyLocked(url, token, announce: false); }
        }

        /// <summary>
        /// 网页修改配置：持久化到 onebot.config.json 并立即重连。
        /// token 为空字符串时保持原 token（不修改）；clearToken=true 时清空 token。
        /// </summary>
        public static void UpdateConfig(string url, string? token, bool clearToken = false)
        {
            url = (url ?? "").Trim();
            lock (_ctlLock)
            {
                string newToken = clearToken ? "" : (string.IsNullOrWhiteSpace(token) ? _token : token.Trim());
                SaveConfig(url, newToken);
                ApplyLocked(url, newToken, announce: true);
            }
        }

        /// <summary>给网页用的状态：不返回 token 明文，只返回是否已设置。</summary>
        public static object GetState()
            => new Dictionary<string, object?>
            {
                ["url"] = _url,
                ["hasToken"] = _token.Length > 0,
                ["connected"] = _connected,
                ["error"] = _lastError
            };

        private static void ApplyLocked(string url, string token, bool announce)
        {
            try { _cts?.Cancel(); } catch { }
            _cts = new CancellationTokenSource();
            _url = url;
            _token = token;
            _connected = false;
            _lastError = "";
            if (url.Length == 0) return;
            var ct = _cts.Token;
            Console.WriteLine($"[onebot] {(announce ? "配置已更新" : "已启用")}：{url}");
            _ = Task.Run(() => RunLoopAsync(url, token, ct));
        }

        private static (string url, string token) LoadConfig()
        {
            try
            {
                string path = ConfigFile;
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var root = doc.RootElement;
                    string u = root.TryGetProperty("url", out var ue) && ue.ValueKind == JsonValueKind.String ? ue.GetString() ?? "" : "";
                    string t = root.TryGetProperty("token", out var te) && te.ValueKind == JsonValueKind.String ? te.GetString() ?? "" : "";
                    if (u.Trim().Length > 0 || t.Trim().Length > 0)
                        return (u.Trim(), t.Trim());
                }
            }
            catch (Exception ex) { Console.WriteLine("[onebot] 读取配置文件失败: " + ex.Message); }

            return ((Environment.GetEnvironmentVariable("ONEBOT_WS_URL") ?? "").Trim(),
                    (Environment.GetEnvironmentVariable("ONEBOT_ACCESS_TOKEN") ?? "").Trim());
        }

        private static void SaveConfig(string url, string token)
        {
            try
            {
                string path = ConfigFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var cfg = new Dictionary<string, string?> { ["url"] = url, ["token"] = token };
                File.WriteAllText(path, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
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
                    _connected = true;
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
                    _connected = false;
                    try { ws?.Dispose(); } catch { }
                }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }
    }

    internal sealed class OneBotConnection
    {
        private static readonly Regex RoomCodeRegex =
            new(@"(?<![A-Za-z0-9])([A-Z0-9]{8})(?![A-Za-z0-9])", RegexOptions.Compiled);
        private static readonly Regex CqCodeRegex = new(@"\[CQ:[^\]]*\]", RegexOptions.Compiled);

        private const long WindowSeconds = 24 * 3600;
        private const int MaxCodesPerQuery = 50;   // 单次触发最多查多少个不同的码（缓存不限制条数）

        private readonly ClientWebSocket _ws;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly SemaphoreSlim _handleLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();

        // 只缓存房间码：key(群/私聊用户) → (房间码 → unix 过期时间)，每个码各自 24h
        private readonly object _cacheLock = new();
        private readonly Dictionary<long, Dictionary<string, long>> _groupCodes = new();
        private readonly Dictionary<long, Dictionary<string, long>> _privateCodes = new();

        // 事件去重（同一条消息重复推送只处理一次；不是聊天记录缓存）
        private readonly object _seenLock = new();
        private readonly HashSet<long> _seenMessages = new();

        private long _selfId;
        private int _echoSeq;
        private volatile bool _closed;

        public OneBotConnection(ClientWebSocket ws) => _ws = ws;

        public async Task RunAsync()
        {
            var buffer = new byte[64 * 1024];
            var ms = new MemoryStream();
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
            if (selfId == 0) return;

            long userId = GetLong(root, "user_id");
            if (userId == selfId) return;   // 忽略自己发的

            long messageId = GetLong(root, "message_id");
            string text = ExtractText(root);

            if (!MarkMessage(messageId)) return;   // 同一条消息重复推送只处理一次

            // 每条新消息都尝试提取：只有符合规则的房间码才会被缓存（不存聊天文本）
            var codes = ExtractRoomCodes(text);

            if (messageType == "group")
            {
                long groupId = GetLong(root, "group_id");
                if (groupId == 0) return;
                if (codes.Count > 0) CacheCodes(_groupCodes, groupId, codes);
                if (!IsAtBot(root, selfId)) return;
                _ = Task.Run(() => HandleGroupMentionAsync(groupId, userId, messageId, text));
            }
            else if (messageType == "private")
            {
                if (codes.Count > 0) CacheCodes(_privateCodes, userId, codes);
                _ = Task.Run(() => HandlePrivateAsync(userId, messageId, text));
            }
        }

        private bool MarkMessage(long messageId)
        {
            if (messageId == 0) return true;
            lock (_seenLock)
            {
                if (!_seenMessages.Add(messageId)) return false;
                if (_seenMessages.Count > 10000) _seenMessages.Clear();
                return true;
            }
        }

        // ---------- 24h 房间码缓存（只存码，不存消息文本） ----------

        /// <summary>缓存提取到的房间码：每个码独立 24h 过期；同一码再次出现会刷新过期时间。</summary>
        private void CacheCodes(Dictionary<long, Dictionary<string, long>> dict, long key, IEnumerable<string> codes)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expiry = now + (long)Math.Max(1, RoomSettings.CodeCacheTtlSeconds);
            lock (_cacheLock)
            {
                if (!dict.TryGetValue(key, out var map))
                {
                    map = new Dictionary<string, long>();
                    dict[key] = map;
                }
                foreach (var code in codes) map[code] = expiry;
                PruneCodeCacheLocked(dict, now);
            }
        }

        private static void PruneCodeCacheLocked(Dictionary<long, Dictionary<string, long>> dict, long now)
        {
            List<long>? emptyKeys = null;
            foreach (var kv in dict)
            {
                var expired = kv.Value.Where(p => p.Value <= now).Select(p => p.Key).ToList();
                foreach (var c in expired) kv.Value.Remove(c);
                if (kv.Value.Count == 0) (emptyKeys ??= new List<long>()).Add(kv.Key);
            }
            if (emptyKeys != null)
                foreach (var k in emptyKeys) dict.Remove(k);
        }

        /// <summary>取出该群/私聊用户 24h 内缓存的所有房间码（已过期的顺手清掉）。</summary>
        private List<string> SnapshotCodes(Dictionary<long, Dictionary<string, long>> dict, long key)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_cacheLock)
            {
                PruneCodeCacheLocked(dict, now);
                if (!dict.TryGetValue(key, out var map) || map.Count == 0) return new List<string>();
                return map.Keys.ToList();
            }
        }

        // ---------- 群聊 @ 处理 ----------

        private async Task HandleGroupMentionAsync(long groupId, long userId, long messageId, string messageText)
        {
            await _handleLock.WaitAsync();
            try
            {
                bool bypass = OneBotPolicy.IsBypass(userId);

                // @ 消息本身附带房间码 → 只查这些码，不扫缓存
                var codes = ExtractRoomCodes(messageText);
                bool direct = codes.Count > 0;
                if (!direct)
                    codes = SnapshotCodes(_groupCodes, groupId);
                bool multi = !direct || codes.Distinct().Count() > 1;

                if (multi && !bypass && OneBotPolicy.GroupMultiCooldownSeconds > 0
                    && !OneBotPolicy.CheckGroupMulti(groupId, out int retryGroup))
                {
                    await SendGroupTextAsync(groupId, userId, messageId, GroupCooldownReply(retryGroup), quote: true);
                    return;
                }

                if (!bypass && !CheckService.TryAcquireAccountSlot("qq:" + userId, out int retryAfter))
                {
                    await SendGroupTextAsync(groupId, userId, messageId, AccountCooldownReply(retryAfter), quote: true);
                    return;
                }

                if (multi && !bypass) OneBotPolicy.MarkGroupMulti(groupId);

                var (actives, total, notice) = await CheckCodesAsync(codes, priority: bypass);
                string singleCode = direct && codes.Count == 1 ? codes[0] : "";
                // 房间码查询回复：引用触发消息 + @触发者；单码回复仅限消息本身直接带的单码
                await SendGroupTextAsync(groupId, userId, messageId, notice ?? BuildReply(actives, total, direct, singleCode), quote: true);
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

        private async Task HandlePrivateAsync(long userId, long messageId, string messageText)
        {
            await _handleLock.WaitAsync();
            try
            {
                bool bypass = OneBotPolicy.IsBypass(userId);
                if (!bypass && !CheckService.TryAcquireAccountSlot("qq:" + userId, out int retryAfter))
                {
                    await SendPrivateTextAsync(userId, messageId, AccountCooldownReply(retryAfter));
                    return;
                }

                var codes = ExtractRoomCodes(messageText);
                bool direct = codes.Count > 0;
                if (!direct)
                    codes = SnapshotCodes(_privateCodes, userId);

                var (actives, total, notice) = await CheckCodesAsync(codes, priority: bypass);
                string singleCode = direct && codes.Count == 1 ? codes[0] : "";
                await SendPrivateTextAsync(userId, messageId, notice ?? BuildReply(actives, total, direct, singleCode));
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
            public bool Full;
        }

        private static string CooldownText(double seconds)
        {
            if (seconds >= 60 && Math.Abs(seconds % 60) < 0.0001) return (seconds / 60).ToString("0") + " 分钟";
            return seconds.ToString("0.#") + " 秒";
        }

        private static string AccountCooldownReply(int retryAfter)
            => ReplySettings.Format(ReplySettings.AccountCooldown,
                "cooldown", CooldownText(RoomSettings.AccountCooldownSeconds), "retry", retryAfter.ToString());

        private static string GroupCooldownReply(int retryAfter)
            => ReplySettings.Format(ReplySettings.GroupCooldown,
                "cooldown", CooldownText(RoomSettings.GroupMultiCooldownSeconds), "retry", retryAfter.ToString());

        private async Task<(List<ActiveRoom> actives, int total, string? notice)> CheckCodesAsync(List<string> codes, bool priority = false)
        {
            var distinct = codes.Distinct().Take(MaxCodesPerQuery).ToList();

            // 死码一旦进过负缓存：不再查询，只查其余码
            var toQuery = new List<string>();
            foreach (var c in distinct)
                if (!CheckService.IsDeadCodeCached(c)) toQuery.Add(c);

            async Task<(string code, RoomCheckResult? r)> CheckOneAsync(string code)
            {
                try { return (code, await CheckService.CheckAsync(code, priority)); }
                catch (Exception ex) { Console.WriteLine($"[onebot] 查码 {code} 失败: {ex.Message}"); return (code, null); }
            }

            // 所有待查码同时入队（实际并发度由「查房并发数」设置决定，默认 1 = 串行）
            var results = await Task.WhenAll(toQuery.Select(CheckOneAsync));
            var actives = new List<ActiveRoom>();
            string? notice = null;
            foreach (var (code, r) in results)
            {
                if (r == null) continue;
                if (r.Overloaded) { notice ??= ReplySettings.Overload; continue; }
                if (r.Alive) actives.Add(new ActiveRoom { Code = code, Players = r.PlayerCount, Full = r.Full });
            }
            return (actives, distinct.Count, notice);
        }

        private static string PlayersText(int players)
        {
            // 满房人数：GameFull 不回传人数时已按 ROOMCHECK_MAX_PLAYERS（默认 4）填充
            if (players < 0) return ReplySettings.PlayersUnknown;
            return players + "人";
        }

        private static string BuildReply(List<ActiveRoom> actives, int total, bool direct, string singleCode)
        {
            // 只显示人数，不显示「已满」字样；消息本身直接带且只带一个房间码时回单码文案
            if (direct && total == 1)
            {
                if (actives.Count != 1)
                    return ReplySettings.Format(ReplySettings.SingleDead, "code", singleCode);
                var a = actives[0];
                return ReplySettings.Format(ReplySettings.SingleAlive,
                    "code", a.Code, "players", a.Players >= 0 ? a.Players.ToString() : "?",
                    "playersText", PlayersText(a.Players));
            }

            if (actives.Count > 0)
            {
                var sb = new StringBuilder(ReplySettings.Format(ReplySettings.ActiveHeader, "count", actives.Count.ToString()));
                foreach (var a in actives)
                    sb.Append('\n').Append(ReplySettings.Format(ReplySettings.ActiveLine,
                        "code", a.Code, "players", a.Players >= 0 ? a.Players.ToString() : "?",
                        "playersText", PlayersText(a.Players)));
                return sb.ToString();
            }
            return ReplySettings.NoActive;
        }

        // ---------- 发送 ----------

        private async Task SendGroupTextAsync(long groupId, long userId, long messageId, string text, bool quote)
        {
            var message = new List<object>();
            if (quote && messageId != 0)
            {
                message.Add(new Dictionary<string, object?>
                {
                    ["type"] = "reply",
                    ["data"] = new Dictionary<string, object?> { ["id"] = messageId.ToString() }
                });
            }
            message.Add(new Dictionary<string, object?>
            {
                ["type"] = "at",
                ["data"] = new Dictionary<string, object?> { ["qq"] = userId.ToString() }
            });
            message.Add(new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["data"] = new Dictionary<string, object?> { ["text"] = "\n" + text }
            });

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
            var message = new List<object>();
            if (messageId != 0)
            {
                message.Add(new Dictionary<string, object?>
                {
                    ["type"] = "reply",
                    ["data"] = new Dictionary<string, object?> { ["id"] = messageId.ToString() }
                });
            }
            message.Add(new Dictionary<string, object?>
            {
                ["type"] = "text",
                ["data"] = new Dictionary<string, object?> { ["text"] = text }
            });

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
