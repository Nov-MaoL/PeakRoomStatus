using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PeakRoomStatus
{
    internal sealed class RoomCheckResult
    {
        public string Code = "";
        public string Region = "";
        public int ExitCode;
        public string Detail = "";
        public bool Overloaded;
        public int PlayerCount = -1;   // 实际人数（不含探针），-1 = 未知
        public bool Full;
        public int MaxPlayers;
        public long TicketMs;
        public long PhotonMs;
        public long TotalMs;
        public string AccountId = "";
        public string AccountName = "";

        // 入房时从主机 RPC 拿到的附加信息
        public bool HasAscent;
        public int Ascent = -1;
        public bool HasRunSettings;
        public bool RunSettingsCustom;
        public bool HasMap;
        public int MapSegment = -1;
        public bool HasScene;
        public string SceneName = "";
        // 按场景名（Level_N）查 PeakAMap 轮替表得到的群系/变体
        public bool HasRotation;
        public int RotationIndex = -1;
        public string[] Biomes = Array.Empty<string>();
        public string[] BiomeVariants = Array.Empty<string>();
        public string HostName = "";
        public string HostSteamId = "";
        public string[] PlayerNames = Array.Empty<string>();

        public bool Alive => ExitCode == 0;

        public string AscentText => PeakGameData.AscentText(HasAscent, Ascent);
        public string DifficultyText => PeakGameData.DifficultyText(HasAscent, Ascent);
        public string RunSettingsText => PeakGameData.RunSettingsText(HasRunSettings, RunSettingsCustom);
        // 当前层实际群系：优先用轮替表里该层群系（如 Level_155 第 2 层 = Roots），否则退回 Segment 通用名
        public string MapName
        {
            get
            {
                if (!HasMap) return "";
                if (HasRotation && MapSegment >= 0 && MapSegment < Biomes.Length && !string.IsNullOrEmpty(Biomes[MapSegment]))
                    return Biomes[MapSegment];
                return PeakGameData.SegmentName(MapSegment);
            }
        }

        public string ToText()
        {
            string header = $"房间码: {Code}  区域: {Region}\n";
            return header + Detail + $"\n[timing] ticket={TicketMs}ms photon={PhotonMs}ms total={TotalMs}ms";
        }
    }

    /// <summary>
    /// 共享的查房入口：Web / MCP / OneBot 都走这里（串行锁 + 会话 + Photon 连接池 + 票缓存）。
    /// 已失效的房间码会记入 24h 负缓存（持久化到会话缓存同目录的 dead_codes.json），下次直接跳过查询。
    /// </summary>
    internal static class CheckService
    {
        private static readonly SemaphoreSlim SessionLock = new(1, 1);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SteamAuthSession> _sessions = new();
        private static readonly object BalanceLock = new();
        private static readonly Dictionary<string, double> BalanceCurrent = new();

        // 查询队列：最多同时处理 RoomSettings.CheckConcurrency 个查询（默认 1 = 串行）；
        // FIFO 排队，priority 插到队首；排队超时返回 Overloaded。每个并发槽有自己的 Photon 连接。
        private static readonly object QueueLock = new();
        private static readonly LinkedList<QueueEntry> WaitQueue = new();
        private static int _queueRunning;
        private static readonly HashSet<int> BusySlots = new();
        private static int _slotCounter = 1000;

        private sealed class QueueEntry
        {
            public readonly TaskCompletionSource<int> Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static int TakeSlotLocked()
        {
            int max = RoomSettings.CheckConcurrency;
            for (int i = 0; i < max; i++)
                if (BusySlots.Add(i)) return i;
            int slot = _slotCounter++;
            BusySlots.Add(slot);
            return slot;
        }

        private static readonly object AccountLock = new();
        private static readonly Dictionary<string, long> AccountSlots = new(); // key -> 上次查询的 TickCount64(ms)

        /// <summary>同一账号冷却（默认 30s，Web 可配置）检查；返回 false 表示还在冷却中。</summary>
        public static bool TryAcquireAccountSlot(string accountKey, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (string.IsNullOrEmpty(accountKey)) return true;
            double cooldownMs = RoomSettings.AccountCooldownSeconds * 1000.0;
            if (cooldownMs <= 0) return true;

            lock (AccountLock)
            {
                long now = Environment.TickCount64;
                if (AccountSlots.TryGetValue(accountKey, out long last))
                {
                    long elapsed = now - last;
                    if (elapsed < cooldownMs)
                    {
                        retryAfterSeconds = (int)Math.Ceiling((cooldownMs - elapsed) / 1000.0);
                        return false;
                    }
                }
                AccountSlots[accountKey] = now;
                if (AccountSlots.Count > 10000)
                {
                    long pruneBefore = now - (long)cooldownMs;
                    var dead = new List<string>();
                    foreach (var kv in AccountSlots)
                        if (kv.Value < pruneBefore) dead.Add(kv.Key);
                    foreach (var k in dead) AccountSlots.Remove(k);
                }
                return true;
            }
        }

        private static async Task<int> AcquireQueueAsync(TimeSpan maxWait, bool priority = false)
        {
            QueueEntry entry;
            lock (QueueLock)
            {
                if (_queueRunning < RoomSettings.CheckConcurrency && WaitQueue.Count == 0)
                {
                    _queueRunning++;
                    return TakeSlotLocked();
                }
                entry = new QueueEntry();
                if (priority) WaitQueue.AddFirst(entry);   // Web / 免排队账号插队
                else WaitQueue.AddLast(entry);
            }

            var winner = await Task.WhenAny(entry.Signal.Task, Task.Delay(maxWait));
            if (winner == entry.Signal.Task) return entry.Signal.Task.Result;

            lock (QueueLock)
            {
                if (entry.Signal.Task.IsCompletedSuccessfully) return entry.Signal.Task.Result;   // 刚好轮到
                WaitQueue.Remove(entry);
                return -1;
            }
        }

        private static void ReleaseQueue(int slot)
        {
            lock (QueueLock)
            {
                _queueRunning--;
                BusySlots.Remove(slot);
                if (WaitQueue.Count > 0)
                {
                    var entry = WaitQueue.First!.Value;
                    WaitQueue.RemoveFirst();
                    _queueRunning++;
                    entry.Signal.TrySetResult(TakeSlotLocked());
                }
            }
        }

        // 负缓存：code -> unix 过期时间
        private static readonly object DeadLock = new();
        private static readonly Dictionary<string, long> DeadUntil = new();
        private static DateTime _deadFileMtime = DateTime.MinValue;

        public static bool IsSessionConnected => !_sessions.IsEmpty;

        public static string SessionFile
        {
            get
            {
                string f = (Environment.GetEnvironmentVariable("STEAM_SESSION_FILE") ?? "").Trim();
                return f.Length > 0 ? f : "steam.session.json";
            }
        }

        private static long DeadTtlSeconds => (long)RoomSettings.DeadCacheTtlSeconds;

        private static string DeadFile
        {
            get
            {
                try
                {
                    string f = (Environment.GetEnvironmentVariable("ROOMCHECK_DEAD_FILE") ?? "").Trim();
                    if (f.Length > 0) return f;
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(SessionFile));
                    return string.IsNullOrEmpty(dir) ? "dead_codes.json" : Path.Combine(dir, "dead_codes.json");
                }
                catch { return "dead_codes.json"; }
            }
        }

        // ---------- 负缓存（其他进程改了文件也会被重新加载） ----------

        private static void RefreshDeadLocked()
        {
            try
            {
                string path = DeadFile;
                if (!File.Exists(path))
                {
                    DeadUntil.Clear();
                    _deadFileMtime = DateTime.MinValue;
                    return;
                }
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                if (mtime == _deadFileMtime) return;
                _deadFileMtime = mtime;
                DeadUntil.Clear();
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long exp))
                            DeadUntil[p.Name] = exp;
                    }
                }
                PruneDeadLocked();
            }
            catch { }
        }

        private static void PruneDeadLocked()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<string>? expired = null;
            foreach (var kv in DeadUntil)
            {
                if (kv.Value <= now) (expired ??= new List<string>()).Add(kv.Key);
            }
            if (expired != null)
                foreach (var k in expired) DeadUntil.Remove(k);
        }

        private static void SaveDeadLocked()
        {
            try
            {
                PruneDeadLocked();
                string path = DeadFile;
                string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(DeadUntil));
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                _deadFileMtime = File.GetLastWriteTimeUtc(path);
            }
            catch { }
        }

        /// <summary>该房间码是否已在失效负缓存中（命中后不再查询）。</summary>
        public static bool IsDeadCodeCached(string code)
        {
            string c = (code ?? "").Trim().ToUpperInvariant();
            return IsDeadCached(c);
        }

        private static bool IsDeadCached(string code)
        {
            lock (DeadLock)
            {
                RefreshDeadLocked();
                return DeadUntil.TryGetValue(code, out long exp) && exp > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }
        }

        private static void MarkDead(string code)
        {
            lock (DeadLock)
            {
                RefreshDeadLocked();
                DeadUntil[code] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + DeadTtlSeconds;
                SaveDeadLocked();
            }
        }

        public static void ClearDeadCode(string code)
        {
            lock (DeadLock)
            {
                RefreshDeadLocked();
                if (DeadUntil.Remove(code)) SaveDeadLocked();
            }
        }

        // ---------- 会话（多账号：accountId → SteamAuthSession） ----------

        private static async Task<SteamAuthSession> GetAccountSessionAsync(SteamAccount acct)
        {
            await SessionLock.WaitAsync();
            try
            {
                if (_sessions.TryGetValue(acct.Id, out var existing)) return existing;
                var cache = SteamAuthSession.LoadCache(acct.SessionFile);
                if (cache == null || string.IsNullOrEmpty(cache.RefreshToken))
                    throw new Exception("账号未登录: " + acct.Name);
                var s = new SteamAuthSession();
                await s.ConnectAsync(acct.SessionFile);
                _sessions[acct.Id] = s;
                try { if (s.SteamId != null) AccountStore.SetSteamId(acct.Id, s.SteamId.ToString()); } catch { }
                return s;
            }
            finally { SessionLock.Release(); }
        }

        private static async Task DropAccountSessionAsync(string accountId)
        {
            await SessionLock.WaitAsync();
            try
            {
                if (_sessions.TryRemove(accountId, out var s))
                {
                    try { await s.DisposeAsync(); } catch { }
                }
                PhotonPool.ResetAccount(accountId);
            }
            finally { SessionLock.Release(); }
        }

        public static async Task ResetSessionAsync()
        {
            await SessionLock.WaitAsync();
            try
            {
                foreach (var kv in _sessions)
                {
                    try { await kv.Value.DisposeAsync(); } catch { }
                }
                _sessions.Clear();
                PhotonPool.ResetAll();
            }
            finally { SessionLock.Release(); }
        }

        /// <summary>
        /// 启动预热：对所有已登录的启用账号，按并发槽（预算内）连接全部 Photon 区域，
        /// 让首次查询无需等待建连。由 RoomSettings.PrewarmRegions 控制（默认开启）。
        /// </summary>
        public static async Task WarmupAllAsync()
        {
            if (!RoomSettings.PrewarmRegions) return;
            try
            {
                var snap = AccountStore.Snapshot();
                var accounts = new List<SteamAccount>();
                foreach (var a in snap.Accounts)
                {
                    if (!a.Enabled) continue;
                    var cache = SteamAuthSession.LoadCache(a.SessionFile);
                    if (cache == null || string.IsNullOrEmpty(cache.RefreshToken)) continue;
                    accounts.Add(a);
                }
                if (accounts.Count == 0) return;

                string[] regions = Program.RegionList;
                int concurrency = RoomSettings.CheckConcurrency;
                const int MaxTotalConns = 48;
                int slotsPerAccount = Math.Max(1, Math.Min(concurrency, MaxTotalConns / (regions.Length * accounts.Count)));
                Console.WriteLine($"[warmup] 开始预热：{accounts.Count} 个账号 × {slotsPerAccount} 并发槽 × {regions.Length} 个区域");

                foreach (var acct in accounts)
                {
                    try
                    {
                        var session = await GetAccountSessionAsync(acct);
                        await session.GetTicketHexAsync(3527290);
                        for (int slot = 0; slot < slotsPerAccount; slot++)
                        {
                            foreach (var region in regions)
                            {
                                try
                                {
                                    await PhotonPool.WarmupAsync(acct.Id, slot, region,
                                        () => session.GetTicketHexAsync(3527290), session.SteamId!.ToString());
                                }
                                catch (Exception ex) { Console.WriteLine($"[warmup] {acct.Name} {region}: {ex.Message}"); }
                            }
                        }
                    }
                    catch (Exception ex) { Console.WriteLine($"[warmup] 账号 {acct.Name} 失败: {ex.Message}"); }
                }
                // 等所有连接连上 Master（最多 15 秒），再报告完成
                var swReady = Stopwatch.StartNew();
                while (swReady.Elapsed < TimeSpan.FromSeconds(15))
                {
                    var (ready, total) = PhotonPool.ReadyCount();
                    if (total > 0 && ready >= total) break;
                    await Task.Delay(300);
                }
                var (r2, t2) = PhotonPool.ReadyCount();
                Console.WriteLine($"[warmup] 完成（已连接 {r2}/{t2}，用时 {swReady.ElapsedMilliseconds}ms）");
                var readyRegions = new List<string>();
                var downRegions = new List<string>();
                foreach (var acct in accounts)
                {
                    for (int slot = 0; slot < slotsPerAccount; slot++)
                    {
                        foreach (var region in regions)
                        {
                            if (PhotonPool.IsReady(acct.Id, slot, region)) readyRegions.Add(region);
                            else downRegions.Add(region);
                        }
                    }
                }
                Console.WriteLine("[warmup] 已就绪区域: " + string.Join(",", readyRegions));
                Console.WriteLine("[warmup] 未就绪区域: " + string.Join(",", downRegions));
            }
            catch (Exception ex) { Console.WriteLine("[warmup] 异常: " + ex.Message); }
        }

        /// <summary>平滑加权轮询（smooth WRR）：从给定账号组里选出一个首选账号。</summary>
        private static SteamAccount PickWeighted(List<SteamAccount> weighted)
        {
            SteamAccount chosen = weighted[0];
            lock (BalanceLock)
            {
                double total = 0, best = double.MinValue;
                foreach (var a in weighted)
                {
                    BalanceCurrent.TryGetValue(a.Id, out double cw);
                    cw += a.Weight;
                    BalanceCurrent[a.Id] = cw;
                    total += a.Weight;
                }
                foreach (var a in weighted)
                {
                    double cw = BalanceCurrent[a.Id];
                    if (cw > best) { best = cw; chosen = a; }
                }
                BalanceCurrent[chosen.Id] = best - total;
            }
            return chosen;
        }

        /// <summary>
        /// 选出本次查房使用的账号顺序：
        /// 主备模式 = 主账号优先，其后备账号依次兜底；
        /// 负载均衡 = 平滑加权轮询选出首选，其余账号作兜底；
        /// 优先级模式 = 数字越小优先级越高，只从最高优先级那组里按权重负载均衡，其余按优先级顺序兜底。
        /// </summary>
        private static List<SteamAccount> PickAccounts()
        {
            var snap = AccountStore.Snapshot();
            var enabled = new List<SteamAccount>();
            foreach (var a in snap.Accounts)
                if (a.Enabled) enabled.Add(a);
            if (enabled.Count == 0) return enabled;

            if (snap.Mode == "balance")
            {
                var weighted = new List<SteamAccount>();
                foreach (var a in enabled)
                    if (a.Weight > 0) weighted.Add(a);
                if (weighted.Count == 0) return enabled;

                var chosen = PickWeighted(weighted);
                var ordered = new List<SteamAccount> { chosen };
                foreach (var a in weighted)
                    if (a.Id != chosen.Id) ordered.Add(a);
                return ordered;
            }

            if (snap.Mode == "priority")
            {
                int minPrio = int.MaxValue;
                foreach (var a in enabled)
                    if (a.Priority < minPrio) minPrio = a.Priority;

                var top = new List<SteamAccount>();
                var rest = new List<SteamAccount>();
                foreach (var a in enabled)
                {
                    if (a.Priority == minPrio) top.Add(a);
                    else rest.Add(a);
                }
                rest.Sort((x, y) => x.Priority.CompareTo(y.Priority));

                var weightedTop = new List<SteamAccount>();
                foreach (var a in top)
                    if (a.Weight > 0) weightedTop.Add(a);
                if (weightedTop.Count == 0) weightedTop = top;

                var chosen = PickWeighted(weightedTop);
                var ordered = new List<SteamAccount> { chosen };
                foreach (var a in weightedTop)
                    if (a.Id != chosen.Id) ordered.Add(a);
                foreach (var a in top)
                    if (a.Weight <= 0) ordered.Add(a);
                ordered.AddRange(rest);
                return ordered;
            }

            var failover = new List<SteamAccount>();
            SteamAccount? primary = null;
            foreach (var a in enabled)
                if (a.Primary) { primary = a; break; }
            if (primary != null) failover.Add(primary);
            foreach (var a in enabled)
                if (primary == null || a.Id != primary.Id) failover.Add(a);
            return failover;
        }

        /// <summary>查询日志：每次查询结果打印一行，便于排查（docker logs / app.log 可见）。</summary>
        private static RoomCheckResult LogCheck(RoomCheckResult r)
        {
            try
            {
                string detail = (r.Detail ?? "").Replace("\r", " ").Replace("\n", " ");
                if (detail.Length > 200) detail = detail.Substring(0, 200);
                Console.WriteLine($"[check] {DateTime.Now:HH:mm:ss} code={r.Code} region={r.Region} acct={r.AccountName} exit={r.ExitCode} overload={r.Overloaded} players={r.PlayerCount} max={r.MaxPlayers} total={r.TotalMs}ms detail={detail}");
            }
            catch { }
            return r;
        }

        /// <summary>查一个 8 位房间码。所有查询进入 FIFO 串行队列；排队超过阈值（默认 30s）返回 Overloaded。</summary>
        public static async Task<RoomCheckResult> CheckAsync(string code, bool priority = false, bool ignoreDeadCache = false)
        {
            string c = (code ?? "").Trim().ToUpperInvariant();
            if (c.Length != 8)
                return LogCheck(new RoomCheckResult { Code = c, ExitCode = 2, Detail = "房间码应为 8 位" });

            string region = Program.RegionForCode(c);

            // 命中失效码负缓存：直接返回，不排队/不占并发槽/不发起 Photon 查询（ignoreDeadCache=true 用于后台复检复活）
            if (!ignoreDeadCache && IsDeadCached(c))
            {
                return LogCheck(new RoomCheckResult
                {
                    Code = c,
                    Region = region,
                    ExitCode = 1,
                    Detail = "房间不存在（已失效，跳过重复查询）"
                });
            }

            int slot = await AcquireQueueAsync(TimeSpan.FromSeconds(RoomSettings.QueueWaitSeconds), priority);
            if (slot < 0)
            {
                return LogCheck(new RoomCheckResult
                {
                    Code = c,
                    Region = region,
                    ExitCode = 3,
                    Overloaded = true,
                    Detail = "当前服务拥堵,请稍后重试"
                });
            }

            try
            {
                var swTotal = Stopwatch.StartNew();
                var candidates = PickAccounts();
                if (candidates.Count == 0)
                {
                    return LogCheck(new RoomCheckResult
                    {
                        Code = c,
                        Region = region,
                        ExitCode = 4,
                        Detail = "没有可用的 Steam 账号（请在管理页面添加账号并登录）",
                        TotalMs = swTotal.ElapsedMilliseconds
                    });
                }

                string lastError = "";
                bool anyConnected = false;
                foreach (var acct in candidates)
                {
                    try
                    {
                        var session = await GetAccountSessionAsync(acct);
                        anyConnected = true;
                        var swTicket = Stopwatch.StartNew();
                        await session.GetTicketHexAsync(3527290);
                        long ticketMs = swTicket.ElapsedMilliseconds;

                        var swPhoton = Stopwatch.StartNew();
                        var outcome = await PhotonPool.CheckAsync(acct.Id, region, slot, c,
                            () => session.GetTicketHexAsync(3527290), session.SteamId!.ToString());
                        long photonMs = swPhoton.ElapsedMilliseconds;

                        // 首次“房间不存在/已关闭”时复检一次（主机刚建房/重建/掉线重连的瞬时误判），两次都失败才记死码
                        if (outcome.ExitCode == 1)
                        {
                            Console.WriteLine($"[check] {DateTime.Now:HH:mm:ss} code={c} region={region} acct={acct.Name} slot={slot} first exit=1: {outcome.Detail} → 200ms 后复检");
                            try { await Task.Delay(200); } catch { }
                            outcome = await PhotonPool.CheckAsync(acct.Id, region, slot, c,
                                () => session.GetTicketHexAsync(3527290), session.SteamId!.ToString());
                            photonMs = swPhoton.ElapsedMilliseconds;
                            Console.WriteLine($"[check] {DateTime.Now:HH:mm:ss} code={c} region={region} acct={acct.Name} slot={slot} recheck exit={outcome.ExitCode}: {outcome.Detail}");
                        }

                        if (outcome.ExitCode == 3)
                        {
                            // 连接/认证类错误：丢弃该账号的连接，尝试下一个账号（主备切换 / 回退）
                            Console.WriteLine($"[check] {DateTime.Now:HH:mm:ss} code={c} region={region} acct={acct.Name} slot={slot} attempt failed(exit=3): {outcome.Detail}");
                            lastError = outcome.Detail;
                            await DropAccountSessionAsync(acct.Id);
                            continue;
                        }

                        var rsInfo = outcome.HasRunSettings ? PeakGameData.ParseRunSettings(outcome.RunSettingsRaw) : null;
                        bool inAirport = outcome.HasScene && string.Equals(outcome.SceneName, "Airport", StringComparison.OrdinalIgnoreCase);
                        var rot = outcome.HasScene && !inAirport ? MapRotationTable.Lookup(outcome.SceneName) : null;
                        var result = new RoomCheckResult
                        {
                            Code = c,
                            Region = region,
                            ExitCode = outcome.ExitCode,
                            Detail = outcome.Detail,
                            PlayerCount = outcome.PlayerCount,
                            Full = outcome.Full,
                            MaxPlayers = outcome.MaxPlayers,
                            TicketMs = ticketMs,
                            PhotonMs = photonMs,
                            TotalMs = swTotal.ElapsedMilliseconds,
                            AccountId = acct.Id,
                            AccountName = acct.Name,
                            // 机场（大厅）场景：难度/自定义难度/地图段都不输出
                            HasAscent = outcome.HasAscent && !inAirport,
                            Ascent = outcome.Ascent,
                            HasRunSettings = !inAirport && rsInfo != null && rsInfo.Ok,
                            RunSettingsCustom = !inAirport && rsInfo != null && rsInfo.Ok && rsInfo.IsCustom,
                            HasMap = outcome.HasMap && !inAirport,
                            MapSegment = outcome.MapSegment,
                            HasScene = outcome.HasScene,
                            SceneName = outcome.SceneName,
                            HasRotation = rot != null,
                            RotationIndex = rot != null ? MapRotationTable.IndexOfScene(outcome.SceneName) : -1,
                            Biomes = rot?.Biomes.Select(MapRotationTable.BiomeName).ToArray() ?? Array.Empty<string>(),
                            BiomeVariants = rot?.Variants ?? Array.Empty<string>(),
                            HostName = outcome.HostName,
                            HostSteamId = outcome.HostSteamId,
                            PlayerNames = outcome.PlayerNames
                        };
                        if (rot != null)
                        {
                            result.Detail += "；轮替群系=" + string.Join("/", result.Biomes.Select(Translations.Translate));
                            if (result.HasMap && result.MapSegment >= 0 && result.MapSegment < rot.Biomes.Length)
                            {
                                string oldMap = PeakGameData.SegmentName(outcome.MapSegment);
                                string biomeRaw = MapRotationTable.BiomeName(rot.Biomes[result.MapSegment]);
                                if (!string.IsNullOrEmpty(oldMap) && !string.IsNullOrEmpty(biomeRaw))
                                    result.Detail = result.Detail.Replace("；地图=" + oldMap, "；地图=" + biomeRaw);
                            }
                        }

                        if (result.ExitCode == 1) MarkDead(c);        // 不存在 / 已关闭 → 负缓存
                        else if (result.ExitCode == 0) ClearDeadCode(c); // 存活 → 撤销负缓存

                        return LogCheck(result);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[check] {DateTime.Now:HH:mm:ss} code={c} region={region} acct={acct.Name} slot={slot} exception: {ex.Message}");
                        lastError = ex.Message;
                        try { await DropAccountSessionAsync(acct.Id); } catch { }
                    }
                }

                return LogCheck(new RoomCheckResult
                {
                    Code = c,
                    Region = region,
                    ExitCode = 4,
                    Detail = (anyConnected ? "所有账号查询失败: " : "没有已登录的 Steam 账号: ") + lastError,
                    TotalMs = swTotal.ElapsedMilliseconds
                });
            }
            finally { ReleaseQueue(slot); }
        }
    }
}
