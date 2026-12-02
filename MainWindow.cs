using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WinForms = System.Windows.Forms;

namespace LudengMarker
{
    internal static class Program
    {
        /// <summary>exe 所在目录。</summary>
        public static string AppDir;

        /// <summary>绿色版数据目录：优先 exe 同级 data\，不可写时才回退到本地应用数据。</summary>
        public static string DataDir;

        public static bool Portable;

        public static string StatePath;
        public static string WindowPath;

        [STAThread]
        private static void Main(string[] args)
        {
            AppDir = AppDomain.CurrentDomain.BaseDirectory;
            PickDataDir();

            StatePath = Path.Combine(DataDir, "state.json");
            WindowPath = Path.Combine(DataDir, "window.json");

            Platforms.Logger = Log;

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            app.DispatcherUnhandledException += (s, e) =>
            {
                Log("UI 未处理异常: " + e.Exception);
                e.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Log("致命异常: " + e.ExceptionObject);
            };
            app.Run(new MainWindow());
        }

        private static void PickDataDir()
        {
            // 绿色版判定：能不能在 exe 旁边建目录并写文件。
            // 放在 U 盘、桌面、任意普通文件夹都能过；只有放进 Program Files 之类
            // 需要管理员权限的位置才会失败，那时才退回 %LOCALAPPDATA%。
            var probe = Path.Combine(AppDir, "data");
            try
            {
                Directory.CreateDirectory(probe);
                var t = Path.Combine(probe, ".wtest");
                File.WriteAllText(t, "1");
                File.Delete(t);
                DataDir = probe;
                Portable = true;
                return;
            }
            catch { }

            try
            {
                var fb = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LudengMarker");
                Directory.CreateDirectory(fb);
                DataDir = fb;
                Portable = false;
            }
            catch
            {
                // 实在没地方写，就先跑起来，落盘功能降级
                DataDir = AppDir;
                Portable = false;
            }
        }

        public static void Log(string msg)
        {
            try
            {
                File.AppendAllText(Path.Combine(DataDir, "ludeng-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + "\r\n", Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class MainWindow : Window
    {
        private readonly WebView2 _web;

        private DispatcherTimer _autosaveTimer;

        [DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr hwnd, bool bInvert);

        // 注册全局热键。用 RegisterHotKey 而不是轮询，是为了"独占"：
        // 轮询模式的致命缺陷是它根本不知道该组合键已被别的程序占用，会跟对方一起响应。
        // 曾经用 Ctrl+Alt+L，正好撞上 QQ 的锁定快捷键，结果一按就锁 QQ。
        // RegisterHotKey 则要么注册成功（只有我响应），要么明确失败（我能告诉用户换一个）。
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private const int HOTKEY_ID = 0xB001;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_NOREPEAT = 0x4000;

        private const int VK_L = 0x4C;
        private const int VK_J = 0x4A;
        private const int VK_K = 0x4B;
        private const int VK_OEM_3 = 0xC0;   // 反引号 `
        private const int VK_F9 = 0x78;

        /// <summary>当前实际生效的热键描述；空表示全部注册失败。</summary>
        private string _hotkeyLabel = "";
        private HwndSource _hwndSource;

        private bool _webReady;

        public MainWindow()
        {
            Title = "路灯打点器";
            Width = 880;
            Height = 940;
            MinWidth = 520;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = System.Windows.Media.Brushes.White;

            RestoreWindowBounds();

            _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(247, 247, 245) };
            Content = _web;

            Loaded += async (s, e) => await InitWebAsync();
            Closing += (s, e) => { try { SaveWindowBounds(); CaptureToStateFile(); } catch { } };
        }

        /* ---------------- 窗口尺寸记忆 ---------------- */

        private void RestoreWindowBounds()
        {
            try
            {
                if (!File.Exists(Program.WindowPath)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(Program.WindowPath, Encoding.UTF8));
                var r = doc.RootElement;
                if (r.TryGetProperty("w", out var w) && w.GetDouble() >= MinWidth) Width = w.GetDouble();
                if (r.TryGetProperty("h", out var h) && h.GetDouble() >= MinHeight) Height = h.GetDouble();
                if (r.TryGetProperty("max", out var m) && m.ValueKind == JsonValueKind.True)
                    WindowState = WindowState.Maximized;
            }
            catch { }
        }

        private void SaveWindowBounds()
        {
            try
            {
                var rect = WindowState == WindowState.Normal
                    ? new Rect(Left, Top, Width, Height)
                    : RestoreBounds;
                var json = JsonSerializer.Serialize(new
                {
                    w = Math.Round(rect.Width),
                    h = Math.Round(rect.Height),
                    max = WindowState == WindowState.Maximized
                });
                File.WriteAllText(Program.WindowPath, json, new UTF8Encoding(false));
            }
            catch { }
        }

        /* ---------------- 初始化 ---------------- */

        private async Task InitWebAsync()
        {
            try
            {
                var dbg = Environment.GetEnvironmentVariable("LUDENG_DEBUG");
                CoreWebView2EnvironmentOptions opts = null;
                if (dbg == "1")
                {
                    // 诊断用：LUDENG_DEBUG=1 启动后可用 CDP 连 127.0.0.1:9222 看真实 DOM
                    opts = new CoreWebView2EnvironmentOptions("--remote-debugging-port=9222");
                }

                var userData = Path.Combine(Program.DataDir, "webview");
                CoreWebView2Environment env;
                try
                {
                    env = await CoreWebView2Environment.CreateAsync(null, userData, opts);
                }
                catch
                {
                    // 数据目录不可写时，退回系统临时目录，至少让程序能起来
                    env = await CoreWebView2Environment.CreateAsync(null,
                        Path.Combine(Path.GetTempPath(), "LudengMarker-webview"), opts);
                }

                await _web.EnsureCoreWebView2Async(env);

                var core = _web.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.IsSwipeNavigationEnabled = false;
                core.Settings.IsZoomControlEnabled = true;
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;

                core.WebMessageReceived += OnWebMessage;
                core.NewWindowRequested += (s, ev) =>
                {
                    ev.Handled = true;
                    var uri = ev.Uri ?? "";
                    if (uri.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            System.Diagnostics.Process.Start(
                                new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
                        }
                        catch (Exception ex) { Program.Log("打开链接失败: " + ex.Message); }
                    }
                };

                core.AddHostObjectToScript("ludengHost", new HostBridge(this));

                // 必须 await，不能 .Wait()：该 API 依赖 UI 线程继续泵消息，
                // 在 UI 线程上同步阻塞会直接死锁，后面释放界面的代码永远走不到。
                await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildBootScript());

                var pagePath = LocatePage();
                if (pagePath == null)
                {
                    MessageBox.Show(
                        "界面文件释放失败。\r\n\r\n请确认程序所在文件夹可以写入；" +
                        "或者把 ludeng.html 放在 exe 同目录下再启动。\r\n\r\n数据目录：" + Program.DataDir,
                        "路灯打点器", MessageBoxButton.OK, MessageBoxImage.Error);
                    Close();
                    return;
                }

                core.SetVirtualHostNameToFolderMapping("app.ludeng.local",
                    Path.GetDirectoryName(pagePath), CoreWebView2HostResourceAccessKind.Allow);
                core.Navigate("https://app.ludeng.local/" + Path.GetFileName(pagePath));

                _webReady = true;
                StartHotkeyWatcher();
                StartAutosave();

                // 页面是异步加载的：StartHotkeyWatcher 里推的那次可能页面还没跑起来，
                // 等导航完成再补推一次，确保界面上显示的是真正注册成功的键。
                core.NavigationCompleted += (s2, e2) => PushHotkeyLabel();
            }
            catch (Exception ex)
            {
                Program.Log("初始化失败: " + ex);
                MessageBox.Show(
                    "启动失败。\r\n\r\n最常见的原因是缺少 WebView2 运行时" +
                    "（Win11 与较新的 Win10 已自带，老系统需装一次 Evergreen Runtime）。\r\n\r\n" +
                    ex.Message,
                    "路灯打点器", MessageBoxButton.OK, MessageBoxImage.Error);
                Close();
            }
        }

        private static string LocatePage()
        {
            // 界面以嵌入资源打在 exe 里，运行时释放到数据目录，
            // 这样分发只需要一个 exe，且仍是绿色版。
            var target = Path.Combine(Program.DataDir, "ludeng.html");
            try
            {
                var asm = typeof(Program).Assembly;
                using var stream = asm.GetManifestResourceStream("ludeng.html");
                if (stream != null)
                {
                    bool needWrite = true;
                    if (File.Exists(target))
                    {
                        // 比长度不够：改了内容但长度一样就漏更新了，这里比哈希
                        var fi = new FileInfo(target);
                        if (fi.Length == stream.Length)
                        {
                            using var cur = File.OpenRead(target);
                            needWrite = !SameStream(cur, stream);
                        }
                    }
                    if (needWrite)
                    {
                        Directory.CreateDirectory(Program.DataDir);
                        if (stream.CanSeek) stream.Position = 0;
                        // 先写临时文件再改名，避免上次异常退出留下半个文件
                        var tmp = target + ".tmp";
                        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                            stream.CopyTo(fs);
                        if (File.Exists(target)) File.Delete(target);
                        File.Move(tmp, target);
                    }
                    if (File.Exists(target)) return target;
                }
            }
            catch (Exception ex) { Program.Log("释放界面资源失败: " + ex.Message); }

            // 兜底：同目录放 HTML 也能用（方便替换界面调试）
            foreach (var c in new[]
            {
                Path.Combine(Program.AppDir, "ludeng.html"),
                Path.Combine(Program.AppDir, "ludeng-marker.html"),
            })
                if (File.Exists(c)) return c;

            return null;
        }

        private static bool SameStream(Stream a, Stream b)
        {
            var ba = new byte[64 * 1024];
            var bb = new byte[64 * 1024];
            while (true)
            {
                int na = a.Read(ba, 0, ba.Length);
                int nb = b.Read(bb, 0, bb.Length);
                if (na != nb) return false;
                if (na == 0) return true;
                for (int i = 0; i < na; i++) if (ba[i] != bb[i]) return false;
            }
        }

        private string BuildBootScript()
        {
            string json = "null";
            try
            {
                if (File.Exists(Program.StatePath))
                {
                    var raw = File.ReadAllText(Program.StatePath, Encoding.UTF8).Trim();
                    if (raw.StartsWith("{")) json = raw;
                }
            }
            catch (Exception ex) { Program.Log("读 state.json 失败: " + ex.Message); }

            return "window.__LUDENG__ = window.chrome && window.chrome.webview;" +
                   "window.__LUDENG_BOOT__ = { state: " + json + "," +
                   " portable: " + (Program.Portable ? "true" : "false") + "," +
                   " dataDir: " + JsStr(Program.DataDir) + " };";
        }

        private static string JsStr(string s)
        {
            return JsonSerializer.Serialize(s ?? "",
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        /* ---------------- 前端消息 ---------------- */

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string payload;
            try { payload = e.TryGetWebMessageAsString(); }
            catch { return; }
            if (string.IsNullOrEmpty(payload)) return;

            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (!root.TryGetProperty("kind", out var kindEl)) return;
                var kind = kindEl.GetString();

                switch (kind)
                {
                    case "state":
                        if (root.TryGetProperty("data", out var data))
                            WriteState(data.GetRawText());
                        break;

                    case "save":
                        {
                            var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                            var ext = root.TryGetProperty("ext", out var x) ? x.GetString() ?? "txt" : "txt";
                            _ = SaveWithDialogAsync(text, ext);
                            break;
                        }

                    case "copy":
                        {
                            var text = root.TryGetProperty("text", out var t2) ? t2.GetString() ?? "" : "";
                            if (!string.IsNullOrEmpty(text))
                            {
                                try { Clipboard.SetText(text); }
                                catch (Exception ex) { Program.Log("剪贴板失败: " + ex.Message); }
                            }
                            break;
                        }

                    case "topmost":
                        Topmost = root.TryGetProperty("on", out var o) && o.ValueKind == JsonValueKind.True;
                        break;

                    case "fetch":
                        {
                            int reqId = root.TryGetProperty("reqId", out var ri) && ri.TryGetInt32(out var iv) ? iv : 0;
                            var raw = root.TryGetProperty("room", out var rv) ? rv.GetString() ?? "" : "";
                            var plat = root.TryGetProperty("platform", out var pv) ? pv.GetString() : null;
                            _ = FetchRoomAsync(reqId, raw, plat);
                            break;
                        }

                    case "rooms":
                        {
                            // 常用直播间面板：一次批量刷新所有收藏房间的开播状态
                            int reqId = root.TryGetProperty("reqId", out var ri) && ri.TryGetInt32(out var iv) ? iv : 0;
                            var items = new List<(string, string, string)>();
                            if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var it in arr.EnumerateArray())
                                {
                                    items.Add((
                                        Str(it, "key"),
                                        Str(it, "room"),
                                        Str(it, "platform")));
                                }
                            }
                            _ = RefreshRoomsAsync(reqId, items);
                            break;
                        }

                    case "openUrl":
                        {
                            var uri = Str(root, "url");
                            if (!string.IsNullOrEmpty(uri) && uri.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                            {
                                try
                                {
                                    System.Diagnostics.Process.Start(
                                        new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true });
                                }
                                catch (Exception ex) { Program.Log("打开直播间失败: " + ex.Message); }
                            }
                            break;
                        }

                    case "openDataDir":
                        try
                        {
                            System.Diagnostics.Process.Start(
                                new System.Diagnostics.ProcessStartInfo("explorer.exe",
                                    "\"" + Program.DataDir + "\"") { UseShellExecute = true });
                        }
                        catch { }
                        break;
                }
            }
            catch (Exception ex) { Program.Log("处理消息失败: " + ex.Message); }
        }

        private static void WriteState(string json)
        {
            try
            {
                var tmp = Program.StatePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(Program.StatePath)) File.Delete(Program.StatePath);
                File.Move(tmp, Program.StatePath);
            }
            catch (Exception ex) { Program.Log("写 state.json 失败: " + ex.Message); }
        }

        private static string Str(JsonElement o, string name)
        {
            if (o.ValueKind != JsonValueKind.Object) return null;
            if (!o.TryGetProperty(name, out var v)) return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString()
                 : v.ValueKind == JsonValueKind.Number ? v.ToString()
                 : null;
        }

        /* ---------------- 常用直播间批量刷新 ---------------- */

        private async Task RefreshRoomsAsync(int reqId, List<(string key, string room, string platform)> items)
        {
            string payload;
            bool ok = false;
            try
            {
                if (items.Count == 0)
                {
                    payload = "[]";
                }
                else
                {
                    var snaps = await Platforms.QueryManyAsync(items);
                    payload = JsonSerializer.Serialize(
                        snaps.Select(s => new
                        {
                            key = s.Key,
                            platform = s.Platform,
                            platformName = s.PlatformName,
                            roomId = s.RoomId,
                            liveStatus = (int)s.State,
                            liveStart = s.LiveStartMs,
                            liveStartExact = s.LiveStartExact,
                            startSuspect = s.StartSuspect,
                            title = s.Title,
                            anchor = s.Anchor,
                            note = s.Note,
                            error = s.Error,
                        }),
                        new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                }
                ok = true;
            }
            catch (Exception ex)
            {
                Program.Log("批量刷新房间失败: " + ex.Message);
                payload = JsonSerializer.Serialize(new { error = ex.Message },
                    new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
            PostRoomsResult(reqId, ok, payload);
        }

        private void PostRoomsResult(int reqId, bool ok, string payloadJson)
        {
            try
            {
                if (!_webReady || _web?.CoreWebView2 == null) return;
                var js = "window.__LUDENG_ROOMS__ && window.__LUDENG_ROOMS__("
                         + reqId + ", " + (ok ? "true" : "false") + ", "
                         + JsonSerializer.Serialize(payloadJson) + ");";
                _web.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch (Exception ex) { Program.Log("回传房间状态失败: " + ex.Message); }
        }

        /* ---------------- 平台房间信息（原生请求，绕开浏览器 CORS） ---------------- */

        private async Task FetchRoomAsync(int reqId, string raw, string forcedPlatform)
        {
            string payload;
            bool ok = false;
            try
            {
                var info = await Platforms.QueryAsync(raw, forcedPlatform);
                payload = JsonSerializer.Serialize(new
                {
                    platform = info.Platform,
                    platformName = info.PlatformName,
                    roomId = info.RoomId,
                    inputId = info.InputId,
                    liveStatus = (int)info.State,
                    liveStart = info.LiveStartMs,
                    liveStartExact = info.LiveStartExact,
                    startSuspect = info.StartSuspect,
                    title = info.Title,
                    anchor = info.Anchor,
                    note = info.Note,
                    scene = BuildScene(info),
                    serverNow = DateTimeOffset.Now.ToUnixTimeMilliseconds()
                }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                ok = true;
            }
            catch (Exception ex)
            {
                Program.Log("拉取房间信息失败: " + ex.Message);
                payload = JsonSerializer.Serialize(new { error = ex.Message },
                    new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            }
            PostFetchResult(reqId, ok, payload);
        }

        private static string BuildScene(RoomInfo i)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(i.RoomId)) parts.Add(i.RoomId);
            if (!string.IsNullOrWhiteSpace(i.Anchor)) parts.Add(i.Anchor);
            if (!string.IsNullOrWhiteSpace(i.Title)) parts.Add(i.Title);
            var s = string.Join(" ", parts);
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        private void PostFetchResult(int reqId, bool ok, string payloadJson)
        {
            try
            {
                if (!_webReady || _web?.CoreWebView2 == null) return;
                // payloadJson 本身是字符串，再序列化一层就得到合法的 JS 字符串字面量
                var js = "window.__LUDENG_FETCH__ && window.__LUDENG_FETCH__("
                         + reqId + ", " + (ok ? "true" : "false") + ", "
                         + JsonSerializer.Serialize(payloadJson) + ");";
                _web.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch (Exception ex) { Program.Log("回传拉取结果失败: " + ex.Message); }
        }

        /* ---------------- 导出 ---------------- */

        private async Task SaveWithDialogAsync(string text, string ext)
        {
            string scene = "路灯";
            try
            {
                if (File.Exists(Program.StatePath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(Program.StatePath, Encoding.UTF8));
                    if (doc.RootElement.TryGetProperty("scene", out var s))
                    {
                        var v = s.GetString();
                        if (!string.IsNullOrWhiteSpace(v)) scene = v;
                    }
                }
            }
            catch { }

            foreach (var c in Path.GetInvalidFileNameChars()) scene = scene.Replace(c, '_');
            if (scene.Length > 40) scene = scene.Substring(0, 40);

            string filter;
            switch (ext)
            {
                case "json": filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*"; break;
                case "csv": filter = "CSV 表格 (*.csv)|*.csv|所有文件 (*.*)|*.*"; break;
                case "srt": filter = "字幕 / 章节 (*.srt)|*.srt|所有文件 (*.*)|*.*"; break;
                default: filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*"; break;
            }

            using var dlg = new WinForms.SaveFileDialog
            {
                Title = "导出路灯",
                FileName = scene + "_路灯." + ext,
                Filter = filter,
                FilterIndex = 1,
                AddExtension = true,
                DefaultExt = ext,
                OverwritePrompt = true,
                // 绿色版习惯：默认就落在程序旁边，不四处乱写
                InitialDirectory = Program.AppDir,
            };

            var owner = new Win32Window(new WindowInteropHelper(this).Handle);
            if (dlg.ShowDialog(owner) != WinForms.DialogResult.OK) return;

            var enc = ext == "json" ? new UTF8Encoding(false) : new UTF8Encoding(true);
            File.WriteAllText(dlg.FileName, text, enc);
            await Task.CompletedTask;
        }

        private sealed class Win32Window : WinForms.IWin32Window
        {
            public IntPtr Handle { get; }
            public Win32Window(IntPtr h) { Handle = h; }
        }

        /* ---------------- 热键 ---------------- */

        private void StartHotkeyWatcher()
        {
            // 候选组合键，按"越不容易跟常用软件撞车"排。
            // 注意绝对不能再用 Ctrl+Alt+L —— QQ 的锁定快捷键就是它。
            // 也不要用 Win+* ，那是系统保留。F9 单键太容易被游戏/录屏软件占。
            var candidates = new (uint mods, int vk, string label)[]
            {
                (MOD_CONTROL | MOD_ALT,  VK_J,   "Ctrl+Alt+J"),
                (MOD_CONTROL | MOD_ALT,  VK_K,   "Ctrl+Alt+K"),
                (MOD_CONTROL | MOD_SHIFT, VK_J,  "Ctrl+Shift+J"),
                (MOD_CONTROL | MOD_ALT,  VK_OEM_3, "Ctrl+Alt+`"),
                (0,                      VK_F9,  "F9"),
            };

            // 注意：这个方法是 InitWebAsync 里调的，那时窗口的 Loaded 早就触发过了，
            // 所以不能用 Loaded += 挂载，必须在这里直接注册。
            var helper = new WindowInteropHelper(this);
            _hwndSource = HwndSource.FromHwnd(helper.Handle);
            if (_hwndSource == null)
            {
                Program.Log("拿不到 HWND，全局热键不可用");
                return;
            }
            _hwndSource.AddHook(WndProc);

            var hwnd = helper.Handle;
            foreach (var c in candidates)
            {
                if (RegisterHotKey(hwnd, HOTKEY_ID, c.mods | MOD_NOREPEAT, (uint)c.vk))
                {
                    _hotkeyLabel = c.label;
                    Program.Log("全局热键已注册: " + c.label);
                    break;
                }
                Program.Log("全局热键被占用，跳过: " + c.label);
            }

            if (string.IsNullOrEmpty(_hotkeyLabel))
                Program.Log("所有候选热键均被占用，全局打点不可用（窗口内仍可空格/回车打点）");

            Closed += (s, e) =>
            {
                try { UnregisterHotKey(new WindowInteropHelper(this).Handle, HOTKEY_ID); } catch { }
                if (_hwndSource != null) { _hwndSource.RemoveHook(WndProc); _hwndSource = null; }
            };

            PushHotkeyLabel();
        }

        /// <summary>把实际生效的热键告诉界面，别在 UI 上写死一个可能没注册成功的键。</summary>
        private void PushHotkeyLabel()
        {
            try
            {
                _web.CoreWebView2?.ExecuteScriptAsync(
                    "window.__LUDENG_SET_HOTKEY__ && window.__LUDENG_SET_HOTKEY__(" +
                    JsonSerializer.Serialize(_hotkeyLabel ?? "") + ");");
            }
            catch { }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_HOTKEY = 0x0312;
            if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
            {
                try
                {
                    _web.CoreWebView2?.ExecuteScriptAsync(
                        "window.__LUDENG_MARK__ && window.__LUDENG_MARK__();");
                    NudgeUser();
                }
                catch (Exception ex) { Program.Log("热键触发失败: " + ex.Message); }
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void NudgeUser()
        {
            // 窗口在后台时闪一下任务栏，确认打点已生效
            if (WindowState == WindowState.Minimized || !IsActive)
            {
                try
                {
                    var hwnd = new WindowInteropHelper(this).Handle;
                    FlashWindow(hwnd, true);
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
                    t.Tick += (s, e) => { t.Stop(); FlashWindow(hwnd, false); };
                    t.Start();
                }
                catch { }
            }
        }

        /* ---------------- 兜底存盘 ---------------- */

        private void StartAutosave()
        {
            // 前端每次改动都会主动推 state，这里只是兜底：
            // 万一某次消息丢了（比如正赶上崩溃），最多丢 20 秒。
            _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            _autosaveTimer.Tick += (s, e) => CaptureToStateFile();
            _autosaveTimer.Start();
        }

        private void CaptureToStateFile()
        {
            try
            {
                if (!_webReady || _web?.CoreWebView2 == null) return;

                // 同步等一小会儿：退出路径上没机会 await
                var task = _web.CoreWebView2.ExecuteScriptAsync(
                    "(function(){try{return localStorage.getItem('ludeng.v2')||'';}catch(e){return '';}})()");
                if (!task.Wait(1200)) return;

                var v = task.Result;
                if (string.IsNullOrEmpty(v) || v.Length <= 2) return;

                var un = JsonSerializer.Deserialize<string>(v);
                if (string.IsNullOrWhiteSpace(un) || !un.TrimStart().StartsWith("{")) return;

                // 只有比磁盘上的新才写，避免把刚拿到的新数据覆盖回旧的
                if (File.Exists(Program.StatePath))
                {
                    var old = File.ReadAllText(Program.StatePath, Encoding.UTF8).Trim();
                    if (old == un.Trim()) return;
                }
                WriteState(un);
            }
            catch (Exception ex) { Program.Log("兜底保存失败: " + ex.Message); }
        }
    }

    [ComVisible(true)]
    public sealed class HostBridge
    {
        private readonly object _win;
        internal HostBridge(object win) { _win = win; }

        public string DataDir => Program.DataDir;
        public string Version => "2.0.0";
        public bool Portable => Program.Portable;

        public void Notify(string msg)
        {
            try { Program.Log("前端: " + msg); } catch { }
        }
    }
}