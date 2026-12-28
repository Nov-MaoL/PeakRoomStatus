using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ExitGames.Client.Photon;
using Photon.Realtime;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Discovery;

namespace PeakRoomStatus
{
    /// <summary>
    /// 路线 A：用 SteamKit2 协议登录拿 Steam Auth Session Ticket（不需要本机 Steam 客户端），
    /// 再用 Photon 试着加入 8 位房间码对应的房间，判断存活。
    /// 凭据来自环境变量：
    ///   STEAM_USERNAME        Steam 账号名（必填）
    ///   STEAM_PASSWORD        密码（与 STEAM_ACCESS_TOKEN 二选一）
    ///   STEAM_ACCESS_TOKEN    刷新令牌（二选一，免密码）
    ///   STEAM_TWO_FACTOR_CODE 手机令牌验证码（需要时）
    ///   STEAM_AUTH_CODE       邮箱验证码（需要时）
    ///   STEAM_CM              可选，逗号分隔的 CM，如 cmp2-hkg1.steamserver.net:27024
    /// </summary>
    internal static class Program
    {
        internal const string AppId = "2be03cc8-3633-4033-a22e-7ef1c243b1fd";
        // PUN（PhotonUnityNetworking 2.49）实际发给 Photon 的 AppVersion 是 "<GameVersion>_<PUN版本>"。
        // 游戏日志里 "Photon StartPeerCreated using app version: 3.2" 只是 GameVersion；
        // 直接用 "3.2" 会进另一个房间命名空间 → 对游戏开的房间返回 32758 GameDoesNotExist。
        internal static readonly string AppVersion = ReadAppVersion();

        private static string ReadAppVersion()
        {
            string v = (Environment.GetEnvironmentVariable("PEAK_APP_VERSION") ?? "").Trim();
            return v.Length > 0 ? v : "3.2_2.49";
        }
        private const uint PeakAppId = 3527290;

        private static readonly string[] Regions =
        {
            "us", "usw", "ussc", "eu", "au", "za", "asia", "cae",
            "in", "jp", "sa", "kr", "tr", "ru", "rue", "hk"
        };

        private static LoadBalancingClient _client = null!;
        private static string _code = "";
        private static bool _createMode;
        private static int _holdSeconds = 15;
        private static int _state;
        private static string _detail = "";

        private static int Main(string[] args)
        {
            // 不带参数（容器默认）或 --web：启动内置 Web 登录/查码页
            if (args.Length == 0 || args[0] == "--web")
                return WebServer.RunAsync(args).GetAwaiter().GetResult();

            return MainAsync(args).GetAwaiter().GetResult();
        }

        internal static async Task<int> MainAsync(string[] args)
        {
            if (args.Length >= 1 && args[0] == "--create")
            {
                if (args.Length < 2)
                {
                    Console.WriteLine("用法: PeakRoomStatus --create <8位房间码> [保持秒数]");
                    return 2;
                }
                _createMode = true;
                if (args.Length >= 3 && int.TryParse(args[2], out int hold)) _holdSeconds = hold;
                args = new[] { args[1] };
            }

            if (args.Length < 1)
            {
                Console.WriteLine("用法: PeakRoomStatus <8位房间码>");
                return 2;
            }

            _code = args[0].Trim().ToUpperInvariant();
            if (_code.Length != 8)
            {
                Console.WriteLine("房间码应为 8 位");
                return 2;
            }

            string region = RegionForCode(_code);
            Console.WriteLine($"房间码: {_code}  区域: {region}");

            await using var session = new SteamAuthSession();
            try
            {
                await session.ConnectAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Steam 登录失败: {ex.Message}");
                return 4;
            }
            Console.WriteLine($"Steam 登录成功: SteamID={session.SteamId}");

            string ticketHex;
            try
            {
                ticketHex = await session.GetTicketHexAsync(PeakAppId);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"拿不到 Steam Auth Ticket: {ex.Message}");
                return 4;
            }
            Console.WriteLine($"Steam Auth Ticket: {ticketHex.Length / 2} 字节");

            return await PhotonCheckAsync(_code, region, ticketHex, session.SteamId!.ToString(), _createMode, _holdSeconds);
        }

        internal static string RegionForCode(string code)
            => Regions[Math.Clamp(char.ToUpperInvariant(code[0]) - 'A', 0, Regions.Length - 1)];

        internal static string[] RegionList => Regions;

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
                    AppIdRealtime = AppId,
                    AppVersion = AppVersion,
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

    /// <summary>SteamKit2 协议登录 + 取 Auth Session Ticket（票在 Dispose 时取消）。</summary>
    internal sealed class SteamAuthSession : IAsyncDisposable
    {
        private SteamClient _client = null!;
        private CallbackManager _manager = null!;
        private SteamUser _user = null!;
        private SteamAuthTicket _authTicket = null!;
        private CancellationTokenSource _cts = null!;
        private Task _pump = null!;
        private SteamAuthTicket.TicketInfo? _ticketInfo;

        public SteamID? SteamId { get; private set; }

        public static async Task<SteamAuthSession> CreateAsync()
        {
            var s = new SteamAuthSession();
            await s.ConnectAsync();
            return s;
        }

        public async Task ConnectAsync(string? sessionFileOverride = null)
        {
            bool overrideFile = !string.IsNullOrWhiteSpace(sessionFileOverride);
            string username = overrideFile ? "" : Env("STEAM_USERNAME");
            string password = overrideFile ? "" : Env("STEAM_PASSWORD");
            string refreshToken = overrideFile ? "" : Env("STEAM_REFRESH_TOKEN");
            if (!overrideFile && refreshToken.Length == 0) refreshToken = Env("STEAM_ACCESS_TOKEN");
            string guardData = overrideFile ? "" : Env("STEAM_GUARD_DATA");
            string sessionFile = overrideFile ? sessionFileOverride!.Trim() : Env("STEAM_SESSION_FILE");
            if (sessionFile.Length == 0) sessionFile = "steam.session.json";

            var cached = LoadCache(sessionFile);
            if (refreshToken.Length == 0 && cached != null)
            {
                refreshToken = (cached.RefreshToken ?? "").Trim();
                if (username.Length == 0) username = (cached.Account ?? "").Trim();
                if (guardData.Length == 0) guardData = (cached.GuardData ?? "").Trim();
                if (refreshToken.Length > 0) Console.WriteLine($"使用缓存的 Steam 会话: {sessionFile}");
            }

            if (username.Length == 0)
                throw new Exception(overrideFile ? "账号会话缓存缺少账号名: " + sessionFile : "需要环境变量 STEAM_USERNAME");
            if (refreshToken.Length == 0 && password.Length == 0)
                throw new Exception("需要 STEAM_PASSWORD、STEAM_REFRESH_TOKEN，或已有会话缓存 " + sessionFile);

            _client = new SteamClient(BuildConfiguration());
            _manager = new CallbackManager(_client);
            _user = _client.GetHandler<SteamUser>()!;
            _authTicket = _client.GetHandler<SteamAuthTicket>()!;

            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loggedOn = new TaskCompletionSource<SteamUser.LoggedOnCallback>(TaskCreationOptions.RunContinuationsAsynchronously);

            _manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
            _manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
            {
                connected.TrySetResult(false);
                loggedOn.TrySetException(new Exception("连接已断开"));
            });
            _manager.Subscribe<SteamUser.LoggedOnCallback>(cb => loggedOn.TrySetResult(cb));

            _cts = new CancellationTokenSource();
            _pump = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    _manager.RunCallbacks();
                    await Task.Delay(50);
                }
            });

            _client.Connect();

            bool ok;
            try { ok = await WithTimeout(connected.Task, TimeSpan.FromSeconds(25), "连接 Steam CM"); }
            catch (TimeoutException ex) { throw new Exception(ex.Message); }
            if (!ok) throw new Exception("连接 Steam CM 失败（检查 STEAM_CM）");

            if (refreshToken.Length == 0)
            {
                // 现代 Steam 认证流程（带 Steam Guard 邮箱/手机/App 确认）——
                // 直接 LogOn 发密码在新账号/新设备上会返回 InvalidPassword。
                var authDetails = new AuthSessionDetails
                {
                    Username = username,
                    Password = password,
                    GuardData = guardData.Length > 0 ? guardData : null,
                    IsPersistentSession = true,
                    DeviceFriendlyName = NewDeviceName(),
                    Authenticator = new EnvAuthenticator()
                };

                CredentialsAuthSession authSession;
                try
                {
                    authSession = await _client.Authentication.BeginAuthSessionViaCredentialsAsync(authDetails);
                }
                catch (AuthenticationException ax)
                {
                    throw new Exception($"发起 Steam 认证失败: {ax.Result} {ax.Message}");
                }
                Console.WriteLine("Steam 认证会话已创建，等待 Steam Guard 验证…");

                AuthPollResult poll;
                using (var pollCts = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
                {
                    try { poll = await authSession.PollingWaitForResultAsync(pollCts.Token); }
                    catch (OperationCanceledException) { throw new Exception("等待 Steam Guard 验证超时"); }
                    catch (AuthenticationException ax) { throw new Exception($"Steam Guard 认证失败: {ax.Result} {ax.Message}"); }
                }

                refreshToken = poll.RefreshToken;
                if (!string.IsNullOrEmpty(poll.NewGuardData)) guardData = poll.NewGuardData;
                SaveCache(sessionFile, username, refreshToken, guardData);
                Console.WriteLine("Steam 认证成功，已保存会话缓存");
            }

            // 用 refresh token 做协议登录（LogOnDetails.AccessToken 要的就是 AuthPollResult.RefreshToken）
            _user.LogOn(new SteamUser.LogOnDetails
            {
                Username = username,
                AccessToken = refreshToken,
                ShouldRememberPassword = true,
                MachineName = NewDeviceName() + " (SteamKit2)",
            });

            SteamUser.LoggedOnCallback cb;
            try { cb = await WithTimeout(loggedOn.Task, TimeSpan.FromSeconds(30), "Steam 登录"); }
            catch (TimeoutException ex) { throw new Exception(ex.Message); }

            if (cb.Result != EResult.OK)
                throw new Exception($"登录失败: {cb.Result} / {cb.ExtendedResult}");

            SteamId = cb.ClientSteamID;
        }

        private sealed class EnvAuthenticator : IAuthenticator
        {
            public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
            {
                string code = Env("STEAM_TWO_FACTOR_CODE");
                if (code.Length == 0) throw new Exception("需要手机令牌验证码 STEAM_TWO_FACTOR_CODE");
                return Task.FromResult(code);
            }

            public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
            {
                string code = Env("STEAM_AUTH_CODE");
                if (code.Length == 0) throw new Exception($"需要邮箱验证码 STEAM_AUTH_CODE（已发到 {email}）");
                return Task.FromResult(code);
            }

            public Task<bool> AcceptDeviceConfirmationAsync()
            {
                Console.WriteLine("请在 Steam 手机 App 上确认本次登录（最多等待 3 分钟）…");
                return Task.FromResult(true);
            }
        }

        internal sealed class SessionCache
        {
            public string? Account { get; set; }
            public string? RefreshToken { get; set; }
            public string? GuardData { get; set; }
            public string? SavedAt { get; set; }
        }

        internal static SessionCache? LoadCache(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<SessionCache>(File.ReadAllText(path));
            }
            catch { return null; }
        }

        internal static void SaveCache(string path, string account, string refreshToken, string guardData)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var cache = new SessionCache
                {
                    Account = account,
                    RefreshToken = refreshToken,
                    GuardData = guardData,
                    SavedAt = DateTime.UtcNow.ToString("O")
                };
                File.WriteAllText(full, JsonSerializer.Serialize(cache));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Console.WriteLine($"会话缓存: {full}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"警告: 会话缓存写入失败: {ex.Message}");
            }
        }

        // 同一张票 50 秒内复用，避免每次查房都重新向 Steam 要票（约 0.6s/次）
        private readonly SemaphoreSlim _ticketLock = new(1, 1);
        private string? _ticketHex;
        private long _ticketAtMs;
        private uint _ticketAppId;
        private const long TicketCacheTtlMs = 50000;

        public async Task<string> GetTicketHexAsync(uint appId)
        {
            // 并调查房时同一账号的多个查询会同时取票：串行化，避免 Dispose/覆盖 _ticketInfo 竞争
            await _ticketLock.WaitAsync();
            try
            {
                if (_ticketHex != null && _ticketAppId == appId && Environment.TickCount64 - _ticketAtMs < TicketCacheTtlMs)
                    return _ticketHex;

                using var wt = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { _ticketInfo?.Dispose(); } catch { }
                _ticketInfo = await _authTicket.GetAuthSessionTicket(appId).WaitAsync(wt.Token);
                _ticketHex = Convert.ToHexString(_ticketInfo.Ticket).ToLowerInvariant();
                _ticketAtMs = Environment.TickCount64;
                _ticketAppId = appId;
                return _ticketHex;
            }
            finally { _ticketLock.Release(); }
        }

        private static string Env(string name)
            => (Environment.GetEnvironmentVariable(name) ?? "").Trim();

        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout, string what)
        {
            var winner = await Task.WhenAny(task, Task.Delay(timeout));
            if (winner != task) throw new TimeoutException(what + " 超时");
            return await task;
        }

        internal static SteamConfiguration BuildConfiguration()
        {
            string proxy = Env("STEAM_PROXY");
            bool spoofDevice = Env("STEAM_SPOOF_DEVICE") != "0";
            var servers = BuildServerRecords();
            return SteamConfiguration.Create(b =>
            {
                b.WithProtocolTypes(ProtocolTypes.WebSocket)
                    .WithConnectionTimeout(TimeSpan.FromSeconds(15))
                    .WithDirectoryFetch(false)
                    .WithServerListProvider(new StaticServerListProvider(servers));
                if (spoofDevice)
                    b.WithMachineInfoProvider(new RandomMachineInfoProvider());
                if (proxy.Length > 0)
                {
                    b.WithHttpClientFactory(_ => new HttpClient(new SocketsHttpHandler
                    {
                        UseProxy = true,
                        Proxy = new WebProxy(proxy),
                        ConnectTimeout = TimeSpan.FromSeconds(20)
                    }));
                }
            });
        }

        internal static string NewDeviceName()
            => "DESKTOP-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3));

        internal static ServerRecord[] BuildServerRecords()
        {
            string env = Environment.GetEnvironmentVariable("STEAM_CM") ?? "";
            string[] hosts = env.Length > 0
                ? env.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : new[]
                {
                    "cmp2-hkg1.steamserver.net:27024",
                    "cmp1-hkg1.steamserver.net:443",
                    "cmp3-hkg1.steamserver.net:27024",
                    "cmp2-hkg1.steamserver.net:443",
                    "cmp2-tyo3.steamserver.net:443",
                    "cmp1-sea1.steamserver.net:443"
                };
            return hosts.Select(h => ServerRecord.CreateWebSocketServer(h)).ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            try { _ticketInfo?.Dispose(); } catch { }
            try { _cts?.Cancel(); } catch { }
            try { _client?.Disconnect(); } catch { }
            if (_pump != null) { try { await Task.WhenAny(_pump, Task.Delay(1000)); } catch { } }
            try { _cts?.Dispose(); } catch { }
        }
    }

    /// <summary>每次进程启动生成一套全新的机器指纹（machine GUID / MAC / 磁盘 ID），让 Steam 当成新设备。</summary>
    internal sealed class RandomMachineInfoProvider : IMachineInfoProvider
    {
        private readonly byte[] _machineGuid = RandomNumberGenerator.GetBytes(16);
        private readonly byte[] _mac = RandomNumberGenerator.GetBytes(6);
        private readonly byte[] _diskId = RandomNumberGenerator.GetBytes(16);

        public byte[]? GetMachineGuid() => _machineGuid;
        public byte[]? GetMacAddress() => _mac;
        public byte[]? GetDiskId() => _diskId;
    }

    internal sealed class StaticServerListProvider : IServerListProvider
    {
        private readonly ServerRecord[] _servers;

        public StaticServerListProvider(params ServerRecord[] servers) => _servers = servers;

        public DateTime LastServerListRefresh => DateTime.UtcNow;

        public Task<IEnumerable<ServerRecord>> FetchServerListAsync()
            => Task.FromResult<IEnumerable<ServerRecord>>(_servers);

        public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints)
            => Task.CompletedTask;
    }
}
