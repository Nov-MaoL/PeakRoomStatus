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

        public PhotonRegionConnection(string region, string ticketHex, string steamId)
        {
            _client = new LoadBalancingClient(ConnectionProtocol.Udp);
            _target = new CallbackTarget(this);
            _client.AddCallbackTarget(_target);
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

                bool sent;
                lock (_sync) { sent = _client.OpJoinRoom(new EnterRoomParams { RoomName = code }); }
                if (!sent)
                    return new RoomProbeOutcome { ExitCode = 3, Detail = "OpJoinRoom 调用失败", NeedReset = true };

                sw.Restart();
                while (true)
                {
                    if (_authFailed != null)
                        return new RoomProbeOutcome { ExitCode = 3, Detail = "认证失败: " + _authFailed, NeedReset = true };

                    if (_joined)
                    {
                        int players = Math.Max(0, _playerCount - 1);   // 假客户端自己不算
                        lock (_sync) { try { _client.OpLeaveRoom(false); } catch { } }
                        // 不等重连回 Master 完成：后台泵会处理，下一次查询在开头等 Master 就绪
                        return new RoomProbeOutcome
                        {
                            ExitCode = 0,
                            Detail = $"房间存活（成功加入，已立即断开）；当前人数={players}",
                            NeedReset = false,
                            PlayerCount = players,
                            Full = false,
                            MaxPlayers = _client.CurrentRoom?.MaxPlayers ?? 0
                        };
                    }

                    if (_joinFailed)
                        return MapJoinFailure((short)_failCode, _failMessage ?? "");

                    if (_client.State == ClientState.Disconnected)
                        return new RoomProbeOutcome { ExitCode = 3, Detail = "连接断开（state=" + _client.State + "）", NeedReset = true };

                    if (sw.Elapsed > timeout)
                        return new RoomProbeOutcome { ExitCode = 3, Detail = $"超时（state={_client.State}）", NeedReset = true };

                    await Task.Delay(5);
                }
            }
            catch (Exception ex)
            {
                return new RoomProbeOutcome { ExitCode = 3, Detail = "查询异常: " + ex.Message, NeedReset = true };
            }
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
                    Detail = $"房间存活（returnCode={returnCode}, message={message}）；当前人数={full}",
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
