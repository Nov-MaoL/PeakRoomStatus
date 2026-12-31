using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QRCoder;
using SteamKit2;
using SteamKit2.Authentication;

namespace PeakRoomStatus
{
    internal enum WebAuthState
    {
        Idle,
        Starting,
        WaitingQrScan,
        WaitingEmailCode,
        WaitingDeviceCode,
        WaitingConfirmation,
        Success,
        Error
    }

    /// <summary>
    /// 内置 Web 登录页：
    ///   GET  /             登录/验证码/查码页面
    ///   GET  /api/status   当前状态（JSON）
    ///   POST /api/login    账号名+密码 -> 启动 Steam 现代认证
    ///   POST /api/code     提交邮箱/手机验证码
    ///   POST /check        用已保存的会话查房间码（内部调用 CLI 流程）
    /// 启动：不带参数或 --web
    /// </summary>
    internal static class WebServer
    {
        private static readonly object Gate = new();

        // 管理员登录失败限流（按 IP：1 分钟内最多 5 次失败）
        private static readonly object LoginThrottleLock = new();
        private static readonly Dictionary<string, Queue<DateTime>> LoginFailuresByIp = new(StringComparer.OrdinalIgnoreCase);
        private const int LoginMaxFailuresPerMinute = 5;

        /// <summary>取客户端 IP：优先 X-Real-IP（OpenResty 用 $remote_addr 设置），其次 X-Forwarded-For 第一个，最后 RemoteEndPoint。</summary>
        private static string ClientIp(HttpListenerContext ctx)
        {
            var headers = ctx.Request.Headers;
            string real = headers["X-Real-IP"] ?? "";
            if (!string.IsNullOrWhiteSpace(real)) return real.Trim();
            string xff = headers["X-Forwarded-For"] ?? "";
            if (!string.IsNullOrWhiteSpace(xff))
            {
                int comma = xff.IndexOf(',');
                return (comma >= 0 ? xff.Substring(0, comma) : xff).Trim();
            }
            try { return ctx.Request.RemoteEndPoint?.Address?.ToString() ?? "unknown"; }
            catch { return "unknown"; }
        }

        private static bool LoginThrottled(string ip)
        {
            lock (LoginThrottleLock)
            {
                var now = DateTime.UtcNow;
                if (!LoginFailuresByIp.TryGetValue(ip, out var failures)) return false;
                while (failures.Count > 0 && now - failures.Peek() > TimeSpan.FromMinutes(1)) failures.Dequeue();
                if (failures.Count >= LoginMaxFailuresPerMinute) return true;
                if (failures.Count == 0) LoginFailuresByIp.Remove(ip);
                return false;
            }
        }

        private static void NoteLoginFailure(string ip)
        {
            lock (LoginThrottleLock)
            {
                var now = DateTime.UtcNow;
                if (LoginFailuresByIp.Count > 1000) PruneLoginFailuresLocked(now);
                if (!LoginFailuresByIp.TryGetValue(ip, out var failures))
                {
                    failures = new Queue<DateTime>();
                    LoginFailuresByIp[ip] = failures;
                }
                while (failures.Count > 0 && now - failures.Peek() > TimeSpan.FromMinutes(1)) failures.Dequeue();
                failures.Enqueue(now);
            }
        }

        private static void ClearLoginFailures(string ip)
        {
            lock (LoginThrottleLock) LoginFailuresByIp.Remove(ip);
        }

        private static void PruneLoginFailuresLocked(DateTime now)
        {
            var stale = new List<string>();
            foreach (var kv in LoginFailuresByIp)
            {
                var q = kv.Value;
                while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
                if (q.Count == 0) stale.Add(kv.Key);
            }
            foreach (var k in stale) LoginFailuresByIp.Remove(k);
        }
        private static WebAuthState _state = WebAuthState.Idle;
        private static string _message = "尚未登录";
        private static string _email = "";
        private static string _account = "";
        private static string _qrDataUrl = "";
        private static int _authGen;
        private static TaskCompletionSource<string>? _codeTcs;
        private static CancellationTokenSource? _outerCts;

        private static int _servicesStarted;

        private static void StartBackgroundServices()
        {
            if (Interlocked.Exchange(ref _servicesStarted, 1) != 0) return;
            Console.WriteLine("[libs] 游戏运行库就绪，启动预热与 OneBot");
            OneBotBridge.StartIfConfigured();
            AiBridge.StartIfConfigured();
            _ = Task.Run(() => CheckService.WarmupAllAsync());
        }

        private static void TriggerGameLibsEnsure()
        {
            if (GameLibs.Ready) return;
            _ = Task.Run(async () =>
            {
                Console.WriteLine("[libs] 检测到 Steam 登录会话，尝试下载/更新游戏 DLL…");
                if (await GameLibs.EnsureUpToDateAsync()) StartBackgroundServices();
                else Console.WriteLine("[libs] 下载失败: " + GameLibs.Error);
            });
        }

        public static async Task<int> RunAsync(string[] args)
        {
            string portStr = (Environment.GetEnvironmentVariable("ROOMCHECK_PORT") ?? "").Trim();
            if (portStr.Length == 0) portStr = "8080";

            string prefix = (Environment.GetEnvironmentVariable("ROOMCHECK_PREFIX") ?? "").Trim();
            if (prefix.Length == 0)
            {
                prefix = OperatingSystem.IsWindows()
                    ? $"http://localhost:{portStr}/"
                    : $"http://+:{portStr}/";
            }

            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add(prefix);
                listener.Start();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"无法监听 {prefix}: {ex.Message}");
                return 1;
            }

            Console.WriteLine($"PeakRoomStatus web UI listening on {prefix}");

            // 先检查/准备官方 PEAK DLL（缺失或版本落后时用已登录的 Steam 会话自动下载），完成后再启动预热与 OneBot
            _ = Task.Run(async () =>
            {
                Console.WriteLine("[libs] 正在检查/准备官方 PEAK DLL…");
                bool ok = await GameLibs.EnsureUpToDateAsync();
                if (ok) StartBackgroundServices();
                else Console.WriteLine("[libs] 尚未就绪: " + GameLibs.Error);
            });

            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) { Console.Error.WriteLine("listener: " + ex.Message); return 1; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private static async Task HandleAsync(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                string path = req.Url!.AbsolutePath;

                // 公共端点：公钥 / 管理员状态与登录 / 静态页 / MCP
                if (path == "/api/crypto" && req.HttpMethod == "GET")
                {
                    var (n, e) = WebCrypto.PublicKey();
                    await WriteJsonAsync(ctx, new { alg = "RSA-OAEP-SHA256", n, e, pem = WebCrypto.PublicKeyPem() });
                    return;
                }
                if (path == "/pico.min.css" && req.HttpMethod == "GET")
                {
                    await WriteStaticAsync(ctx, "pico.min.css", "text/css; charset=utf-8");
                    return;
                }
                if (path.StartsWith("/api/admin/", StringComparison.Ordinal))
                {
                    await HandleAdminAsync(ctx, path);
                    return;
                }
                bool isPublic = path == "/" || path == "/mcp";
                bool adminSession = IsAdmin(ctx);
                bool validApiKey = false;
                if (!isPublic && !adminSession)
                {
                    // 脚本调用：有效 API 密钥（X-API-Key / Bearer）只能用于查码接口 /check；配置类接口必须管理员登录
                    string? apiKey = ApiKeyStore.Extract(req);
                    validApiKey = ApiKeyStore.Validate(apiKey);
                    if (!validApiKey)
                    {
                        await WriteJsonAsync(ctx, new
                        {
                            error = apiKey == null
                                ? "需要管理员登录或有效的 API 密钥（X-API-Key / Authorization: Bearer）"
                                : "API 密钥无效",
                            needAdmin = true,
                            badKey = apiKey != null
                        });
                        return;
                    }
                    if (path != "/check")
                    {
                        await WriteJsonAsync(ctx, new
                        {
                            error = "该接口需要管理员登录（API 密钥仅可用于 /check 与 /mcp）",
                            needAdmin = true,
                            badKey = false
                        });
                        return;
                    }
                }

                if (path == "/" && req.HttpMethod == "GET")
                {
                    await WriteHtmlAsync(ctx, WebPage.IndexHtml);
                }
                else if (path == "/api/status" && req.HttpMethod == "GET")
                {
                    await WriteJsonAsync(ctx, StatusJson(ctx));
                }
                else if (path == "/api/login" && req.HttpMethod == "POST")
                {
                    await HandleLoginAsync(ctx);
                }
                else if (path == "/api/qr" && req.HttpMethod == "POST")
                {
                    await HandleQrAsync(ctx);
                }
                else if (path == "/api/code" && req.HttpMethod == "POST")
                {
                    await HandleCodeAsync(ctx);
                }
                else if (path == "/check" && req.HttpMethod == "POST")
                {
                    await HandleCheckAsync(ctx);
                }
                else if (path == "/api/onebot" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleOneBotAsync(ctx);
                }
                else if (path == "/api/onebot/reset_token" && req.HttpMethod == "POST")
                {
                    OneBotBridge.ResetReverseToken();
                    await WriteJsonAsync(ctx, OneBotBridge.GetState());
                }
                else if (path == "/api/ai" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleAiAsync(ctx);
                }
                else if (path == "/api/ai/reset_token" && req.HttpMethod == "POST")
                {
                    AiBridge.ResetReverseToken();
                    await WriteJsonAsync(ctx, AiBridge.GetState());
                }
                else if (path == "/api/mcp" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleMcpConfigAsync(ctx);
                }
                else if (path == "/api/policy" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandlePolicyAsync(ctx);
                }
                else if (path == "/api/settings" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleSettingsAsync(ctx);
                }
                else if (path == "/api/replies" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleRepliesAsync(ctx);
                }
                else if (path == "/api/translations" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleTranslationsAsync(ctx);
                }
                else if (path == "/api/apikey" && req.HttpMethod == "GET")
                {
                    if (!adminSession)
                    {
                        await WriteJsonAsync(ctx, new { error = "需要管理员登录" });
                        return;
                    }
                    await WriteJsonAsync(ctx, new { key = ApiKeyStore.Key });
                }
                else if (path == "/api/apikey/reset" && req.HttpMethod == "POST")
                {
                    if (!adminSession)
                    {
                        await WriteJsonAsync(ctx, new { error = "需要管理员登录" });
                        return;
                    }
                    await WriteJsonAsync(ctx, new { key = ApiKeyStore.Reset() });
                }
                else if (path == "/api/steam/logout" && req.HttpMethod == "POST")
                {
                    await HandleSteamLogoutAsync(ctx);
                }
                else if (path == "/api/accounts" && (req.HttpMethod == "GET" || req.HttpMethod == "POST"))
                {
                    await HandleAccountsAsync(ctx);
                }
                else if (path == "/api/crypto/reset" && req.HttpMethod == "POST")
                {
                    var (n, e) = WebCrypto.ResetKey();
                    await WriteJsonAsync(ctx, new { alg = "RSA-OAEP-SHA256", n, e, pem = WebCrypto.PublicKeyPem() });
                }
                else if (path == "/mcp")
                {
                    if (!GameLibs.Ready)
                    {
                        await WriteJsonAsync(ctx, new { error = "游戏运行库尚未就绪（缺少官方 DLL 或正在自动下载）: " + (GameLibs.Error.Length > 0 ? GameLibs.Error : GameLibs.Status) });
                        return;
                    }
                    await McpServer.HandleAsync(ctx);
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    await WriteTextAsync(ctx, "not found");
                }
            }
            catch (Exception ex)
            {
                try { await WriteJsonAsync(ctx, new { error = ex.Message }); } catch { }
            }
        }

        // ---------- 状态 ----------

        private static object StatusJson(HttpListenerContext ctx)
        {
            lock (Gate)
            {
                var snap = AccountStore.Snapshot();
                int loggedAccounts = 0;
                string cachedAccount = "";
                foreach (var a in snap.Accounts)
                {
                    var c = SteamAuthSession.LoadCache(a.SessionFile);
                    if (c == null || string.IsNullOrEmpty(c.RefreshToken)) continue;
                    loggedAccounts++;
                    if (cachedAccount.Length == 0) cachedAccount = (c.Account ?? a.Name).Trim();
                }
                bool hasSession = loggedAccounts > 0;
                string state = _state.ToString();
                string message = _message;

                // 没有正在进行的登录流程时，用实际会话状态代替初始的 "Idle · 尚未登录"
                if (_state == WebAuthState.Idle)
                {
                    if (hasSession)
                    {
                        state = "LoggedIn";
                        message = (cachedAccount.Length > 0 ? $"已登录：{cachedAccount}" : "已登录 Steam")
                            + $"（{loggedAccounts} 个账号，会话已缓存，查房时自动连接）";
                    }
                    else if (CheckService.IsSessionConnected)
                    {
                        state = "LoggedIn";
                        message = "已登录 Steam（会话已连接）";
                    }
                    else
                    {
                        state = "Idle";
                        message = "尚未登录 Steam";
                    }
                }

                return new
                {
                    state,
                    message,
                    email = _email,
                    account = _account.Length > 0 ? _account : cachedAccount,
                    hasSession,
                    loggedAccounts,
                    qr = _state == WebAuthState.WaitingQrScan ? _qrDataUrl : null,
                    libsReady = GameLibs.Ready,
                    libsStatus = GameLibs.Status,
                    libsError = GameLibs.Error,
                    libsManifest = GameLibs.ManifestId,
                };
            }
        }

        // ---------- /api/login ----------

        private static async Task HandleLoginAsync(HttpListenerContext ctx)
        {
            var form = await ReadFormAsync(ctx);
            string derr = "";
            if (!TryField(form, "username", out string username, out derr) ||
                !TryField(form, "password", out string password, out derr) ||
                !TryField(form, "code", out string loginCode, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            username = username.Trim();
            loginCode = loginCode.Trim();

            if (username.Length == 0 || password.Length == 0)
            {
                await WriteJsonAsync(ctx, new { error = "需要 Steam 账号名和密码" });
                return;
            }

            int gen;
            CancellationToken token;
            StartNewFlow(out gen, out token, "正在连接 Steam…");

            _ = Task.Run(() => LoginFlowAsync(gen, username, password, loginCode, token));
            await WriteJsonAsync(ctx, StatusJson(ctx));
        }

        private static void StartNewFlow(out int gen, out CancellationToken token, string message)
        {
            lock (Gate)
            {
                _authGen++;
                gen = _authGen;
                try { _outerCts?.Cancel(); } catch { }
                _codeTcs?.TrySetCanceled();
                _codeTcs = null;
                _outerCts = new CancellationTokenSource();
                token = _outerCts.Token;
                _state = WebAuthState.Starting;
                _message = message;
                _email = "";
                _account = "";
                _qrDataUrl = "";
            }
        }

        // ---------- /api/qr ----------

        private static async Task HandleQrAsync(HttpListenerContext ctx)
        {
            int gen;
            CancellationToken token;
            StartNewFlow(out gen, out token, "正在生成登录二维码…");

            _ = Task.Run(() => QrLoginFlowAsync(gen, token));
            await WriteJsonAsync(ctx, StatusJson(ctx));
        }

        private static void UpdateQr(int gen, string challengeUrl)
        {
            string dataUrl;
            try { dataUrl = MakeQrDataUrl(challengeUrl); }
            catch (Exception ex)
            {
                Console.WriteLine($"[qr {DateTime.Now:HH:mm:ss}] 二维码生成失败: {ex.Message}");
                return;
            }

            lock (Gate)
            {
                if (gen != _authGen) return;
                _qrDataUrl = dataUrl;
                _state = WebAuthState.WaitingQrScan;
                _message = "请用 Steam 手机 App 扫码确认登录";
                _email = "";
            }
            Console.WriteLine($"[qr {DateTime.Now:HH:mm:ss}] 二维码已生成");
        }

        private static string MakeQrDataUrl(string text)
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            byte[] png = new PngByteQRCode(data).GetGraphic(8);
            return "data:image/png;base64," + Convert.ToBase64String(png);
        }

        private static async Task QrLoginFlowAsync(int gen, CancellationToken outerToken)
        {
            SteamClient? client = null;
            Task? pump = null;
            CancellationTokenSource? pumpCts = null;

            try
            {
                client = new SteamClient(SteamAuthSession.BuildConfiguration());
                var manager = new CallbackManager(client);
                var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
                manager.Subscribe<SteamClient.DisconnectedCallback>(_ => connected.TrySetResult(false));

                pumpCts = new CancellationTokenSource();
                var localCts = pumpCts;
                pump = Task.Run(async () =>
                {
                    while (!localCts.IsCancellationRequested)
                    {
                        manager.RunCallbacks();
                        await Task.Delay(50);
                    }
                });

                client.Connect();

                var winner = await Task.WhenAny(connected.Task, Task.Delay(25000, outerToken));
                if (winner != connected.Task || !connected.Task.Result)
                    throw new Exception("连接 Steam CM 失败或超时");

                // QR 流程自己轮询等待扫码确认，不挂 WebAuthenticator，
                // 否则 AcceptDeviceConfirmationAsync 会把状态从 WaitingQrScan 覆盖掉、页面看不到二维码。
                var details = new AuthSessionDetails
                {
                    IsPersistentSession = true,
                    DeviceFriendlyName = SteamAuthSession.NewDeviceName(),
                    Authenticator = null
                };

                var qrSession = await client.Authentication.BeginAuthSessionViaQRAsync(details);
                UpdateQr(gen, qrSession.ChallengeURL);
                qrSession.ChallengeURLChanged = () => UpdateQr(gen, qrSession.ChallengeURL);

                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken, timeout.Token);

                AuthPollResult? result = null;
                Exception? lastError = null;
                for (int attempt = 1; attempt <= 3 && result == null; attempt++)
                {
                    try
                    {
                        result = await qrSession.PollingWaitForResultAsync(linked.Token);
                    }
                    catch (AsyncJobFailedException ex)
                    {
                        lastError = ex;
                        Console.WriteLine($"[qr {DateTime.Now:HH:mm:ss}] poll attempt {attempt} failed: {ex.Message}");
                        if (attempt < 3) await Task.Delay(1500, linked.Token);
                    }
                }
                if (result == null)
                    throw new Exception("二维码登录会话失效或被取消，请重新生成二维码", lastError);

                var acct = AccountStore.RegisterLogin(result.AccountName);
                SteamAuthSession.SaveCache(acct.SessionFile, result.AccountName, result.RefreshToken, result.NewGuardData ?? "");
                TriggerGameLibsEnsure();

                lock (Gate)
                {
                    if (gen != _authGen) return;
                    _state = WebAuthState.Success;
                    _message = $"登录成功：{result.AccountName}（会话已保存）";
                    _account = result.AccountName;
                    _email = "";
                    _qrDataUrl = "";
                    _codeTcs = null;
                }
                await CheckService.ResetSessionAsync();
                Console.WriteLine($"[qr {DateTime.Now:HH:mm:ss}] 登录成功 {result.AccountName}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[qr {DateTime.Now:HH:mm:ss}] 登录失败: {ex}");
                lock (Gate)
                {
                    if (gen != _authGen) return;
                    _state = WebAuthState.Error;
                    _message = "二维码登录失败: " + ex.Message;
                    _email = "";
                    _qrDataUrl = "";
                    _codeTcs = null;
                }
            }
            finally
            {
                try { pumpCts?.Cancel(); } catch { }
                try { client?.Disconnect(); } catch { }
                if (pump != null) { try { await Task.WhenAny(pump, Task.Delay(1000)); } catch { } }
                try { pumpCts?.Dispose(); } catch { }
            }
        }

        private static async Task LoginFlowAsync(int gen, string username, string password, string initialCode, CancellationToken outerToken)
        {
            SteamClient? client = null;
            Task? pump = null;
            CancellationTokenSource? pumpCts = null;

            try
            {
                client = new SteamClient(SteamAuthSession.BuildConfiguration());
                var manager = new CallbackManager(client);
                var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
                manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
                {
                    connected.TrySetResult(false);
                });

                pumpCts = new CancellationTokenSource();
                var localCts = pumpCts;
                pump = Task.Run(async () =>
                {
                    while (!localCts.IsCancellationRequested)
                    {
                        manager.RunCallbacks();
                        await Task.Delay(50);
                    }
                });

                client.Connect();

                var winner = await Task.WhenAny(connected.Task, Task.Delay(25000, outerToken));
                if (winner != connected.Task || !connected.Task.Result)
                    throw new Exception("连接 Steam CM 失败或超时");

                string guardData = "";
                var existingAcct = AccountStore.FindByName(username);
                if (existingAcct != null)
                {
                    var cached = SteamAuthSession.LoadCache(existingAcct.SessionFile);
                    if (cached != null) guardData = cached.GuardData ?? "";
                }
                if (guardData.Length == 0) guardData = (Environment.GetEnvironmentVariable("STEAM_GUARD_DATA") ?? "").Trim();

                var details = new AuthSessionDetails
                {
                    Username = username,
                    Password = password,
                    GuardData = guardData.Length > 0 ? guardData : null,
                    IsPersistentSession = true,
                    DeviceFriendlyName = SteamAuthSession.NewDeviceName(),
                    Authenticator = new WebAuthenticator(gen, initialCode)
                };

                var authSession = await client.Authentication.BeginAuthSessionViaCredentialsAsync(details);
                Console.WriteLine($"[auth {DateTime.Now:HH:mm:ss}] 认证会话已建立");

                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerToken, timeout.Token);

                AuthPollResult? result = null;
                Exception? lastError = null;
                for (int attempt = 1; attempt <= 3 && result == null; attempt++)
                {
                    try
                    {
                        result = await authSession.PollingWaitForResultAsync(linked.Token);
                    }
                    catch (AsyncJobFailedException ex)
                    {
                        lastError = ex;
                        Console.WriteLine($"[auth {DateTime.Now:HH:mm:ss}] poll attempt {attempt} failed: {ex.Message}");
                        if (attempt < 3) await Task.Delay(1500, linked.Token);
                    }
                }
                if (result == null)
                    throw new Exception("Steam 验证会话失效或被取消（AsyncJobFailedException），请重新登录", lastError);

                var acct = AccountStore.RegisterLogin(result.AccountName);
                SteamAuthSession.SaveCache(acct.SessionFile, result.AccountName, result.RefreshToken, result.NewGuardData ?? "");
                TriggerGameLibsEnsure();
                Console.WriteLine($"[auth {DateTime.Now:HH:mm:ss}] 登录成功 {result.AccountName} → 账号 {acct.Id}");

                lock (Gate)
                {
                    if (gen != _authGen) return;
                    _state = WebAuthState.Success;
                    _message = $"登录成功：{result.AccountName}（会话已保存）";
                    _account = result.AccountName;
                    _email = "";
                    _codeTcs = null;
                }
                await CheckService.ResetSessionAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[auth {DateTime.Now:HH:mm:ss}] 登录失败: {ex}");
                lock (Gate)
                {
                    if (gen != _authGen) return;
                    _state = WebAuthState.Error;
                    _message = "登录失败: " + ex.Message;
                    _email = "";
                    _codeTcs = null;
                }
            }
            finally
            {
                try { pumpCts?.Cancel(); } catch { }
                try { client?.Disconnect(); } catch { }
                if (pump != null) { try { await Task.WhenAny(pump, Task.Delay(1000)); } catch { } }
                try { pumpCts?.Dispose(); } catch { }
            }
        }

        private static Task<string> WaitForCodeAsync(int gen, WebAuthState state, string message, string email)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Gate)
            {
                if (gen != _authGen)
                {
                    tcs.TrySetCanceled();
                    return tcs.Task;
                }
                _state = state;
                _message = message;
                _email = email;
                _codeTcs = tcs;
            }
            return tcs.Task;
        }

        private sealed class WebAuthenticator : IAuthenticator
        {
            private readonly int _gen;
            private string? _initialCode;

            public WebAuthenticator(int gen, string? initialCode = null)
            {
                _gen = gen;
                _initialCode = string.IsNullOrWhiteSpace(initialCode) ? null : initialCode.Trim();
            }

            // 登录表单里一起填的验证码：第一次需要时直接用掉，之后才走页面输入框
            private Task<string> NextCodeAsync(WebAuthState state, string message, string email)
            {
                if (_initialCode != null)
                {
                    string code = _initialCode;
                    _initialCode = null;
                    Console.WriteLine("[auth] 使用登录表单里填写的 Steam Guard 验证码");
                    return Task.FromResult(code);
                }
                return WaitForCodeAsync(_gen, state, message, email);
            }

            public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
                => NextCodeAsync(WebAuthState.WaitingDeviceCode,
                    "请输入 Steam 手机令牌验证码" + (previousCodeWasIncorrect ? "（上次不对，请重试）" : ""), "");

            public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
                => NextCodeAsync(WebAuthState.WaitingEmailCode,
                    $"邮箱验证码已发到 {email}" + (previousCodeWasIncorrect ? "（上次不对，已重发）" : ""), email);

            public Task<bool> AcceptDeviceConfirmationAsync()
            {
                Console.WriteLine($"[auth {DateTime.Now:HH:mm:ss}] 等待 Steam 手机 App 确认登录");
                lock (Gate)
                {
                    if (_gen == _authGen)
                    {
                        _state = WebAuthState.WaitingConfirmation;
                        _message = "请在 Steam 手机 App 中确认本次登录（确认后页面会自动刷新）";
                    }
                }
                return Task.FromResult(true);
            }
        }

        // ---------- /api/code ----------

        private static async Task HandleCodeAsync(HttpListenerContext ctx)
        {
            var form = await ReadFormAsync(ctx);
            if (!TryField(form, "code", out string code, out string derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            code = code.Trim();

            if (code.Length == 0)
            {
                await WriteJsonAsync(ctx, new { error = "验证码不能为空" });
                return;
            }

            TaskCompletionSource<string>? tcs;
            lock (Gate)
            {
                tcs = _codeTcs;
                if (tcs != null)
                {
                    _codeTcs = null;
                    _state = WebAuthState.Starting;
                    _message = "正在提交验证码…";
                    _email = "";
                }
            }

            if (tcs == null)
            {
                await WriteJsonAsync(ctx, new { error = "当前没有等待验证码" });
                return;
            }

            tcs.TrySetResult(code);
            await WriteJsonAsync(ctx, StatusJson(ctx));
        }

        // ---------- /check ----------

        private static async Task HandleCheckAsync(HttpListenerContext ctx)
        {
            if (!GameLibs.Ready)
            {
                await WriteJsonAsync(ctx, new { error = "游戏运行库尚未就绪（缺少官方 DLL 或正在自动下载）: " + (GameLibs.Error.Length > 0 ? GameLibs.Error : GameLibs.Status) });
                return;
            }
            var form = await ReadFormAsync(ctx);
            if (!TryField(form, "code", out string code, out string derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            code = code.Trim().ToUpperInvariant();

            if (code.Length != 8)
            {
                await WriteJsonAsync(ctx, new { error = "房间码应为 8 位" });
                return;
            }

            bool anyLogged = false;
            foreach (var a in AccountStore.Snapshot().Accounts)
            {
                var cache = SteamAuthSession.LoadCache(a.SessionFile);
                if (cache != null && !string.IsNullOrEmpty(cache.RefreshToken)) { anyLogged = true; break; }
            }
            if (!anyLogged)
            {
                await WriteJsonAsync(ctx, new { error = "尚未登录 Steam，请先在上方登录" });
                return;
            }

            // Web 查询优先级最高：直接插到查询队列最前
            var result = await CheckService.CheckAsync(code, priority: true);

            await WriteJsonAsync(ctx, new
            {
                exitCode = result.ExitCode,
                output = result.ToText() + "\n",
                alive = result.Alive,
                detail = result.Detail,
                overloaded = result.Overloaded,
                players = result.PlayerCount,
                full = result.Full,
                maxPlayers = result.MaxPlayers,
                account = result.AccountName,
                ascent = result.HasAscent ? (int?)result.Ascent : null,
                customRun = result.HasRunSettings ? (bool?)result.RunSettingsCustom : null,
                map = result.HasMap ? result.MapName : null,
                scene = result.HasScene ? result.SceneName : null,
                rotationIndex = result.HasRotation ? (int?)result.RotationIndex : null,
                biomes = result.HasRotation ? result.Biomes : null,
                variants = result.HasRotation ? result.BiomeVariants : null,
                host = string.IsNullOrEmpty(result.HostName) ? null : result.HostName,
                hostSteamId = string.IsNullOrEmpty(result.HostSteamId) ? null : result.HostSteamId,
                playerNames = result.PlayerNames,
            });
        }

        // ---------- OneBot 配置 ----------

        private static async Task HandleOneBotAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, OneBotBridge.GetState());
                return;
            }

            var form = await ReadFormAsync(ctx);
            string derr = "";
            if (!TryField(form, "url", out string url, out derr) ||
                !TryField(form, "token", out string token, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            if (!TryField(form, "clear_token", out string clear, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            if (!TryField(form, "reverseEnabled", out string revEn, out derr) ||
                !TryField(form, "reversePort", out string revPortRaw, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            url = url.Trim();
            token = token.Trim();
            clear = clear.Trim();
            bool clearToken = clear == "1" || clear.Equals("true", StringComparison.OrdinalIgnoreCase);

            if (url.Length > 0)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != "ws" && uri.Scheme != "wss"))
                {
                    await WriteJsonAsync(ctx, new { error = "WebSocket 地址需为 ws:// 或 wss://" });
                    return;
                }
            }
            bool? reverseEnabled = null;
            if (!string.IsNullOrWhiteSpace(revEn))
                reverseEnabled = revEn.Trim() == "1" || revEn.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            int? reversePort = null;
            if (!string.IsNullOrWhiteSpace(revPortRaw))
            {
                if (!int.TryParse(revPortRaw.Trim(), out int port) || port < 1 || port > 65535)
                {
                    await WriteJsonAsync(ctx, new { error = "反向 WS 端口应为 1~65535" });
                    return;
                }
                reversePort = port;
            }

            OneBotBridge.UpdateConfig(url, token, clearToken, reverseEnabled, reversePort);
            await WriteJsonAsync(ctx, OneBotBridge.GetState());
        }

        // ---------- 下游 AI 配置 ----------

        private static async Task HandleAiAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, AiBridge.GetState());
                return;
            }

            var form = await ReadFormAsync(ctx);
            string derr = "";
            if (!TryField(form, "url", out string url, out derr) ||
                !TryField(form, "token", out string token, out derr) ||
                !TryField(form, "clear_token", out string clear, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            if (!TryField(form, "reverseEnabled", out string revEn, out derr) ||
                !TryField(form, "reversePort", out string revPortRaw, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            url = url.Trim();
            token = token.Trim();
            clear = clear.Trim();
            bool clearToken = clear == "1" || clear.Equals("true", StringComparison.OrdinalIgnoreCase);

            if (url.Length > 0)
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != "ws" && uri.Scheme != "wss"))
                {
                    await WriteJsonAsync(ctx, new { error = "WebSocket 地址需为 ws:// 或 wss://" });
                    return;
                }
            }
            bool? reverseEnabled = null;
            if (!string.IsNullOrWhiteSpace(revEn))
                reverseEnabled = revEn.Trim() == "1" || revEn.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            int? reversePort = null;
            if (!string.IsNullOrWhiteSpace(revPortRaw))
            {
                if (!int.TryParse(revPortRaw.Trim(), out int port) || port < 1 || port > 65535)
                {
                    await WriteJsonAsync(ctx, new { error = "反向 WS 端口应为 1~65535" });
                    return;
                }
                reversePort = port;
            }

            AiBridge.UpdateConfig(url, token, clearToken, reverseEnabled, reversePort);
            await WriteJsonAsync(ctx, AiBridge.GetState());
        }

        // ---------- 管理员 ----------

        private static bool IsAdmin(HttpListenerContext ctx)
        {
            var cookie = ctx.Request.Cookies["rc_admin"];
            return cookie != null && AdminAuth.ValidateSession(cookie.Value);
        }

        private static void SetAdminCookie(HttpListenerContext ctx, string? token)
        {
            double days = RoomSettings.AdminSessionDays;
            string header = string.IsNullOrEmpty(token)
                ? "rc_admin=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0"
                : $"rc_admin={token}; Path=/; HttpOnly; SameSite=Lax; Max-Age={(long)(days * 86400)}";
            try
            {
                ctx.Response.Headers.Add("Set-Cookie", header);
            }
            catch
            {
                var c = new Cookie("rc_admin", token ?? "") { Path = "/", HttpOnly = true };
                c.Expires = string.IsNullOrEmpty(token) ? DateTime.UtcNow.AddDays(-1) : DateTime.UtcNow.AddDays(days);
                ctx.Response.Cookies.Add(c);
            }
        }

        private static async Task HandleAdminAsync(HttpListenerContext ctx, string path)
        {
            if (path == "/api/admin/status")
            {
                await WriteJsonAsync(ctx, new
                {
                    initialized = AdminAuth.IsInitialized,
                    loggedIn = IsAdmin(ctx)
                });
                return;
            }

            if (ctx.Request.HttpMethod != "POST")
            {
                await WriteJsonAsync(ctx, new { error = "Method Not Allowed" });
                return;
            }

            if (path == "/api/admin/logout")
            {
                var cookie = ctx.Request.Cookies["rc_admin"];
                AdminAuth.RemoveSession(cookie?.Value);
                SetAdminCookie(ctx, null);
                await WriteJsonAsync(ctx, new { ok = true });
                return;
            }

            if (path == "/api/admin/setup")
            {
                var form = await ReadFormAsync(ctx);
                if (!TryField(form, "password", out string password, out string derr))
                {
                    await WriteJsonAsync(ctx, new { error = derr });
                    return;
                }
                if (AdminAuth.IsInitialized)
                {
                    await WriteJsonAsync(ctx, new { error = "管理员密码已设置，请直接登录" });
                    return;
                }
                if (password.Length < 6 || password.Length > 100)
                {
                    await WriteJsonAsync(ctx, new { error = "管理员密码长度需在 6~100 之间" });
                    return;
                }
                if (!AdminAuth.Setup(password))
                {
                    await WriteJsonAsync(ctx, new { error = "设置管理员密码失败" });
                    return;
                }
                string token = AdminAuth.CreateSession();
                SetAdminCookie(ctx, token);
                await WriteJsonAsync(ctx, new { initialized = true, loggedIn = true });
                return;
            }

            if (path == "/api/admin/login")
            {
                var form = await ReadFormAsync(ctx);
                if (!TryField(form, "password", out string password, out string derr))
                {
                    await WriteJsonAsync(ctx, new { error = derr });
                    return;
                }
                if (!AdminAuth.IsInitialized)
                {
                    await WriteJsonAsync(ctx, new { error = "尚未设置管理员密码，请先设置" });
                    return;
                }
                if (password.Length > 256)
                {
                    await WriteJsonAsync(ctx, new { error = "管理员密码错误" });
                    return;
                }
                string ip = ClientIp(ctx);
                if (LoginThrottled(ip))
                {
                    await WriteJsonAsync(ctx, new { error = "登录尝试过于频繁，请稍后再试" });
                    return;
                }
                if (!AdminAuth.Verify(password))
                {
                    NoteLoginFailure(ip);
                    Console.WriteLine($"[admin] {DateTime.Now:HH:mm:ss} 管理员登录失败 ip={ip}");
                    await WriteJsonAsync(ctx, new { error = "管理员密码错误" });
                    return;
                }
                ClearLoginFailures(ip);
                string token = AdminAuth.CreateSession();
                SetAdminCookie(ctx, token);
                await WriteJsonAsync(ctx, new { initialized = true, loggedIn = true });
                return;
            }

            await WriteJsonAsync(ctx, new { error = "not found" });
        }

        // ---------- MCP 开关 ----------

        private static async Task HandleMcpConfigAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, new { enabled = McpSettings.Enabled });
                return;
            }

            var form = await ReadFormAsync(ctx);
            if (!TryField(form, "enabled", out string v, out string derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            v = v.Trim().ToLowerInvariant();
            bool enabled = v == "1" || v == "true" || v == "on";
            McpSettings.SetEnabled(enabled);
            await WriteJsonAsync(ctx, new { enabled = McpSettings.Enabled });
        }

        // ---------- 查询策略（免排队名单 / 群聊多码限制） ----------

        private static object PolicyJson()
        {
            var bypass = new List<string>();
            foreach (var qq in OneBotPolicy.GetBypass()) bypass.Add(qq.ToString());
            return new
            {
                groupMultiCooldownSeconds = OneBotPolicy.GroupMultiCooldownSeconds,
                bypass
            };
        }

        private static async Task HandlePolicyAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, PolicyJson());
                return;
            }

            var form = await ReadFormAsync(ctx);
            string derr = "";
            if (!TryField(form, "op", out string op, out derr) ||
                !TryField(form, "qq", out string qqText, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            op = op.Trim().ToLowerInvariant();
            qqText = qqText.Trim();
            if (!long.TryParse(qqText, out long qq) || qq <= 0)
            {
                await WriteJsonAsync(ctx, new { error = "QQ 号应为正整数" });
                return;
            }
            if (op == "add") OneBotPolicy.AddBypass(qq);
            else if (op == "remove") OneBotPolicy.RemoveBypass(qq);
            else
            {
                await WriteJsonAsync(ctx, new { error = "op 应为 add 或 remove" });
                return;
            }
            await WriteJsonAsync(ctx, PolicyJson());
        }

        // ---------- 时间限制设置 ----------

        private static object SettingsJson()
        {
            return new
            {
                queueWaitSeconds = RoomSettings.QueueWaitSeconds,
                accountCooldownSeconds = RoomSettings.AccountCooldownSeconds,
                groupMultiCooldownSeconds = RoomSettings.GroupMultiCooldownSeconds,
                deadCacheTtlSeconds = RoomSettings.DeadCacheTtlSeconds,
                codeCacheTtlSeconds = RoomSettings.CodeCacheTtlSeconds,
                adminSessionDays = RoomSettings.AdminSessionDays,
                checkConcurrency = RoomSettings.CheckConcurrency,
                prewarmRegions = RoomSettings.PrewarmRegions ? 1 : 0,
            };
        }

        private static async Task HandleSettingsAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, SettingsJson());
                return;
            }

            var form = await ReadFormAsync(ctx);
            var values = new Dictionary<string, double>();
            foreach (var key in new[] { "queueWaitSeconds", "accountCooldownSeconds", "groupMultiCooldownSeconds", "deadCacheTtlSeconds", "codeCacheTtlSeconds", "adminSessionDays", "checkConcurrency", "prewarmRegions" })
            {
                if (!TryField(form, key, out string raw, out string err))
                {
                    await WriteJsonAsync(ctx, new { error = err });
                    return;
                }
                if (key == "checkConcurrency" && raw.Trim().Length == 0)
                {
                    values[key] = RoomSettings.CheckConcurrency;   // 兼容旧客户端：没传则保持当前并发数
                    continue;
                }
                if (key == "prewarmRegions" && raw.Trim().Length == 0)
                {
                    values[key] = RoomSettings.PrewarmRegions ? 1 : 0;
                    continue;
                }
                if (!double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
                {
                    await WriteJsonAsync(ctx, new { error = $"参数 {key} 应为数字" });
                    return;
                }
                values[key] = v;
            }

            bool ok = RoomSettings.Update(
                values["queueWaitSeconds"],
                values["accountCooldownSeconds"],
                values["groupMultiCooldownSeconds"],
                values["deadCacheTtlSeconds"],
                values["codeCacheTtlSeconds"],
                values["adminSessionDays"],
                values["checkConcurrency"],
                values["prewarmRegions"]);
            if (!ok)
            {
                await WriteJsonAsync(ctx, new { error = "数值不合法：等待超时/缓存 TTL/会话天数必须 > 0，冷却时间必须 ≥ 0，并发数 1~50" });
                return;
            }
            await WriteJsonAsync(ctx, SettingsJson());
        }

        // ---------- 退出 Steam 登录 ----------

        private static async Task HandleSteamLogoutAsync(HttpListenerContext ctx)
        {
            lock (Gate)
            {
                _authGen++;
                try { _outerCts?.Cancel(); } catch { }
                _codeTcs?.TrySetCanceled();
                _codeTcs = null;
                _outerCts = null;
                _state = WebAuthState.Idle;
                _message = "尚未登录 Steam";
                _email = "";
                _account = "";
                _qrDataUrl = "";
            }
            // 删除所有账号的会话缓存（账号条目保留，重新登录即可恢复）
            foreach (var a in AccountStore.Snapshot().Accounts)
            {
                try { if (File.Exists(a.SessionFile)) File.Delete(a.SessionFile); }
                catch (Exception ex) { Console.WriteLine("[auth] 删除会话缓存失败: " + ex.Message); }
            }
            try
            {
                string legacy = CheckService.SessionFile;
                if (File.Exists(legacy)) File.Delete(legacy);
            }
            catch { }
            await CheckService.ResetSessionAsync();
            Console.WriteLine("[auth] 已退出全部 Steam 登录（会话缓存已删除）");
            await WriteJsonAsync(ctx, StatusJson(ctx));
        }

        // ---------- Steam 多账号 / 负载模式 ----------

        private static object AccountsJson()
        {
            var snap = AccountStore.Snapshot();
            var list = new List<object>();
            foreach (var a in snap.Accounts)
            {
                var cache = SteamAuthSession.LoadCache(a.SessionFile);
                bool loggedIn = cache != null && !string.IsNullOrEmpty(cache.RefreshToken);
                list.Add(new
                {
                    id = a.Id,
                    name = a.Name,
                    steamId = a.SteamId,
                    weight = a.Weight,
                    priority = a.Priority,
                    enabled = a.Enabled,
                    primary = a.Primary,
                    loggedIn
                });
            }
            return new { mode = snap.Mode, accounts = list };
        }

        private static async Task HandleAccountsAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, AccountsJson());
                return;
            }

            var form = await ReadFormAsync(ctx);
            string derr = "";
            if (!TryField(form, "op", out string op, out derr))
            {
                await WriteJsonAsync(ctx, new { error = derr });
                return;
            }
            op = op.Trim().ToLowerInvariant();
            bool changed = false;
            switch (op)
            {
                case "mode":
                {
                    if (!TryField(form, "mode", out string mode, out derr)) { await WriteJsonAsync(ctx, new { error = derr }); return; }
                    AccountStore.SetMode(mode.Trim().ToLowerInvariant());
                    changed = true;
                    break;
                }
                case "primary":
                {
                    if (!TryField(form, "id", out string id, out derr)) { await WriteJsonAsync(ctx, new { error = derr }); return; }
                    if (!AccountStore.SetPrimary(id.Trim())) { await WriteJsonAsync(ctx, new { error = "账号不存在" }); return; }
                    changed = true;
                    break;
                }
                case "weight":
                {
                    if (!TryField(form, "id", out string id, out derr) || !TryField(form, "weight", out string w, out derr)) { await WriteJsonAsync(ctx, new { error = derr }); return; }
                    if (!double.TryParse(w.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double wv) || wv <= 0)
                    {
                        await WriteJsonAsync(ctx, new { error = "权重应为大于 0 的数字" });
                        return;
                    }
                    if (!AccountStore.SetWeight(id.Trim(), wv)) { await WriteJsonAsync(ctx, new { error = "账号不存在" }); return; }
                    changed = true;
                    break;
                }
                case "priority":
                {
                    if (!TryField(form, "id", out string id, out derr) || !TryField(form, "priority", out string p, out derr)) { await WriteJsonAsync(ctx, new { error = derr }); return; }
                    if (!int.TryParse(p.Trim(), out int pv))
                    {
                        await WriteJsonAsync(ctx, new { error = "优先级应为整数（数字越低优先级越高）" });
                        return;
                    }
                    if (!AccountStore.SetPriority(id.Trim(), pv)) { await WriteJsonAsync(ctx, new { error = "账号不存在" }); return; }
                    changed = true;
                    break;
                }
                case "enable":
                {
                    if (!TryField(form, "id", out string id, out derr) || !TryField(form, "enabled", out string en, out derr)) { await WriteJsonAsync(ctx, new { error = derr }); return; }
                    bool enabled = en.Trim() == "1" || en.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
                    if (!AccountStore.SetEnabled(id.Trim(), enabled)) { await WriteJsonAsync(ctx, new { error = "账号不存在" }); return; }
                    changed = true;
                    break;
                }
                case "remove":
                {
                    if (!TryField(form, "id", out string id, out derr)) { await WriteJsonAsync(ctx, new { error = derr }); return; }
                    var removed = AccountStore.Remove(id.Trim());
                    if (removed != null)
                    {
                        try { if (File.Exists(removed.SessionFile)) File.Delete(removed.SessionFile); } catch { }
                        changed = true;
                    }
                    break;
                }
                default:
                    await WriteJsonAsync(ctx, new { error = "未知操作 op" });
                    return;
            }
            if (changed) await CheckService.ResetSessionAsync();
            await WriteJsonAsync(ctx, AccountsJson());
        }

        // ---------- OneBot 回复语句模板 ----------

        private static object RepliesJson()
        {
            return new
            {
                singleAlive = ReplySettings.SingleAlive,
                singleDead = ReplySettings.SingleDead,
                activeHeader = ReplySettings.ActiveHeader,
                activeLine = ReplySettings.ActiveLine,
                noActive = ReplySettings.NoActive,
                accountCooldown = ReplySettings.AccountCooldown,
                groupCooldown = ReplySettings.GroupCooldown,
                overload = ReplySettings.Overload,
                playersUnknown = ReplySettings.PlayersUnknown,
            };
        }

        private static async Task HandleRepliesAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, RepliesJson());
                return;
            }

            var form = await ReadFormAsync(ctx);
            var keys = new[] { "singleAlive", "singleDead", "activeHeader", "activeLine", "noActive", "accountCooldown", "groupCooldown", "overload", "playersUnknown" };
            var vals = new Dictionary<string, string>();
            foreach (var key in keys)
            {
                if (!TryField(form, key, out string v, out string err))
                {
                    await WriteJsonAsync(ctx, new { error = err });
                    return;
                }
                if (v.Length > 500)
                {
                    await WriteJsonAsync(ctx, new { error = $"参数 {key} 过长（最多 500 字）" });
                    return;
                }
                vals[key] = v;
            }
            bool ok = ReplySettings.Update(vals["singleAlive"], vals["singleDead"], vals["activeHeader"], vals["activeLine"],
                vals["noActive"], vals["accountCooldown"], vals["groupCooldown"], vals["overload"], vals["playersUnknown"]);
            if (!ok)
            {
                await WriteJsonAsync(ctx, new { error = "保存失败" });
                return;
            }
            await WriteJsonAsync(ctx, RepliesJson());
        }

        // ---------- 英文参数人工翻译 ----------

        private static async Task HandleTranslationsAsync(HttpListenerContext ctx)
        {
            if (ctx.Request.HttpMethod == "GET")
            {
                await WriteJsonAsync(ctx, new { text = Translations.ToText(), map = Translations.Snapshot() });
                return;
            }
            var form = await ReadFormAsync(ctx);
            if (!TryField(form, "text", out string text, out string err))
            {
                await WriteJsonAsync(ctx, new { error = err });
                return;
            }
            if (text.Length > 20000)
            {
                await WriteJsonAsync(ctx, new { error = "翻译内容过长（最多 20000 字）" });
                return;
            }
            if (!Translations.UpdateFromText(text))
            {
                await WriteJsonAsync(ctx, new { error = "保存翻译失败" });
                return;
            }
            await WriteJsonAsync(ctx, new { text = Translations.ToText(), map = Translations.Snapshot() });
        }

        private static bool TryField(Dictionary<string, string> form, string name, out string value, out string error)
            => WebCrypto.TryDecrypt(form.GetValueOrDefault(name, ""), out value, out error);

        // ---------- 基础 IO ----------

        private const int MaxFormBodyChars = 256 * 1024;   // 请求体上限，防内存 DoS

        private static async Task<Dictionary<string, string>> ReadFormAsync(HttpListenerContext ctx)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string body = "";
            if (ctx.Request.HasEntityBody)
            {
                using var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
                var sb = new StringBuilder();
                var buf = new char[8192];
                int n;
                while ((n = await sr.ReadAsync(buf, 0, buf.Length)) > 0)
                {
                    if (sb.Length + n > MaxFormBodyChars) throw new Exception("请求体过大");
                    sb.Append(buf, 0, n);
                }
                body = sb.ToString();
            }

            string contentType = ctx.Request.ContentType ?? "";
            if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase) && body.Length > 0)
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        dict[p.Name] = p.Value.ValueKind == JsonValueKind.String
                            ? p.Value.GetString() ?? ""
                            : p.Value.ToString();
                    }
                }
                return dict;
            }

            string raw = body.Length > 0 ? body : (ctx.Request.Url?.Query ?? "").TrimStart('?');
            foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int i = pair.IndexOf('=');
                string k = i >= 0 ? pair[..i] : pair;
                string v = i >= 0 ? pair[(i + 1)..] : "";
                dict[WebUtility.UrlDecode(k)] = WebUtility.UrlDecode(v.Replace('+', ' '));
            }
            return dict;
        }

        private static async Task WriteJsonAsync(HttpListenerContext ctx, object obj)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(obj);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }

        private static async Task WriteStaticAsync(HttpListenerContext ctx, string name, string contentType)
        {
            try
            {
                string full = Path.Combine(AppContext.BaseDirectory, "wwwroot", name);
                if (!File.Exists(full))
                {
                    ctx.Response.StatusCode = 404;
                    await WriteTextAsync(ctx, "not found");
                    return;
                }
                byte[] bytes = await File.ReadAllBytesAsync(full);
                try { ctx.Response.Headers["Cache-Control"] = "public, max-age=86400"; } catch { }
                await WriteBytesAsync(ctx, contentType, bytes);
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }

        private static Task WriteHtmlAsync(HttpListenerContext ctx, string html) => WriteBytesAsync(ctx, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));

        private static Task WriteTextAsync(HttpListenerContext ctx, string text) => WriteBytesAsync(ctx, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));

        private static async Task WriteBytesAsync(HttpListenerContext ctx, string contentType, byte[] bytes)
        {
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }

    }
}
