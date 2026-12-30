using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;

namespace PeakRoomStatus
{
    /// <summary>
    /// 官方 PEAK 游戏 DLL（PhotonRealtime / Photon3Unity3D / UnityEngine / UnityEngine.CoreModule）的运行时管理：
    ///   - 不随程序/仓库分发；首次启动或检测到官方 depot 新 manifest 时，用当前 Steam 账号的 refresh token 自动下载
    ///   - 下载通过 DepotDownloader（filelist 只取 4 个 DLL）完成，保存到数据目录 libs/（或 ROOMCHECK_LIBS_DIR）
    ///   - 用 AssemblyLoadContext.Resolving 从 libs/ 加载这 4 个程序集
    ///   - 本地记录已下载的 depot manifestId，启动时用 SteamKit2 PICS 查询官方最新 manifest，落后则自动更新
    /// </summary>
    internal static class GameLibs
    {
        public static readonly string[] DllNames =
        {
            "PhotonRealtime.dll",
            "Photon3Unity3D.dll",
            "UnityEngine.dll",
            "UnityEngine.CoreModule.dll"
        };
        private static readonly string[] DepotPaths =
        {
            "PEAK_Data/Managed/PhotonRealtime.dll",
            "PEAK_Data/Managed/Photon3Unity3D.dll",
            "PEAK_Data/Managed/UnityEngine.dll",
            "PEAK_Data/Managed/UnityEngine.CoreModule.dll"
        };
        private const string DepotDownloaderVersion = "3.4.0";
        private const uint PeakAppId = 3527290;
        private const uint PeakWindowsDepotId = 3527291;
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static bool _registered;
        public static volatile bool Ready;
        public static volatile string Status = "未检查";
        public static volatile string Error = "";
        public static volatile string ManifestId = "";

        public static string DataDir
        {
            get
            {
                try
                {
                    string sf = (Environment.GetEnvironmentVariable("STEAM_SESSION_FILE") ?? "").Trim();
                    if (sf.Length == 0) sf = "steam.session.json";
                    string? dir = Path.GetDirectoryName(Path.GetFullPath(sf));
                    return string.IsNullOrEmpty(dir) ? Directory.GetCurrentDirectory() : dir;
                }
                catch { return Directory.GetCurrentDirectory(); }
            }
        }

        public static string LibsDir
        {
            get
            {
                string d = (Environment.GetEnvironmentVariable("ROOMCHECK_LIBS_DIR") ?? "").Trim();
                return d.Length > 0 ? d : Path.Combine(DataDir, "libs");
            }
        }

        private static string MetaFile => Path.Combine(LibsDir, "game_libs.json");

        public static void RegisterResolver()
        {
            if (_registered) return;
            _registered = true;
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                try
                {
                    string? simple = name.Name;
                    if (string.IsNullOrEmpty(simple)) return null;
                    foreach (var f in DllNames)
                    {
                        if (!string.Equals(Path.GetFileNameWithoutExtension(f), simple, StringComparison.OrdinalIgnoreCase)) continue;
                        string p = Path.Combine(LibsDir, f);
                        if (File.Exists(p)) return ctx.LoadFromAssemblyPath(p);
                    }
                }
                catch { }
                return null;
            };
        }

        public static bool FilesPresent()
        {
            try
            {
                foreach (var f in DllNames)
                {
                    var fi = new FileInfo(Path.Combine(LibsDir, f));
                    if (!fi.Exists || fi.Length < 1024) return false;
                }
                return true;
            }
            catch { return false; }
        }

        public static void RefreshStateFromDisk()
        {
            if (FilesPresent())
            {
                Ready = true;
                ManifestId = ReadMetaManifest();
                Status = "已就绪" + (ManifestId.Length > 0 ? "（manifest " + ManifestId + "）" : "");
            }
            else
            {
                Ready = false;
                Status = "缺少游戏 DLL";
            }
        }

        private static string ReadMetaManifest()
        {
            try
            {
                if (!File.Exists(MetaFile)) return "";
                using var doc = JsonDocument.Parse(File.ReadAllText(MetaFile));
                return doc.RootElement.TryGetProperty("manifestId", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
            }
            catch { return ""; }
        }

        private static void WriteMeta(string manifestId)
        {
            try
            {
                Directory.CreateDirectory(LibsDir);
                var d = new Dictionary<string, object?>
                {
                    ["appId"] = PeakAppId,
                    ["depotId"] = PeakWindowsDepotId,
                    ["manifestId"] = manifestId,
                    ["downloadedAt"] = DateTime.UtcNow.ToString("O")
                };
                File.WriteAllText(MetaFile, JsonSerializer.Serialize(d, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { Console.WriteLine("[libs] 写元数据失败: " + ex.Message); }
        }

        private static (string account, string token) FindSession(string? accountHint = null, string? tokenHint = null)
        {
            try
            {
                string a = (accountHint ?? "").Trim();
                string t = (tokenHint ?? "").Trim();
                if (t.Length == 0)
                    t = (Environment.GetEnvironmentVariable("STEAM_REFRESH_TOKEN") ?? Environment.GetEnvironmentVariable("STEAM_ACCESS_TOKEN") ?? "").Trim();
                if (a.Length == 0) a = (Environment.GetEnvironmentVariable("STEAM_USERNAME") ?? "").Trim();
                if (a.Length > 0 && t.Length > 0) return (a, t);

                var files = new List<string>();
                string sf = (Environment.GetEnvironmentVariable("STEAM_SESSION_FILE") ?? "").Trim();
                if (sf.Length == 0) sf = Path.Combine(DataDir, "steam.session.json");
                if (File.Exists(sf)) files.Add(sf);
                try
                {
                    var ad = Path.Combine(DataDir, "accounts");
                    if (Directory.Exists(ad)) files.AddRange(Directory.GetFiles(ad, "*.json"));
                }
                catch { }
                foreach (var p in files)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(p));
                        var r = doc.RootElement;
                        string ra = r.TryGetProperty("Account", out var ae) && ae.ValueKind == JsonValueKind.String ? ae.GetString() ?? "" : "";
                        string rt = r.TryGetProperty("RefreshToken", out var te) && te.ValueKind == JsonValueKind.String ? te.GetString() ?? "" : "";
                        if (ra.Length == 0 || rt.Length == 0) continue;
                        if (a.Length == 0 || string.Equals(a, ra, StringComparison.OrdinalIgnoreCase))
                            return (a.Length > 0 ? a : ra, rt);
                    }
                    catch { }
                }
                if (a.Length > 0 && t.Length > 0) return (a, t);
            }
            catch { }
            return ("", "");
        }

        /// <summary>确保官方 DLL 存在且为最新；有 Steam 会话时用 PICS 查最新 manifest，落后/缺失则自动下载。</summary>
        public static async Task<bool> EnsureUpToDateAsync(string? accountHint = null, string? tokenHint = null)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool files = FilesPresent();
                string stored = ReadMetaManifest();
                var (acct, tok) = FindSession(accountHint, tokenHint);
                string latest = "";
                string checkErr = "";
                if (acct.Length > 0 && tok.Length > 0)
                {
                    try { latest = await GetLatestManifestIdAsync(acct, tok).ConfigureAwait(false) ?? ""; }
                    catch (Exception ex)
                    {
                        checkErr = ex.Message;
                        Console.WriteLine("[libs] 检查官方版本失败: " + ex.Message);
                    }
                }

                bool needDownload = !files;
                if (files && latest.Length > 0 && !string.Equals(latest, stored, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[libs] 检测到游戏 DLL 版本落后：本地 {(stored.Length > 0 ? stored : "未知")} → 最新 {latest}，自动下载更新");
                    needDownload = true;
                }
                else if (files && latest.Length > 0 && string.Equals(latest, stored, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"[libs] 官方 DLL 已是最新（manifest {latest}）");
                }

                if (needDownload)
                {
                    if (acct.Length == 0 || tok.Length == 0)
                    {
                        if (files)
                        {
                            Ready = true; ManifestId = stored; Error = "";
                            Status = "使用缓存 DLL（无 Steam 会话，无法检查更新）";
                            Console.WriteLine("[libs] 无 Steam 会话，使用本地缓存 DLL");
                            return true;
                        }
                        Error = "缺少游戏运行库 DLL，且没有可用的 Steam 登录会话（请先登录 Steam 或在环境变量提供 STEAM_REFRESH_TOKEN）";
                        Status = "缺少游戏 DLL";
                        Console.WriteLine("[libs] " + Error);
                        return false;
                    }
                    Status = "正在下载官方 DLL…";
                    try
                    {
                        await DownloadLibsAsync(acct, tok, latest).ConfigureAwait(false);
                        ManifestId = latest.Length > 0 ? latest : ReadMetaManifest();
                        Ready = FilesPresent();
                        Status = Ready ? "已下载并加载官方 DLL" : "下载后校验失败";
                        Error = "";
                        Console.WriteLine($"[libs] DLL 已就绪（manifest {(ManifestId.Length > 0 ? ManifestId : "未知")}），位置 {LibsDir}");
                        return Ready;
                    }
                    catch (Exception ex)
                    {
                        Error = ex.Message;
                        Console.WriteLine("[libs] 下载/更新失败: " + ex.Message);
                        if (files)
                        {
                            Ready = true; Status = "使用旧缓存 DLL（更新失败）"; ManifestId = stored;
                            return true;
                        }
                        Ready = false; Status = "缺少游戏 DLL";
                        return false;
                    }
                }

                Ready = files;
                if (files)
                {
                    ManifestId = stored;
                    Status = "已就绪" + (stored.Length > 0 ? "（manifest " + stored + "）" : "");
                    Error = "";
                }
                else
                {
                    Status = "缺少游戏 DLL";
                    if (checkErr.Length > 0) Error = checkErr;
                }
                return Ready;
            }
            finally { Gate.Release(); }
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout, string what)
        {
            var done = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
            if (done != task) throw new TimeoutException(what + " 超时");
            return await task.ConfigureAwait(false);
        }

        private static async Task<string?> GetLatestManifestIdAsync(string account, string token)
        {
            var client = new SteamClient(SteamAuthSession.BuildConfiguration());
            var manager = new CallbackManager(client);
            var user = client.GetHandler<SteamUser>()!;
            var apps = client.GetHandler<SteamApps>()!;
            var connected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loggedOn = new TaskCompletionSource<EResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
            manager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
            {
                connected.TrySetResult(false);
                loggedOn.TrySetException(new Exception("连接已断开"));
            });
            manager.Subscribe<SteamUser.LoggedOnCallback>(cb => loggedOn.TrySetResult(cb.Result));
            using var cts = new CancellationTokenSource();
            var pump = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    try { manager.RunCallbacks(); } catch { }
                    await Task.Delay(50).ConfigureAwait(false);
                }
            });
            try
            {
                client.Connect();
                bool ok = await WithTimeout(connected.Task, TimeSpan.FromSeconds(20), "连接 Steam CM").ConfigureAwait(false);
                if (!ok) throw new Exception("连接 Steam CM 失败");
                user.LogOn(new SteamUser.LogOnDetails
                {
                    Username = account,
                    AccessToken = token,
                    ShouldRememberPassword = true,
                    MachineName = SteamAuthSession.NewDeviceName() + " (PeakRoomStatus)"
                });
                EResult res = await WithTimeout(loggedOn.Task, TimeSpan.FromSeconds(25), "Steam 登录").ConfigureAwait(false);
                if (res != EResult.OK) throw new Exception("Steam 登录失败: " + res);

                var pics = await apps.PICSGetProductInfo(new[] { new SteamApps.PICSRequest(PeakAppId) }, Array.Empty<SteamApps.PICSRequest>(), false);
                foreach (var r in pics.Results)
                {
                    foreach (var kv in r.Apps)
                    {
                        var depots = kv.Value.KeyValues["depots"];
                        if (depots?.Children == null) continue;
                        foreach (var child in depots.Children)
                        {
                            if (child.Name != PeakWindowsDepotId.ToString()) continue;
                            var gid = child["manifests"]?["public"]?["gid"]?.Value;
                            if (!string.IsNullOrEmpty(gid)) return gid;
                        }
                    }
                }
                return null;
            }
            finally
            {
                try { client.Disconnect(); } catch { }
                cts.Cancel();
                try { await Task.WhenAny(pump, Task.Delay(500)).ConfigureAwait(false); } catch { }
            }
        }

        private static HttpClient BuildHttpClient()
        {
            var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) };
            string proxy = (Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("HTTP_PROXY") ?? "").Trim();
            if (proxy.Length > 0)
            {
                try { handler.Proxy = new WebProxy(proxy); handler.UseProxy = true; } catch { }
            }
            var h = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            h.DefaultRequestHeaders.UserAgent.ParseAdd("PeakRoomStatus");
            return h;
        }

        private static void TryChmod(string path)
        {
            if (OperatingSystem.IsWindows()) return;
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
        }

        private static async Task<string> EnsureDownloaderAsync()
        {
            string env = (Environment.GetEnvironmentVariable("DEPOTDOWNLOADER") ?? "").Trim();
            if (env.Length > 0 && File.Exists(env)) { TryChmod(env); return env; }
            string toolsDir = Path.Combine(DataDir, "tools");
            string binName = OperatingSystem.IsWindows() ? "DepotDownloader.exe" : "DepotDownloader";
            if (Directory.Exists(toolsDir))
            {
                var found = Directory.GetFiles(toolsDir, binName, SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) { TryChmod(found); return found; }
            }

            string rid;
            if (OperatingSystem.IsWindows())
                rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "windows-arm64" : "windows-x64";
            else if (OperatingSystem.IsMacOS())
                rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "macos-arm64" : "macos-x64";
            else
                rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";

            string url = $"https://github.com/SteamRE/DepotDownloader/releases/download/DepotDownloader_{DepotDownloaderVersion}/DepotDownloader-{rid}.zip";
            string cache = Path.Combine(toolsDir, "DepotDownloader-" + DepotDownloaderVersion);
            Directory.CreateDirectory(cache);
            string zip = Path.Combine(cache, "DepotDownloader.zip");
            Console.WriteLine("[libs] 下载 DepotDownloader: " + url);
            using var http = BuildHttpClient();
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                using var fs = File.Create(zip);
                await resp.Content.CopyToAsync(fs).ConfigureAwait(false);
            }
            ZipFile.ExtractToDirectory(zip, cache, overwriteFiles: true);
            try { File.Delete(zip); } catch { }
            string bin = Path.Combine(cache, binName);
            if (!File.Exists(bin))
            {
                var f = Directory.GetFiles(cache, binName, SearchOption.AllDirectories).FirstOrDefault();
                if (f == null) throw new Exception("DepotDownloader 解压后未找到可执行文件");
                bin = f;
            }
            TryChmod(bin);
            return bin;
        }

        private static string FindAssemFilesDir()
        {
            var roots = new List<string>();
            if (OperatingSystem.IsWindows())
            {
                roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IsolatedStorage"));
            }
            else
            {
                string xdg = (Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? "").Trim();
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (xdg.Length == 0) xdg = Path.Combine(home, ".local", "share");
                roots.Add(Path.Combine(xdg, "IsolatedStorage"));
            }
            foreach (var root in roots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    var dirs = Directory.GetDirectories(root, "AssemFiles", SearchOption.AllDirectories);
                    if (dirs.Length > 0) return dirs[0];
                }
                catch { }
            }
            return "";
        }

        private static byte[] ProtoBytes(byte tag, byte[] data)
        {
            using var ms = new MemoryStream();
            ms.WriteByte(tag);
            uint n = (uint)data.Length;
            while (n >= 0x80) { ms.WriteByte((byte)(n | 0x80)); n >>= 7; }
            ms.WriteByte((byte)n);
            ms.Write(data, 0, data.Length);
            return ms.ToArray();
        }

        private static byte[] ProtoString(byte tag, string value) => ProtoBytes(tag, Encoding.UTF8.GetBytes(value));

        private static byte[] ConcatBytes(byte[] a, byte[] b)
        {
            var r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        private static async Task SeedDepotDownloaderTokenAsync(string downloader, string account, string token)
        {
            string filesDir = FindAssemFilesDir();
            if (filesDir.Length == 0)
            {
                // 先跑一次 -V 让 .NET IsolatedStorage 目录结构生成
                try
                {
                    var psi = new ProcessStartInfo { FileName = downloader, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                    psi.ArgumentList.Add("-V");
                    using var p = Process.Start(psi);
                    if (p != null)
                    {
                        p.OutputDataReceived += (_, __) => { };
                        p.ErrorDataReceived += (_, __) => { };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        using var tcs = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        try { await p.WaitForExitAsync(tcs.Token).ConfigureAwait(false); }
                        catch { try { p.Kill(true); } catch { } }
                    }
                }
                catch { }
                filesDir = FindAssemFilesDir();
            }
            if (filesDir.Length == 0) throw new Exception("找不到 DepotDownloader 的 IsolatedStorage 目录");

            // AccountSettingsStore protobuf：field 4 map<string,string> LoginTokens { account: refreshToken }
            byte[] entry = ConcatBytes(ProtoString(0x0a, account), ProtoString(0x12, token));
            byte[] msg = ProtoBytes(0x22, entry);
            string cfg = Path.Combine(filesDir, "account.config");
            using (var fs = File.Create(cfg))
            using (var ds = new DeflateStream(fs, CompressionLevel.Optimal))
                ds.Write(msg, 0, msg.Length);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(filesDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                try { File.SetUnixFileMode(cfg, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
        }

        private static async Task DownloadLibsAsync(string account, string token, string manifestId)
        {
            string dd = await EnsureDownloaderAsync().ConfigureAwait(false);
            string filesList = Path.Combine(Path.GetTempPath(), "prs-libs-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");
            string outDir = Path.Combine(Path.GetTempPath(), "prs-libs-dl-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(outDir);
            try
            {
                File.WriteAllLines(filesList, DepotPaths);
                await SeedDepotDownloaderTokenAsync(dd, account, token).ConfigureAwait(false);
                var psi = new ProcessStartInfo
                {
                    FileName = dd,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-app"); psi.ArgumentList.Add(PeakAppId.ToString());
                psi.ArgumentList.Add("-depot"); psi.ArgumentList.Add(PeakWindowsDepotId.ToString());
                psi.ArgumentList.Add("-os"); psi.ArgumentList.Add("windows");
                psi.ArgumentList.Add("-osarch"); psi.ArgumentList.Add("64");
                psi.ArgumentList.Add("-username"); psi.ArgumentList.Add(account);
                psi.ArgumentList.Add("-remember-password");
                psi.ArgumentList.Add("-filelist"); psi.ArgumentList.Add(filesList);
                psi.ArgumentList.Add("-dir"); psi.ArgumentList.Add(outDir);
                if (manifestId.Length > 0) { psi.ArgumentList.Add("-manifest"); psi.ArgumentList.Add(manifestId); }

                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.WriteLine("[libs/dd] " + e.Data); };
                proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.WriteLine("[libs/dd!] " + e.Data); };
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { try { proc.Kill(true); } catch { } throw new Exception("DepotDownloader 超时"); }
                if (proc.ExitCode != 0) throw new Exception("DepotDownloader 退出码 " + proc.ExitCode);

                Directory.CreateDirectory(LibsDir);
                foreach (var rel in DepotPaths)
                {
                    string src = Path.Combine(outDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(src)) throw new Exception("下载结果缺少文件: " + rel);
                    string dst = Path.Combine(LibsDir, Path.GetFileName(rel));
                    File.Copy(src, dst, overwrite: true);
                }
                WriteMeta(manifestId);
            }
            finally
            {
                try { File.Delete(filesList); } catch { }
                try { Directory.Delete(outDir, true); } catch { }
            }
        }
    }
}
