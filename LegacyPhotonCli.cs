using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ExitGames.Client.Photon;
using Photon.Realtime;

namespace PeakRoomStatus
{
    /// <summary>旧 CLI 单码查房（独立于 Web，启动前需先准备游戏 DLL）。</summary>
    internal static class PhotonCli
    {
        private static LoadBalancingClient _client = null!;
        private static string _code = "";
        private static bool _createMode;
        private static int _holdSeconds = 15;
        private static int _state;
        private static string _detail = "";

        /// <summary>Photon 房间存活检测（使用回调静态字段，调用方需串行）。</summary>
        internal static async Task<int> PhotonCheckAsync(string code, string region, string ticketHex, string steamId, bool createMode, int holdSeconds)
        {
            await Task.CompletedTask;
            _code = code;
            _createMode = createMode;
            _holdSeconds = holdSeconds;
            _state = 0;
            _detail = "";

            try
            {
                _client = new LoadBalancingClient(ConnectionProtocol.Udp);
                _client.AddCallbackTarget(new Callbacks());
                _client.AuthValues = new AuthenticationValues
                {
                    UserId = steamId,
                    AuthType = CustomAuthenticationType.Steam
                };
                _client.AuthValues.AddAuthParameter("ticket", ticketHex);

                // 让房间里的玩家看不到加入/退出提示：
                //   PEAK 的 PlayerConnectionLog 收到加入/离开事件后，会调
                //   PhotonUtility.IsOnPlatform(player, cb) —— 协程会一直等该玩家的
                //   CustomProperties["PlatformFamily"]，等不到就永不回调 → NotifyMessage 不执行。
                //   所以**不要**给假客户端设 CustomProperties。
                //   昵称留空（Photon 不会发送 PlayerProperties[255]）；OnPlayerLeftRoom 的提示同样等不到 PlatformFamily。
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
                    // 关掉 Photon 自己的日志：它的 DebugReturn 会调 UnityEngine.Debug，
                    // 脱离 Unity 运行时是 ECall，会直接抛 SecurityException。
                    NetworkLogging = DebugLevel.OFF
                };

                if (!_client.ConnectUsingSettings(settings))
                {
                    Console.WriteLine("连接请求发送失败");
                    return 3;
                }

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(15) && _state == 0)
                {
                    _client.Service();
                    Thread.Sleep(10);
                }

                if (_state == 0)
                {
                    Console.WriteLine($"超时（state={_client.State}）");
                    return 3;
                }

                Console.WriteLine(_detail);

                // 自测：创建成功后保持房间存活一段时间，方便另开进程查
                if (_createMode && _state == 1)
                {
                    var hold = Stopwatch.StartNew();
                    while (hold.Elapsed < TimeSpan.FromSeconds(_holdSeconds))
                    {
                        _client.Service();
                        Thread.Sleep(10);
                    }
                    Console.WriteLine("测试房间保持结束，断开");
                }

                return _state == 1 ? 0 : (_state == 2 ? 1 : 3);
            }
            finally
            {
                try { _client?.Disconnect(); } catch { }
            }
        }

        private sealed class Callbacks : IConnectionCallbacks, IMatchmakingCallbacks
        {
            public void OnConnected() { }

            public void OnConnectedToMaster()
            {
                if (_createMode)
                {
                    int maxPlayers = 4;
                    if (int.TryParse((Environment.GetEnvironmentVariable("ROOMCHECK_CREATE_MAX_PLAYERS") ?? "").Trim(), out int mv) && mv > 0) maxPlayers = mv;
                    var opts = new RoomOptions
                    {
                        IsVisible = false,
                        IsOpen = true,
                        MaxPlayers = maxPlayers,
                        EmptyRoomTtl = 0
                    };
                    if (!_client.OpCreateRoom(new EnterRoomParams { RoomName = _code, RoomOptions = opts }))
                    {
                        _state = 3;
                        _detail = "OpCreateRoom 调用失败";
                    }
                    return;
                }

                var p = new EnterRoomParams { RoomName = _code };
                if (!_client.OpJoinRoom(p))
                {
                    _state = 3;
                    _detail = "OpJoinRoom 调用失败";
                }
            }

            public void OnDisconnected(DisconnectCause cause)
            {
                if (_state == 0)
                {
                    _state = 3;
                    _detail = $"连接断开: {cause} ({_client.DisconnectMessage})";
                }
            }

            public void OnRegionListReceived(RegionHandler regionHandler) { }
            public void OnCustomAuthenticationResponse(Dictionary<string, object> data) { }
            public void OnCustomAuthenticationFailed(string debugMessage)
            {
                _state = 3;
                _detail = "认证失败: " + debugMessage;
            }

            public void OnFriendListUpdate(List<FriendInfo> friendList) { }

            public void OnCreatedRoom()
            {
                if (!_createMode) return;
                _state = 1;
                _detail = $"已创建测试房间 {_code}（保持 {_holdSeconds} 秒）";
                CheckService.ClearDeadCode(_code);   // 新开的房撤销失效缓存
            }

            public void OnCreateRoomFailed(short returnCode, string message)
            {
                if (!_createMode) return;
                _state = 3;
                _detail = $"创建房间失败（returnCode={returnCode}, message={message}）";
            }

            public void OnJoinedRoom()
            {
                if (_createMode) return;   // 创建者也会收到 OnJoinedRoom，不覆盖创建结果
                _state = 1;
                // 判定用的假客户端自己也算在 PlayerCount 里，显示时减掉
                int realPlayers = Math.Max(0, (_client.CurrentRoom?.PlayerCount ?? 1) - 1);
                _detail = $"房间存活（成功加入，已立即断开）；当前人数={realPlayers}";
            }

            public void OnJoinRoomFailed(short returnCode, string message)
            {
                if (returnCode == ErrorCode.GameDoesNotExist)
                {
                    _state = 2;
                    _detail = $"房间不存在（returnCode={returnCode}, message={message}）";
                }
                else if (returnCode == ErrorCode.GameFull)
                {
                    _state = 1;
                    _detail = $"房间存活但已满（returnCode={returnCode}, message={message}）";
                }
                else if (returnCode == ErrorCode.GameClosed)
                {
                    _state = 2;
                    _detail = $"房间已关闭（returnCode={returnCode}, message={message}）";
                }
                else if (returnCode == 32746)
                {
                    // 已在该房间（同一 SteamID 自测时出现）——说明房间存在
                    _state = 1;
                    _detail = $"房间存活（已在该房间内）（returnCode={returnCode}, message={message}）";
                }
                else
                {
                    _state = 3;
                    _detail = $"加入失败（returnCode={returnCode}, message={message}）";
                }
            }

            public void OnJoinRandomFailed(short returnCode, string message) { }
            public void OnLeftRoom() { }
        }
    }
}
