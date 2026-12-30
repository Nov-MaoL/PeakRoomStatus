using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

namespace PeakRoomStatus
{
    /// <summary>Windows 桌面版入口：后台跑同一个 Web 服务，前台用 WebView2 窗口打开面板。</summary>
    internal static class WindowsEntry
    {
        [STAThread]
        private static void Main(string[] args)
        {
            GameLibs.RegisterResolver();
            string dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PeakRoomStatus");
            try { Directory.CreateDirectory(dataDir); } catch { }

            // Windows 版默认数据目录 %APPDATA%\PeakRoomStatus
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STEAM_SESSION_FILE")))
                Environment.SetEnvironmentVariable("STEAM_SESSION_FILE", Path.Combine(dataDir, "steam.session.json"));

            int port = 18080;
            string envPort = (Environment.GetEnvironmentVariable("ROOMCHECK_PORT") ?? "").Trim();
            if (int.TryParse(envPort, out int parsed) && parsed > 0 && parsed < 65536) port = parsed;
            else Environment.SetEnvironmentVariable("ROOMCHECK_PORT", port.ToString());

            try
            {
                string logDir = Path.Combine(dataDir, "logs");
                Directory.CreateDirectory(logDir);
                var fs = new FileStream(Path.Combine(logDir, "app.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var writer = new StreamWriter(fs) { AutoFlush = true };
                Console.SetOut(writer);
                Console.SetError(writer);
            }
            catch { }

            string url = "http://localhost:" + port + "/";
            _ = Task.Run(() => WebServer.RunAsync(Array.Empty<string>()));

            bool up = WaitForPort(port, TimeSpan.FromSeconds(20));
            if (!up)
            {
                MessageBox.Show(
                    "Web 服务启动失败（端口 " + port + " 可能被占用，或缺少 localhost 的 URL 授权）。\n日志：" + Path.Combine(dataDir, "logs", "app.log"),
                    "PeakRoomStatus", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool webview = true;
            try { _ = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { webview = false; }

            if (!webview)
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
                Application.Run(new FallbackForm(url));
                return;
            }

            Application.Run(new MainForm(url));
        }

        private static bool WaitForPort(int port, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                try
                {
                    using var c = new TcpClient();
                    var t = c.ConnectAsync("127.0.0.1", port);
                    if (t.Wait(1000) && c.Connected) return true;
                }
                catch { }
                Task.Delay(200).Wait();
            }
            return false;
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly WebView2 _web = new();

        public MainForm(string url)
        {
            Text = "PeakRoomStatus";
            Width = 1240;
            Height = 880;
            MinimumSize = new Size(920, 640);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            _web.Dock = DockStyle.Fill;
            Controls.Add(_web);

            Load += async (s, e) =>
            {
                try
                {
                    await _web.EnsureCoreWebView2Async(null);
                    _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
                    _web.Source = new Uri(url);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("WebView2 初始化失败：" + ex.Message + "\n可用浏览器打开：" + url, "PeakRoomStatus");
                }
            };
        }
    }

    internal sealed class FallbackForm : Form
    {
        public FallbackForm(string url)
        {
            Text = "PeakRoomStatus（浏览器模式）";
            Width = 560;
            Height = 220;
            StartPosition = FormStartPosition.CenterScreen;

            var label = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Text = "未检测到 Microsoft Edge WebView2 运行时，已用默认浏览器打开面板：\n" + url
            };
            var btn = new Button { Text = "打开面板", Dock = DockStyle.Bottom, Height = 44 };
            btn.Click += (s, e) =>
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            };
            Controls.Add(label);
            Controls.Add(btn);
        }
    }
}
