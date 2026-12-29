using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ExitGames.Client.Photon;
using Photon.Realtime;

namespace PeakRoomStatus
{
    internal sealed class RoomProbeOutcome
    {
        public int ExitCode;
        public string Detail = "";
        public bool NeedReset;
        public int PlayerCount = -1;   // 实际人数（不含探针自己），-1 = 未知
        public bool Full;
        public int MaxPlayers;

        // 加入房间后从主机 RPC 抓到的附加信息（没抓到保持默认值）
        public bool HasAscent;
        public int Ascent = -1;            // PEAK Ascents 难度层级（0..9，-1 也有效 = 未开启）
        public bool HasRunSettings;
        public byte[]? RunSettingsRaw;     // RPC_SyncRunSettings 的序列化字节（RunSettingSyncData）
        public bool HasMap;
        public int MapSegment = -1;        // Segment 枚举值（0=Beach … 6=Void）
        public bool HasScene;
        public string SceneName = "";      // 房间自定义属性 curScn（主机加载的场景名，如 Level_12）
        public string HostName = "";       // 房主（MasterClient）昵称（Steam 昵称）
        public string HostSteamId = "";    // 房主 SteamID（Photon UserId / UserID 属性）
        public string[] PlayerNames = Array.Empty<string>();   // 房间里其他玩家昵称（已排除本程序登录的 Steam 账号）
    }

    /// <summary>
    /// 每个 Photon 区域保留一条已认证的 Master 连接，查房时只做 OpJoinRoom：
    /// 不再每次重走 NameServer → 认证 → 连 Master 的几秒开销。
    /// 加入成功后 OpLeaveRoom，客户端自动重连回 Master；后台泵持续 Service() 保活。
    /// </summary>
    internal static class PhotonPool
    {
        // key = accountKey + "|" + slot + "|" + region（并发槽各自一条连接；多账号同账号不同槽互不干扰）
        private static readonly object PoolLock = new();
        private static readonly Dictionary<string, PhotonRegionConnection> Conns = new();
        // Photon 客户端库创建/连接不是并发安全的：新建连接时串行化（已有连接并发使用不受影响）
        private static readonly SemaphoreSlim CreateLock = new(1, 1);

        public static async Task<RoomProbeOutcome> CheckAsync(
            string accountKey, string region, int slot, string code, Func<Task<string>> ticketProvider, string steamId)
        {
            string key = accountKey + "|" + slot + "|" + region;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                PhotonRegionConnection? conn;
                bool needCreate;
                lock (PoolLock)
                {
                    if (Conns.TryGetValue(key, out conn) && conn.IsDead)
                    {
                        try { conn.Dispose(); } catch { }
                        Conns.Remove(key);
                        conn = null;
                    }
                    needCreate = conn == null;
                }

                if (needCreate)
                {
                    await CreateLock.WaitAsync();
                    try
                    {
                        lock (PoolLock)
                        {
                            if (Conns.TryGetValue(key, out var existing) && !existing.IsDead)
                            {
                                conn = existing;
                                needCreate = false;
                            }
                        }
                        if (needCreate)
                        {
                            var ticket = await ticketProvider();
                            var fresh = new PhotonRegionConnection(region, ticket, steamId);
                            lock (PoolLock) { Conns[key] = fresh; }
                            conn = fresh;
                        }
                    }
                    finally { CreateLock.Release(); }
                }

                var outcome = await conn!.JoinRoomAsync(code, TimeSpan.FromSeconds(15));
                if (!outcome.NeedReset)
                    return outcome;

                lock (PoolLock)
                {
                    if (Conns.TryGetValue(key, out var cur) && ReferenceEquals(cur, conn))
                    {
                        Conns.Remove(key);
                        try { cur.Dispose(); } catch { }
                    }
                }
                if (attempt == 1) return outcome;
            }

            return new RoomProbeOutcome { ExitCode = 3, Detail = "查询失败", NeedReset = true };
        }

        /// <summary>启动预热：为某个 (账号, 并发槽, 区域) 建立并保留 Master 连接（已存在则跳过）。</summary>
        public static async Task WarmupAsync(string accountKey, int slot, string region, Func<Task<string>> ticketProvider, string steamId)
        {
            string key = accountKey + "|" + slot + "|" + region;
            lock (PoolLock)
            {
                if (Conns.TryGetValue(key, out var existing) && !existing.IsDead) return;
            }
            await CreateLock.WaitAsync();
            try
            {
                lock (PoolLock)
                {
                    if (Conns.TryGetValue(key, out var existing) && !existing.IsDead) return;
                }
                var ticket = await ticketProvider();
                var conn = new PhotonRegionConnection(region, ticket, steamId);
                lock (PoolLock) { Conns[key] = conn; }
            }
            finally { CreateLock.Release(); }
        }

        public static bool IsReady(string accountKey, int slot, string region)
        {
            string key = accountKey + "|" + slot + "|" + region;
            lock (PoolLock)
            {
                return Conns.TryGetValue(key, out var c) && c.IsReady;
            }
        }

        /// <summary>当前连接池里已连上 Master 的连接数 / 总数。</summary>
        public static (int ready, int total) ReadyCount()
        {
            lock (PoolLock)
            {
                int ready = 0, total = 0;
                foreach (var kv in Conns)
                {
                    total++;
                    if (kv.Value.IsReady) ready++;
                }
                return (ready, total);
            }
        }

        public static void ResetAll()
        {
            List<PhotonRegionConnection> all;
            lock (PoolLock)
            {
                all = new List<PhotonRegionConnection>(Conns.Values);
                Conns.Clear();
            }
            foreach (var c in all)
            {
                try { c.Dispose(); } catch { }
            }
        }

        /// <summary>只重置某个账号的 Photon 连接（其它账号连接保留）。</summary>
        public static void ResetAccount(string accountKey)
        {
            string prefix = accountKey + "|";
            var removed = new List<PhotonRegionConnection>();
            lock (PoolLock)
            {
                var keys = new List<string>();
                foreach (var k in Conns.Keys)
                    if (k.StartsWith(prefix, StringComparison.Ordinal)) keys.Add(k);
                foreach (var k in keys)
                {
                    if (!Conns.TryGetValue(k, out var c)) continue;
                    removed.Add(c);
                    Conns.Remove(k);
                }
            }
            foreach (var c in removed)
            {
                try { c.Dispose(); } catch { }
            }
        }
    }

    internal sealed class PhotonRegionConnection : IDisposable
    {
        private readonly LoadBalancingClient _client;
        private readonly string _steamId;
        private readonly CallbackTarget _target;
        private readonly object _sync = new();
        private readonly CancellationTokenSource _pumpCts = new();
        private readonly Task _pumpTask;

        private volatile bool _joined;
        private volatile bool _joinFailed;
        private volatile int _failCode;
        private volatile string? _failMessage;
        private volatile string? _authFailed;
        private volatile bool _disposed;
        private volatile int _playerCount;

        // 入房后短时间抓主机发给新玩家的 RPC（PUN event code 200）
        private readonly object _rpcLock = new();
        private volatile bool _captureRpc;
        private bool _rpcAscent;
        private bool _rpcRunSettings;
        private bool _rpcMap;
        private int _ascentValue = -1;
        private byte[]? _runSettingsBytes;
        private int _mapSegmentValue = -1;

        public PhotonRegionConnection(string region, string ticketHex, string steamId)
        {
            _client = new LoadBalancingClient(ConnectionProtocol.Udp);
            _steamId = steamId;
            _target = new CallbackTarget(this);
            _client.AddCallbackTarget(_target);
            _client.EventReceived += OnClientEvent;
            _client.AuthValues = new AuthenticationValues
            {
                UserId = steamId,
                AuthType = CustomAuthenticationType.Steam
            };
            _client.AuthValues.AddAuthParameter("ticket", ticketHex);
            _client.NickName = "";

            var settings = new AppSettings
            {
                AppIdRealtime = Program.AppId,
                AppVersion = Program.AppVersion,
                UseNameServer = true,
                FixedRegion = region,
                Protocol = ConnectionProtocol.Udp,
                EnableProtocolFallback = true,
                AuthMode = AuthModeOption.Auth,
                NetworkLogging = DebugLevel.OFF
            };

            if (!_client.ConnectUsingSettings(settings))
                throw new Exception("连接请求发送失败");

            // 后台保活：持续 Service()，空闲时也不会掉线
            _pumpTask = Task.Run(async () =>
            {
                while (!_pumpCts.IsCancellationRequested)
                {
                    try { lock (_sync) { _client.Service(); } } catch { }
                    try { await Task.Delay(15, _pumpCts.Token).ConfigureAwait(false); } catch { break; }
                }
            });
        }

        public bool IsDead => _disposed || _client.State == ClientState.Disconnected || _client.State == ClientState.PeerCreated;

        public bool IsReady => !_disposed && _client.State == ClientState.ConnectedToMasterServer;

        /// <summary>入房后等待主机 RPC（难度/自定义难度/地图）的最长时间（毫秒）；0 = 不等待（旧的立即离开行为）。</summary>
        private static int RpcWaitMs
        {
            get
            {
                string s = (Environment.GetEnvironmentVariable("ROOMCHECK_RPC_WAIT_MS") ?? "").Trim();
                if (s.Length == 0) return 2000;   // 参数全拿到立刻退出；拿不到时最多等 2 秒兜底
                if (int.TryParse(s, out int v) && v >= 0) return Math.Min(v, 5000);
                return 2000;
            }
        }

        private void StopCapture()
        {
            lock (_rpcLock) { _captureRpc = false; }
        }

        // PUN RPC 事件：code=200，CustomData 是 Hashtable（0=viewID，1=prefix，3=方法名（字符串），4=object[] 参数，5=快捷索引）
        private void OnClientEvent(EventData ev)
        {
            try
            {
                if (!_captureRpc || ev == null || ev.Code != 200) return;
                var rpc = PunRpcMessage.TryParse(ev.Code, ev.CustomData);
                if (rpc == null) return;
                string method = rpc.Method;
                object[] args = rpc.Args;
                if ((Environment.GetEnvironmentVariable("ROOMCHECK_RPC_DEBUG") ?? "") == "1")
                {
                    string argDesc = args.Length == 0 ? "(none)" : string.Join(",", Array.ConvertAll(args, a => a == null ? "null" : (a.GetType().Name + ":" + (a is byte[] ba ? ("len=" + ba.Length) : a.ToString()))));
                    Console.WriteLine($"[rpc] {method} args=[{argDesc}]");
                }
                if (args.Length == 0) return;

                switch (method)
                {
                    case "RPC_SyncAscent":
                        if (TryInt(args[0], out int ascent))
                            lock (_rpcLock) { _ascentValue = ascent; _rpcAscent = true; }
                        break;
                    case "RPC_SyncRunSettings":
                        if (args[0] is byte[] bytes && bytes.Length >= 3)
                            lock (_rpcLock) { _runSettingsBytes = bytes; _rpcRunSettings = true; }
                        break;
                    case "RPC_NewPlayerSpawn":
                    case "RPC_ReconnectingPlayerSpawn":
                    case "RPC_MiniRunPlayerSpawn":
                        if (TryInt(args[0], out int seg))
                            lock (_rpcLock) { _mapSegmentValue = seg; _rpcMap = true; }
                        break;
                }
            }
            catch { }
        }

        private static bool TryInt(object? v, out int value)
        {
            value = 0;
            if (v == null) return false;
            try { value = Convert.ToInt32(v); return true; } catch { return false; }
        }

        public async Task<RoomProbeOutcome> JoinRoomAsync(string code, TimeSpan timeout)
        {
            try
            {
                _authFailed = null;
                var sw = Stopwatch.StartNew();

                // 等 Master 就绪（首次连接 / 上次退房后的自动重连）
                while (_client.State != ClientState.ConnectedToMasterServer)
                {
                    if (_authFailed != null)
                        return new RoomProbeOutcome { ExitCode = 3, Detail = "认证失败: " + _authFailed, NeedReset = true };
                    if (_client.State == ClientState.Disconnected)
                        return new RoomProbeOutcome { ExitCode = 3, Detail = "连接断开（state=" + _client.State + "）", NeedReset = true };
                    if (sw.Elapsed > timeout)
                        return new RoomProbeOutcome { ExitCode = 3, Detail = $"超时（state={_client.State}）", NeedReset = true };
                    await Task.Delay(5);
                }

                _joined = false;
                _joinFailed = false;
                _failCode = 0;
                _failMessage = null;

                lock (_rpcLock)
                {
                    _rpcAscent = _rpcRunSettings = _rpcMap = false;
                    _ascentValue = -1;
                    _runSettingsBytes = null;
                    _mapSegmentValue = -1;
                    _captureRpc = true;
                }

                bool sent;
                lock (_sync) { sent = _client.OpJoinRoom(new EnterRoomParams { RoomName = code }); }
                if (!sent)
                {
                    StopCapture();
                    return new RoomProbeOutcome { ExitCode = 3, Detail = "OpJoinRoom 调用失败", NeedReset = true };
                }

                sw.Restart();
                bool joinedSeen = false;
                long joinedAtMs = 0;
                int rpcWaitMs = RpcWaitMs;
                while (true)
                {
                    if (_authFailed != null)
                    {
                        StopCapture();
                        return new RoomProbeOutcome { ExitCode = 3, Detail = "认证失败: " + _authFailed, NeedReset = true };
                    }

                    if (_joined)
                    {
                        if (!joinedSeen)
                        {
                            joinedSeen = true;
                            joinedAtMs = sw.ElapsedMilliseconds;
                        }
                        long waited = sw.ElapsedMilliseconds - joinedAtMs;
                        bool baseReady, allReady;
                        lock (_rpcLock)
                        {
                            baseReady = _rpcAscent && _rpcRunSettings;
                            allReady = baseReady && _rpcMap;
                        }

                        // 等主机发来的难度(RPC_SyncAscent)、自定义设置(RPC_SyncRunSettings)、地图(RPC_NewPlayerSpawn 等)；
                        // 三项全拿到立即退出（不等满）；拿不全才等到 RpcWaitMs（默认 1000ms）兜底；ROOMCHECK_RPC_WAIT_MS=0 完全不等待
                        bool shouldWait = rpcWaitMs > 0 && waited < rpcWaitMs && !allReady;
                        if (shouldWait)
                        {
                            await Task.Delay(5);
                            continue;
                        }

                        int players = Math.Max(0, _playerCount - 1);   // 假客户端自己不算
                        string hostName = "";
                        string hostSteamId = "";
                        var playerNames = new List<string>();
                        try
                        {
                            var room = _client.CurrentRoom;
                            if (room != null && room.Players != null)
                            {
                                if (room.Players.TryGetValue(room.MasterClientId, out var host) && host != null)
                                {
                                    hostName = host.NickName ?? "";
                                    hostSteamId = host.UserId ?? "";
                                    if (string.IsNullOrEmpty(hostSteamId) && host.CustomProperties != null && host.CustomProperties.TryGetValue("UserID", out object? uid) && uid != null)
                                        hostSteamId = uid.ToString() ?? "";
                                }
                                int localActor = _client.LocalPlayer?.ActorNumber ?? 0;
                                foreach (var kv in room.Players)
                                {
                                    var pl = kv.Value;
                                    if (pl == null) continue;
                                    if (kv.Key == localActor) continue;                       // 排除自己（探测用玩家）
                                    string uid = pl.UserId ?? "";
                                    if (uid.Length > 0 && uid == _steamId) continue;          // 排除登录用的 Steam 账号
                                    string nm = (pl.NickName ?? "").Trim();
                                    if (nm.Length == 0) continue;                             // 探针昵称是空串
                                    playerNames.Add(nm);
                                }
                            }
                        }
                        catch { }
                        string sceneName = "";
                        try
                        {
                            var props = _client.CurrentRoom?.CustomProperties;
                            if (props != null && props.TryGetValue("curScn", out object? scn) && scn != null)
                                sceneName = scn.ToString() ?? "";
                            if ((Environment.GetEnvironmentVariable("ROOMCHECK_RPC_DEBUG") ?? "") == "1" && props != null)
                            {
                                var parts = new List<string>();
                                foreach (var kv in props) parts.Add($"{kv.Key}={kv.Value}({kv.Value?.GetType().Name})");
                                Console.WriteLine("[roomprops] " + string.Join("; ", parts));
                            }
                        }
                        catch { }
                        RoomProbeOutcome outcome;
                        lock (_rpcLock)
                        {
                            _captureRpc = false;
                            outcome = new RoomProbeOutcome
                            {
                                ExitCode = 0,
                                NeedReset = false,
                                PlayerCount = players,
                                Full = false,
                                MaxPlayers = _client.CurrentRoom?.MaxPlayers ?? 0,
                                HasAscent = _rpcAscent,
                                Ascent = _ascentValue,
                                HasRunSettings = _rpcRunSettings,
                                RunSettingsRaw = _runSettingsBytes,
                                HasMap = _rpcMap,
                                MapSegment = _mapSegmentValue,
                                HasScene = sceneName.Length > 0,
                                SceneName = sceneName,
                                HostName = hostName,
                                HostSteamId = hostSteamId,
                                PlayerNames = playerNames.ToArray()
                            };
                        }
                        outcome.Detail = BuildAliveDetail(outcome);
                        lock (_sync) { try { _client.OpLeaveRoom(false); } catch { } }
                        // 不等重连回 Master 完成：后台泵会处理，下一次查询在开头等 Master 就绪
                        return outcome;
                    }

                    if (_joinFailed)
                    {
                        StopCapture();
                        return MapJoinFailure((short)_failCode, _failMessage ?? "");
                    }

                    if (_client.State == ClientState.Disconnected)
                    {
                        StopCapture();
                        return new RoomProbeOutcome { ExitCode = 3, Detail = "连接断开（state=" + _client.State + "）", NeedReset = true };
                    }

                    if (sw.Elapsed > timeout)
                    {
                        StopCapture();
                        return new RoomProbeOutcome { ExitCode = 3, Detail = $"超时（state={_client.State}）", NeedReset = true };
                    }

                    await Task.Delay(5);
                }
            }
            catch (Exception ex)
            {
                StopCapture();
                return new RoomProbeOutcome { ExitCode = 3, Detail = "查询异常: " + ex.Message, NeedReset = true };
            }
        }

        private static string BuildAliveDetail(RoomProbeOutcome o)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"房间存活（成功加入，已立即断开）；当前人数={o.PlayerCount}");
            if (o.MaxPlayers > 0) sb.Append($"；人数上限={o.MaxPlayers}");
            bool inAirport = o.HasScene && string.Equals(o.SceneName, "Airport", StringComparison.OrdinalIgnoreCase);
            // 机场（大厅）场景：难度层级、自定义难度、地图段都不输出
            if (!inAirport && o.HasAscent) sb.Append($"；难度层级={o.Ascent}（{PeakGameData.DifficultyText(true, o.Ascent)}）");
            if (!inAirport && o.HasMap) sb.Append($"；地图={PeakGameData.SegmentName(o.MapSegment)}");
            if (o.HasScene) sb.Append($"；场景={o.SceneName}");
            if (!string.IsNullOrEmpty(o.HostName)) sb.Append($"；房主={o.HostName}");
            if (o.PlayerNames.Length > 0) sb.Append("；玩家=" + string.Join("、", o.PlayerNames));
            if (!inAirport && o.HasRunSettings)
            {
                var rs = PeakGameData.ParseRunSettings(o.RunSettingsRaw);
                if (rs.Ok) sb.Append(rs.IsCustom ? "；自定义难度=是" : "；自定义难度=否");
            }
            return sb.ToString();
        }

        private static RoomProbeOutcome MapJoinFailure(short returnCode, string message)
        {
            if (returnCode == ErrorCode.GameDoesNotExist)
                return new RoomProbeOutcome { ExitCode = 1, Detail = $"房间不存在（returnCode={returnCode}, message={message}）" };
            if (returnCode == ErrorCode.GameFull)
            {
                // Photon 的 GameFull 不回传人数：按配置的满员人数（默认 4，PEAK 默认 MAX_PLAYERS）显示
                int full = FullPlayersFallback;
                return new RoomProbeOutcome
                {
                    ExitCode = 0,
                    Detail = $"房间存活（returnCode={returnCode}, message={message}）；满人（实际人数/上限未知）",
                    Full = true,
                    PlayerCount = full,
                    MaxPlayers = full
                };
            }
            if (returnCode == ErrorCode.GameClosed)
                return new RoomProbeOutcome { ExitCode = 1, Detail = $"房间已关闭（returnCode={returnCode}, message={message}）" };
            if (returnCode == 32746)
                return new RoomProbeOutcome { ExitCode = 0, Detail = $"房间存活（已在该房间内）（returnCode={returnCode}, message={message}）", PlayerCount = -1 };
            return new RoomProbeOutcome { ExitCode = 3, Detail = $"加入失败（returnCode={returnCode}, message={message}）" };
        }

        private static int FullPlayersFallback
        {
            get
            {
                string s = (Environment.GetEnvironmentVariable("ROOMCHECK_MAX_PLAYERS") ?? "").Trim();
                if (int.TryParse(s, out int v) && v > 0) return v;
                return 4;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _pumpCts.Cancel(); } catch { }
            try { if (!_pumpTask.Wait(1000)) { } } catch { }
            lock (_sync)
            {
                try { _client.EventReceived -= OnClientEvent; } catch { }
                try { _client.RemoveCallbackTarget(_target); } catch { }
                try { _client.Disconnect(); } catch { }
            }
            try { _pumpCts.Dispose(); } catch { }
        }

        private sealed class CallbackTarget : IConnectionCallbacks, IMatchmakingCallbacks
        {
            private readonly PhotonRegionConnection _owner;
            public CallbackTarget(PhotonRegionConnection owner) => _owner = owner;

            public void OnConnected() { }
            public void OnConnectedToMaster() { }
            public void OnRegionListReceived(RegionHandler regionHandler) { }
            public void OnCustomAuthenticationResponse(Dictionary<string, object> data) { }
            public void OnCustomAuthenticationFailed(string debugMessage) => _owner._authFailed = debugMessage;
            public void OnDisconnected(DisconnectCause cause) { }
            public void OnFriendListUpdate(List<FriendInfo> friendList) { }
            public void OnCreatedRoom() { }
            public void OnCreateRoomFailed(short returnCode, string message) { }
            public void OnJoinedRoom()
            {
                _owner._playerCount = _owner._client.CurrentRoom?.PlayerCount ?? 1;
                _owner._joined = true;
            }
            public void OnJoinRoomFailed(short returnCode, string message)
            {
                _owner._failCode = returnCode;
                _owner._failMessage = message;
                _owner._joinFailed = true;
            }
            public void OnJoinRandomFailed(short returnCode, string message) { }
            public void OnLeftRoom() { }
        }
    }
}
