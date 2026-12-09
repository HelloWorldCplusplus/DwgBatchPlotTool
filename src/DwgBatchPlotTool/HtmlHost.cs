using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DwgBatchPlotTool
{
    /// <summary>列表里的一行 (待转换的图纸)。</summary>
    internal sealed class HostItem
    {
        public string Path = "", Name = "", Dir = "", Status = "待处理", OutPath = "";
        public string Rel = "";   // 相对「添加时的文件夹」的子目录, 独立PDF按它建目录 (单个添加的文件为空 = 平铺)
        public long Size, Elapsed;
        public bool Checked = true;   // 是否参与本次转换
        public string RefName = "";   // 单个文件指定的参照名, 空 = 用全局参照名
        public string Scale = "";      // 单个文件指定的比例, 空 = 用全局比例
        public string PlotStyle = "";  // 单个文件指定的打印样式表, 空 = 用全局打印样式
    }

    /// <summary>界面状态: 文件列表 / 日志 / 进度。服务端权威, 页面轮询取。</summary>
    internal sealed class HostState
    {
        public readonly object Sync = new object();
        public readonly List<HostItem> Items = new List<HostItem>();
        public readonly List<string> Log = new List<string>();
        public bool Running;
        public int Done, Total;
        public string Summary = "就绪";
    }

    /// <summary>
    /// HTML 界面的宿主: 在本机开一个 HTTP 服务, 页面通过 JSON 接口操作批量转换。
    /// 不引入任何新依赖 (JSON 用 .NET 自带的 JavaScriptSerializer, 界面用浏览器渲染)。
    /// </summary>
    internal sealed class HtmlHost
    {
        private readonly LocalHttpListener _listener = new LocalHttpListener();
        private readonly string _token = Guid.NewGuid().ToString("N");
        private readonly HostState _state = new HostState();
        private readonly RefScanner _refs = new RefScanner();
        private readonly Settings _settings;
        private readonly DialogPump _dialogs = new DialogPump();
        private readonly ManualResetEvent _exit = new ManualResetEvent(false);
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        // 添加过的图纸目录: 拖拽的文件被复制进临时目录, 参照 DWG 可能还在原目录。
        // 把这些目录传给 ODA 做外部参照搜索, 不用浏览器拿绝对路径。
        private readonly HashSet<string> _knownDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly string _sysTheme;   // 系统深浅色 (settings.ini 没写主题时用它)
        // 原生拖放直接用真实路径, 平时不会创建 dwgbp-drop。
        // 只有旧 HTML 界面的 upload 接口被真正调用时才惰性探测临时目录。
        private string _dropRoot;

        private CancellationTokenSource _cts;
        private DateTime _lastPing = DateTime.UtcNow;
        private DateTime _byeAt = DateTime.MinValue;
        private string _prefix = "";
        // 「打印样式」列的候选项缓存: state 每 800ms 拉一次, 没必要每次都扫盘
        private List<Dictionary<string, object>> _plotStyleCache = new List<Dictionary<string, object>>();
        private long _plotStyleCacheTicks;

        /// <summary>后台状态变化 (如某张图的参照名识别完成), 界面据此立即刷新。</summary>
        public event Action StateChanged;

        public HtmlHost()
        {
            _json.MaxJsonLength = 32 * 1024 * 1024;
            // DWGBP_SETTINGS 可把设置文件指到别处 (脚本可用临时文件, 不动用户的 settings.ini)
            string sfile = Environment.GetEnvironmentVariable("DWGBP_SETTINGS");
            if (string.IsNullOrEmpty(sfile))
            {
                // 设置文件跟 exe 放一起 (exe 在 bin\ 里, 用户容易找到、也方便整目录拷走)
                sfile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini");
                string old = Path.Combine(OdaRunner.RootDir, "settings.ini");
                if (!string.Equals(old, sfile, StringComparison.OrdinalIgnoreCase) && !File.Exists(sfile) && File.Exists(old))
                {
                    try { File.Copy(old, sfile); } catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            _settings = new Settings(sfile);
            foreach (string d in _settings.Get("xrefDirs", "").Split(';'))
                if (Directory.Exists(d)) _knownDirs.Add(d);
            _sysTheme = SystemIsDark() ? "dark" : "light";
            _refs.Error += delegate(string path, string err) { Log("参照名识别失败: " + path + " — " + err); };
            _refs.Changed += delegate
            {
                var h = StateChanged;
                if (h != null) h();
            };
            ApplyFontsDir(CurrentOptions());
        }

        private string DropRoot { get { return _dropRoot ?? (_dropRoot = PickDropRoot()); } }

        /// <summary>
        /// 选一个真正能写的临时根目录。某些机器的系统 Temp 被安全软件/权限策略锁住,
        /// 拖拽上传就会报"访问被拒绝"; 这里按 程序目录 → 用户数据目录 → 系统 Temp 依次探测。
        /// 放在程序目录也符合"整个 bin\ 拷走就能跑"的设计。
        /// </summary>
        private static string PickDropRoot()
        {
            string[] bases =
            {
                AppDomain.CurrentDomain.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.GetTempPath()
            };
            foreach (string b in bases)
            {
                if (string.IsNullOrEmpty(b)) continue;
                try
                {
                    string dir = Path.Combine(b, "dwgbp-drop");
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
                    File.WriteAllBytes(probe, new byte[0]);
                    File.Delete(probe);
                    return dir;
                }
                catch { }
            }
            return Path.Combine(Path.GetTempPath(), "dwgbp-drop");
        }

        // 字体目录: 决定引擎去哪里找非系统字体(方正/华文/THFont 等)
        private static void ApplyFontsDir(Dictionary<string, object> opts)
        {
            string dir = Str(opts, "fontsDir", Path.Combine(OdaRunner.RootDir, "Fonts"), true).Trim();
            OdaRunner.FontsDir = dir;
        }

        // ------------------------------------------------------------ 启动 / 退出

        /// <summary>监听本机端口; 成功返回界面地址。</summary>
        public bool Start(out string url)
        {
            url = null;
            for (int port = 17845; port < 17890; port++)
            {
                string prefix = "http://127.0.0.1:" + port + "/t/" + _token + "/";
                try
                {
                    _listener.Prefixes.Clear();
                    _listener.Prefixes.Add(prefix);
                    _listener.Start();
                    _prefix = prefix;
                    url = prefix + "index.html";
                    break;
                }
                catch (LocalHttpException) { /* 端口被占, 换下一个 */ }
                catch (Exception) { break; }
            }
            if (url == null) return false;

            _listener.BeginGetContext(OnContext, null);
            ThreadPool.QueueUserWorkItem(delegate { WatchIdle(); });
            PrewarmRefCache();
            return true;
        }

        /// <summary>记住最近添加过的文件夹, 下次启动时后台预热参照缓存。</summary>
        private void RememberRefDir(string dir)
        {
            try
            {
                var list = new List<string>();
                foreach (string s in _settings.Get("refWarmDirs", "").Split(';'))
                {
                    string d = s.Trim();
                    if (d.Length > 0 && Directory.Exists(d) &&
                        !list.Any(x => string.Equals(x, d, StringComparison.OrdinalIgnoreCase)))
                        list.Add(d);
                }
                list.Insert(0, dir);
                if (list.Count > 5) list.RemoveRange(5, list.Count - 5);
                _settings.Set("refWarmDirs", string.Join(";", list.ToArray()));
                _settings.Save();
            }
            catch { }
        }

        /// <summary>启动时后台扫描上次用过的文件夹; 已有磁盘缓存时会很快跳过。</summary>
        private void PrewarmRefCache()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var files = new List<string>();
                    foreach (string s in _settings.Get("refWarmDirs", "").Split(';'))
                    {
                        string d = s.Trim();
                        if (!Directory.Exists(d)) continue;
                        foreach (var pat in new[] { "*.dwg", "*.dxf" })
                            try { files.AddRange(Directory.GetFiles(d, pat, SearchOption.AllDirectories)); }
                            catch { }
                    }
                    if (files.Count > 0) _refs.Request(files);
                }
                catch { }
            });
        }

        /// <summary>打开界面: 用系统默认浏览器。</summary>
        public bool OpenBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return true;
            }
            catch { return false; }
        }

        /// <summary>阻塞直到程序退出。</summary>
        public void WaitForExit() { _exit.WaitOne(); }

        private void Quit()
        {
            try { _settings.Save(); } catch { }   // 退出前把设置落盘
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { _dialogs.Dispose(); } catch { }
            _exit.Set();
        }

        /// <summary>页面定时 ping; 长时间没人理 (浏览器被强杀) 就自动退出。原生窗口模式不启用。</summary>
        private void WatchIdle()
        {
            while (true)
            {
                Thread.Sleep(500);
                if (_exit.WaitOne(0)) return;
                if (!AutoQuitWhenClientLost) continue;
                bool bye = _byeAt != DateTime.MinValue && (DateTime.UtcNow - _byeAt).TotalSeconds > 3;
                if (bye || (DateTime.UtcNow - _lastPing).TotalMinutes > 10) { Quit(); return; }
            }
        }

        // ------------------------------------------------------------ HTTP

        private void OnContext(IAsyncResult ar)
        {
            LocalHttpContext ctx = null;
            try
            {
                ctx = _listener.EndGetContext(ar);
                ThreadPool.QueueUserWorkItem(delegate { Handle(ctx); });
            }
            catch { return; }
            try { _listener.BeginGetContext(OnContext, null); } catch { }
        }

        private void Handle(LocalHttpContext ctx)
        {
            try
            {
                string path = ctx.Request.Url.AbsolutePath;
                string root = "/t/" + _token + "/";
                if (!path.StartsWith(root, StringComparison.Ordinal)) { Fail(ctx, 403, "forbidden"); return; }
                string rel = path.Substring(root.Length);

                if (rel == "" || rel == "index.html") { Send(ctx, "text/html; charset=utf-8", Asset("index.html").Replace("__THEME__", Theme()).Replace("__VERSION__", Version)); return; }
                if (rel == "app.js") { Send(ctx, "application/javascript; charset=utf-8", Asset("app.js")); return; }
                if (rel == "style.css") { Send(ctx, "text/css; charset=utf-8", Asset("style.css")); return; }
                if (rel == "icon.svg") { Send(ctx, "image/svg+xml", Asset("icon.svg")); return; }
                if (rel == "help.html") { Send(ctx, "text/html; charset=utf-8", Asset("help.html").Replace("__VERSION__", Version)); return; }
                if (rel == "help-page.html") { Send(ctx, "text/html; charset=utf-8", HelpPage()); return; }
                if (rel.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) { byte[] img = AssetBytes(rel); if (img != null) { SendBytes(ctx, "image/png", img); return; } }
                if (!rel.StartsWith("api/", StringComparison.Ordinal)) { Fail(ctx, 404, "not found"); return; }

                string action = rel.Substring(4);
                if (action == "state") { GetState(ctx); return; }
                if (action == "ping") { _lastPing = DateTime.UtcNow; _byeAt = DateTime.MinValue; Send(ctx, "application/json; charset=utf-8", "{\"ok\":true}"); return; }
                if (action == "bye") { _byeAt = DateTime.UtcNow; Send(ctx, "application/json; charset=utf-8", "{\"ok\":true}"); return; }
                if (action == "upload") { Upload(ctx); return; }

                Dictionary<string, object> body = ReadJson(ctx);
                Dictionary<string, object> resp;
                switch (action)
                {
                    case "add": Add(body); resp = null; break;
                    case "remove": Remove(body); resp = null; break;
                    case "check": Check(body); resp = null; break;
                    case "set-ref": SetRef(body); resp = null; break;
                    case "set-scale": SetScale(body); resp = null; break;
                    case "set-plot-style": SetPlotStyle(body); resp = null; break;
                    case "batch-set": resp = BatchSet(body); break;
                    case "clear": Clear(); resp = null; break;
                    case "clear-log": ClearLog(); resp = null; break;
                    case "rescan": Rescan(); resp = null; break;
                    case "start": resp = StartBatch(body); break;
                    case "cancel": Cancel(); resp = null; break;
                    case "save-settings": SaveSettingsCore(body); resp = null; break;
                    case "pick-files": resp = PickFiles(); break;
                    case "pick-folder": resp = PickFolder(); break;
                    case "pick-ctb": resp = PickCtb(); break;
                    case "open-dir": OpenDir(body); resp = null; break;
                    case "open-file": OpenFile(body); resp = null; break;
                    case "quit":
                        Send(ctx, "application/json; charset=utf-8", "{\"ok\":true,\"quit\":true}");
                        ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(300); Quit(); });
                        return;
                    default: Fail(ctx, 404, "unknown action"); return;
                }
                Send(ctx, "application/json; charset=utf-8", _json.Serialize(resp ?? new Dictionary<string, object> { { "ok", true } }));
            }
            catch (Exception ex)
            {
                try { Send(ctx, "application/json; charset=utf-8", "{\"ok\":false,\"error\":" + JsonString(ex.Message) + "}"); } catch { }
            }
        }

        private static void Fail(LocalHttpContext ctx, int code, string msg)
        {
            ctx.Response.StatusCode = code;
            Send(ctx, "text/plain; charset=utf-8", msg);
        }

        private static void Send(LocalHttpContext ctx, string contentType, string body)
        {
            SendBytes(ctx, contentType, Encoding.UTF8.GetBytes(body ?? ""));
        }

        private static void SendBytes(LocalHttpContext ctx, string contentType, byte[] data)
        {
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.Close();
        }

        private Dictionary<string, object> ReadJson(LocalHttpContext ctx)
        {
            try
            {
                using (var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                {
                    string s = sr.ReadToEnd();
                    if (s.Trim().Length == 0) return new Dictionary<string, object>();
                    var d = _json.Deserialize<Dictionary<string, object>>(s);
                    return d ?? new Dictionary<string, object>();
                }
            }
            catch { return new Dictionary<string, object>(); }
        }

        private string JsonString(string s) { return _json.Serialize(s ?? ""); }

        // ------------------------------------------------------------ 状态

        private void GetState(LocalHttpContext ctx)
        {
            var d = new Dictionary<string, object>();
            lock (_state.Sync)
            {
                d["running"] = _state.Running;
                d["done"] = _state.Done;
                d["total"] = _state.Total;
                d["summary"] = _state.Summary;
                d["items"] = _state.Items.Select(i => new Dictionary<string, object>
                {
                    { "path", i.Path }, { "name", i.Name }, { "dir", i.Dir }, { "rel", i.Rel },
                    { "size", i.Size }, { "status", i.Status }, { "elapsed", i.Elapsed },
                    { "out", i.OutPath }, { "checked", i.Checked }, { "refName", i.RefName },
                    { "scale", i.Scale }, { "plotStyle", i.PlotStyle }
                }).ToList();
                d["plotStyles"] = PlotStyleChoices();   // 「打印样式」列的候选项
                d["log"] = _state.Log.ToList();
                d["refNames"] = _refs.Names();
                d["refDetails"] = _refs.Rows(_state.Items.Select(i => i.Path)).Select(r => new Dictionary<string, object>
                {
                    { "name", r.Name }, { "file", r.File }, { "count", r.Count },
                    { "space", r.Space }, { "w", r.W }, { "h", r.H }, { "xref", r.IsXref }
                }).ToList();
                d["options"] = CurrentOptions();
                d["engine"] = OdaRunner.EngineAvailable;
                d["engineExe"] = OdaRunner.EngineExe;
                d["refError"] = _refs.LastError();
                d["refScanning"] = _refs.Scanning;
            }
            Send(ctx, "application/json; charset=utf-8", _json.Serialize(d));
        }

        // ------------------------------------------------------------ 打印样式候选

        /// <summary>让候选列表立刻重新扫盘 (改了全局 CTB 或某行选了新样式时调用)。</summary>
        private void InvalidatePlotStyles() { Interlocked.Exchange(ref _plotStyleCacheTicks, 0); }

        /// <summary>
        /// 「打印样式」列的候选项: 程序 PlotStyles\ 下的所有 .ctb/.stb,
        /// 外加全局 CTB (可能指向别处) 与各文件当前选中的样式 (可能是浏览…选来的任意文件)。
        /// 返回 [{name: 显示名, path: 绝对路径}], 调用方需持有 _state.Sync。
        /// </summary>
        private List<Dictionary<string, object>> PlotStyleChoices()
        {
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _plotStyleCacheTicks) < TimeSpan.TicksPerSecond * 2)
                return _plotStyleCache;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string root = OdaRunner.PlotStylesDir;
            try
            {
                foreach (var f in Directory.GetFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(f);
                    if (!ext.Equals(".ctb", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".stb", StringComparison.OrdinalIgnoreCase)) continue;
                    string full = Path.GetFullPath(f);
                    string rel = full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        ? full.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        : Path.GetFileName(full);
                    map[full] = rel;
                }
            }
            catch { /* 目录不在 / 没权限: 候选项可以为空, 不影响转换 */ }

            Action<string> add = delegate(string p)
            {
                if (string.IsNullOrEmpty(p)) return;
                try
                {
                    string full = Path.GetFullPath(p);
                    if (File.Exists(full) && !map.ContainsKey(full)) map[full] = Path.GetFileName(full);
                }
                catch { }
            };
            add(CurrentOptions()["ctb"] as string);
            foreach (var i in _state.Items) add(i.PlotStyle);

            _plotStyleCache = map.Select(kv => new Dictionary<string, object>
            {
                { "name", kv.Value }, { "path", kv.Key }
            }).OrderBy(x => x["name"] as string, StringComparer.OrdinalIgnoreCase).ToList();
            Interlocked.Exchange(ref _plotStyleCacheTicks, DateTime.UtcNow.Ticks);
            return _plotStyleCache;
        }

        // ------------------------------------------------------------ 文件列表

        private static bool IsDrawing(string f)
        {
            string e = Path.GetExtension(f).ToLowerInvariant();
            return e == ".dwg" || e == ".dxf";
        }

        private void Add(Dictionary<string, object> body)
        {
            var paths = new List<string>();
            string dir = Str(body, "dir", null);
            string rootDir = string.IsNullOrEmpty(dir) ? null : Path.GetFullPath(dir);
            if (rootDir != null)
            {
                RememberRefDir(rootDir);
                var opt = SearchOption.AllDirectories;   // 添加文件夹一律含子目录
                foreach (var pat in new[] { "*.dwg", "*.dxf" })
                    try { paths.AddRange(Directory.GetFiles(rootDir, pat, opt)); } catch { }
            }
            else
            {
                var arr = body.ContainsKey("paths") ? body["paths"] as ArrayList : null;
                if (arr != null) foreach (var o in arr) if (o != null) paths.Add(o.ToString());
            }
            paths.Sort(StringComparer.OrdinalIgnoreCase);
            bool newDir = false;
            foreach (var p in paths)
            {
                try
                {
                    string d = Path.GetDirectoryName(Path.GetFullPath(p));
                    if (!string.IsNullOrEmpty(d))
                        lock (_knownDirs) if (_knownDirs.Add(d)) newDir = true;
                }
                catch { }
            }
            if (newDir)
            {
                // 拖拽的临时目录只对本次会话有用, 不写进设置长期积累
                lock (_knownDirs)
                    _settings.Set("xrefDirs", string.Join(";", _knownDirs
                        .Where(d => _dropRoot == null || !d.StartsWith(_dropRoot, StringComparison.OrdinalIgnoreCase)).ToArray()));
                _settings.Save();
            }

            int added = 0;
            lock (_state.Sync)
            {
                var known = new HashSet<string>(_state.Items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
                foreach (var p in paths)
                {
                    if (!IsDrawing(p) || !known.Add(p)) continue;
                    var fi = new FileInfo(p);
                    string rel = "";
                    if (rootDir != null)
                    {
                        string pd = Path.GetFullPath(Path.GetDirectoryName(p));
                        if (pd.Length > rootDir.Length && pd.StartsWith(rootDir, StringComparison.OrdinalIgnoreCase))
                            rel = pd.Substring(rootDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                    _state.Items.Add(new HostItem
                    {
                        Path = p,
                        Name = Path.GetFileName(p),
                        Dir = Path.GetDirectoryName(p),
                        Rel = rel,
                        Size = fi.Exists ? fi.Length : 0
                    });
                    added++;
                }
                _state.Summary = "已添加 " + _state.Items.Count + " 个文件 (本次 +" + added + ")";
            }
            if (added > 0) _refs.Request(paths);
        }

        /// <summary>
        /// 接收拖进界面的文件。浏览器不给真实路径，只能把内容传上来落到临时目录,
        /// 之后前端按「添加文件夹」收集一次, 子目录结构就由临时目录里的相对层级还原。
        /// </summary>
        private void Upload(LocalHttpContext ctx)
        {
            // 名字走请求头 (UTF-8 百分号编码), 走 query 会被按系统代码页解错中文
            string raw = ctx.Request.Headers["X-Name"];
            string name = string.IsNullOrEmpty(raw) ? null : Uri.UnescapeDataString(raw);
            byte[] data = ReadAllBytes(ctx.Request.InputStream);
            string rel = SafeRelName(name);
            if (!IsDrawing(rel)) throw new Exception("只接受 dwg / dxf: " + name);
            string root = Path.Combine(DropRoot, _token);
            string full = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllBytes(full, data);
            Send(ctx, "application/json; charset=utf-8", _json.Serialize(new Dictionary<string, object>
            {
                { "ok", true }, { "path", full }, { "root", root }
            }));
        }

        /// <summary>把浏览器给的相对名变成安全的相对路径 (去掉 .. 与非法字符, 保留子目录层级)。</summary>
        internal static string SafeRelName(string name)
        {
            var parts = new List<string>();
            foreach (var raw in (name ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string s = raw.Trim();
                if (s.Length == 0 || s == "." || s == "..") continue;
                foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
                s = s.TrimEnd('.', ' ');
                if (s.Length > 0) parts.Add(s);
            }
            if (parts.Count == 0) throw new Exception("文件名无效");
            return string.Join(Path.DirectorySeparatorChar.ToString(), parts.ToArray());
        }

        private static byte[] ReadAllBytes(Stream s)
        {
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private void Remove(Dictionary<string, object> body)
        {
            var kill = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var arr = body.ContainsKey("paths") ? body["paths"] as ArrayList : null;
            if (arr != null) foreach (var o in arr) if (o != null) kill.Add(o.ToString());
            lock (_state.Sync)
            {
                _state.Items.RemoveAll(i => kill.Contains(i.Path));
                _state.Summary = "已移除, 剩余 " + _state.Items.Count + " 个文件";
            }
        }

        /// <summary>勾选/取消勾选某个文件 (决定它是否参与转换)。</summary>
        private void Check(Dictionary<string, object> body)
        {
            string path = Str(body, "path", "").Trim();
            bool on = Bool(body, "checked", true);
            lock (_state.Sync)
            {
                foreach (var i in _state.Items)
                    if (string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)) { i.Checked = on; break; }
            }
        }

        /// <summary>给单个文件指定参照名 (空 = 用全局参照名)。</summary>
        private void SetRef(Dictionary<string, object> body)
        {
            string path = Str(body, "path", "").Trim();
            string name = Str(body, "refName", "").Trim();
            lock (_state.Sync)
            {
                foreach (var i in _state.Items)
                    if (string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)) { i.RefName = name; break; }
            }
        }

        /// <summary>给单个文件指定比例 (空 = 用全局比例)。存规范化后的 N:D, 格式不对直接抛回界面。</summary>
        private void SetScale(Dictionary<string, object> body)
        {
            string path = Str(body, "path", "").Trim();
            string s = Str(body, "scale", "", true).Trim();
            string norm = PlotOptions.NormalizeScale(s);
            if (norm == null)
                throw new ArgumentException("比例格式不对: \"" + s + "\" (应为 1:100；只写分母如 100 也可以；留空 = 按图框)");
            lock (_state.Sync)
            {
                foreach (var i in _state.Items)
                    if (string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)) { i.Scale = norm; break; }
            }
        }

        /// <summary>给单个文件指定打印样式表 (空 = 用全局打印样式)。
        /// 这里只记选择, 不校验文件存在: 真到出图时由 BatchRunner.ResolvePlotStyle 找文件,
        /// 找不到就回退全局样式并写日志 (文件可能被删、程序也可能被挪到别的机器)。</summary>
        private void SetPlotStyle(Dictionary<string, object> body)
        {
            string path = Str(body, "path", "").Trim();
            string style = Str(body, "plotStyle", "", true).Trim();
            lock (_state.Sync)
            {
                foreach (var i in _state.Items)
                    if (string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)) { i.PlotStyle = style; break; }
            }
            InvalidatePlotStyles();
        }

        /// <summary>
        /// 批量修改选中文件的逐文件字段 (文件列表右键菜单用)。一次请求改完, 既省掉 N 个 HTTP
        /// 往返, 也不会让 800ms 的状态轮询在改到一半时把界面刷回旧值。
        /// body = { paths: [...], changes: { ... } }, changes 里只放本次要改的键:
        ///   refName / scale / plotStyle / checked / clearOverrides (清掉前三项 = 恢复用全局)。
        /// 校验全部前置, 写入在锁内一次完成 —— 比例格式不对时一个文件都不会被改。
        /// 路径对不上的直接跳过, 不报错 (菜单可能已经开了一会儿, 期间文件被移走)。
        /// </summary>
        private Dictionary<string, object> BatchSet(Dictionary<string, object> body)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var arr = body.ContainsKey("paths") ? body["paths"] as ArrayList : null;
            if (arr != null) foreach (var o in arr) if (o != null) paths.Add(o.ToString());

            var c = body.ContainsKey("changes") ? body["changes"] as Dictionary<string, object> : null;
            if (c == null || c.Count == 0) throw new ArgumentException("没有指定要批量修改的字段");

            string refName = c.ContainsKey("refName") ? Str(c, "refName", "", true).Trim() : null;
            string plotStyle = c.ContainsKey("plotStyle") ? Str(c, "plotStyle", "", true).Trim() : null;
            string scale = null;
            if (c.ContainsKey("scale"))
            {
                string raw = Str(c, "scale", "", true).Trim();
                scale = PlotOptions.NormalizeScale(raw);
                if (scale == null)
                    throw new ArgumentException("比例格式不对: \"" + raw + "\" (应为 1:100；只写分母如 100 也可以；留空 = 随全局比例)");
            }
            bool? on = c.ContainsKey("checked") ? (bool?)Bool(c, "checked", true) : null;
            bool clear = c.ContainsKey("clearOverrides") && Bool(c, "clearOverrides", false);

            int changed = 0;
            lock (_state.Sync)
            {
                foreach (var i in _state.Items)
                {
                    if (!paths.Contains(i.Path)) continue;
                    if (clear) { i.RefName = ""; i.Scale = ""; i.PlotStyle = ""; }
                    if (refName != null) i.RefName = refName;
                    if (scale != null) i.Scale = scale;
                    if (plotStyle != null) i.PlotStyle = plotStyle;
                    if (on.HasValue) i.Checked = on.Value;
                    changed++;
                }
            }
            if (plotStyle != null || clear) InvalidatePlotStyles();
            return new Dictionary<string, object> { { "ok", true }, { "changed", changed } };
        }

        private void Clear()
        {
            lock (_state.Sync)
            {
                _state.Items.Clear();
                _state.Log.Clear();
                _state.Done = 0;
                _state.Total = 0;
                _state.Summary = "就绪";
            }
            _refs.Forget(new string[0]);
        }

        /// <summary>只清空运行日志, 不动图纸列表和转换状态。</summary>
        private void ClearLog()
        {
            lock (_state.Sync) _state.Log.Clear();
        }

        /// <summary>重新识别所有已加入图纸里的参照名 (清缓存后重扫)。</summary>
        private void Rescan()
        {
            _refs.Clear();
            var paths = _state.Items.Select(i => i.Path).ToList();
            if (paths.Count == 0) { Log("没有图纸可识别参照名"); return; }
            Log("正在重新识别参照名 (" + paths.Count + " 个图纸)…");
            _refs.Request(paths);
        }

        // ------------------------------------------------------------ 转换

        private Dictionary<string, object> StartBatch(Dictionary<string, object> body)
        {
            if (!OdaRunner.EngineAvailable) throw new Exception("找不到 ODA 引擎: " + OdaRunner.EngineExe);

            // 参数先校验, 出错就直接抛回去, 免得界面卡在"转换中"
            var merged = CurrentOptions();
            var bodyOpts = body.ContainsKey("options") ? body["options"] as Dictionary<string, object> : null;
            if (bodyOpts != null)
                foreach (var k in bodyOpts.Keys) merged[k] = bodyOpts[k];
            var opt = ToOptions(merged);
            // 全局打印样式与逐文件样式共用 ResolvePlotStyle: 支持只写文件名, 找不到就回退
            // 程序自带的默认样式并写日志。merged 仍保留用户原选择, 下拉会标「找不到, 暂用默认」。
            if (opt.PlotStyles && !string.IsNullOrEmpty(opt.CtbFile))
            {
                bool fallback;
                string resolved = BatchRunner.ResolvePlotStyle(opt.CtbFile, OdaRunner.DefaultCtb, null, out fallback);
                if (fallback)
                {
                    Log("WARN: 全局打印样式 \"" + opt.CtbFile + "\" 找不到, 已回退 " + OdaRunner.DefaultCtb);
                    // 连默认样式都不在 (发布包缺文件) 时, 别把不存在的路径交给引擎
                    if (!File.Exists(resolved)) resolved = "";
                }
                opt.CtbFile = resolved;
            }
            merged["scale"] = opt.Scale;        // 回传规范化后的比例, 界面显示真正生效的值
            SaveOptions(merged);
            ApplyFontsDir(merged);              // 字体目录: 用户改了立刻生效

            var items = new List<HostItem>();
            var inputs = new List<string>();
            lock (_state.Sync)
            {
                if (_state.Running) throw new Exception("正在转换中");
                foreach (var i in _state.Items) if (i.Checked) { items.Add(i); inputs.Add(i.Path); }
                if (items.Count == 0) throw new Exception("请先添加并勾选要转换的文件");
                _state.Running = true;
                _state.Done = 0;
                _state.Total = items.Count;
                _state.Summary = "转换中...";
                foreach (var i in items) { i.Status = "待处理"; i.OutPath = ""; i.Elapsed = 0; }
            }

            ApplyXRefSearchDirs(items);
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            Task.Run(delegate { RunBatch(opt, items, inputs, token); });

            return new Dictionary<string, object> { { "ok", true }, { "options", merged } };
        }

        /// <summary>
        /// 把「添加过的目录 + 本次列表里的目录」传给 ODA：拖拽时图纸落到临时目录，
        /// 外部参照 DWG 还在原来的目录，引擎按文件名到这里补找（浏览器拿不到原路径）。
        /// </summary>
        private void ApplyXRefSearchDirs(List<HostItem> items)
        {
            var dirs = new List<string>();
            lock (_knownDirs) dirs.AddRange(_knownDirs);
            foreach (var i in items) if (!string.IsNullOrEmpty(i.Dir)) dirs.Add(i.Dir);
            var distinct = new HashSet<string>(dirs, StringComparer.OrdinalIgnoreCase);
            Environment.SetEnvironmentVariable("DWGBP_XREF_DIRS", string.Join(";", distinct.ToArray()));
        }

        private void RunBatch(PlotOptions opt, List<HostItem> items, List<string> inputs, CancellationToken token)
        {
            Action<FileResult> onFile = delegate(FileResult fr)
            {
                lock (_state.Sync)
                {
                    var it = items[fr.Index];
                    it.Status = fr.Ok ? (fr.Pages > 0 ? "成功 (" + fr.Pages + " 页)" : "成功") : "失败: " + fr.Message;
                    it.OutPath = fr.Output;
                    it.Elapsed = fr.ElapsedMs;
                    _state.Done = fr.Index + 1;
                }
            };

            // 逐文件覆盖项: 参照名 / 比例 / 打印样式 / 独立 PDF 的相对子目录 (空 = 用全局)
            var overrides = items.Select(i => new FileOverrides
            {
                RefName = i.RefName, Scale = i.Scale, PlotStyle = i.PlotStyle, RelDir = i.Rel
            }).ToList();
            var result = BatchRunner.Run(opt, inputs, onFile, Log, token, overrides);

            if (result.MergedPath != null)
            {
                lock (_state.Sync) foreach (var it in items) it.OutPath = result.MergedPath;
            }

            string summary = token.IsCancellationRequested
                ? "已取消 (成功 " + result.Ok + ", 失败 " + result.Fail + ")"
                : (result.Error != null ? "完成: 成功 " + result.Ok + ", 失败 " + result.Fail + " — " + result.Error
                                        : "完成: 成功 " + result.Ok + ", 失败 " + result.Fail + ", 共 " + result.Pages + " 页");
            lock (_state.Sync)
            {
                _state.Summary = summary;
                _state.Running = false;
            }
        }

        private void Cancel()
        {
            if (_cts != null) _cts.Cancel();
            lock (_state.Sync) _state.Summary = "正在停止...";
        }

        private void Log(string msg)
        {
            lock (_state.Sync)
            {
                _state.Log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + msg);
                if (_state.Log.Count > 500) _state.Log.RemoveRange(0, _state.Log.Count - 500);
            }
        }

        // ------------------------------------------------------------ 参数

        private Dictionary<string, object> DefaultOptions()
        {
            return new Dictionary<string, object>
            {
                { "refName", "图框" }, { "scale", "" },
                { "frameOrder", PlotOptions.FrameOrderDefault },
                { "dpi", PlotOptions.DpiDefault },
                { "offsetX", "0" }, { "offsetY", "0" }, { "customW", "420" }, { "customH", "297" },
                { "mergedName", "合并输出" }, { "outputDir", Path.Combine(OdaRunner.RootDir, "output") },
                { "ctb", OdaRunner.DefaultCtb }, { "timeout", "300" },
                { "fontsDir", Path.Combine(OdaRunner.RootDir, "Fonts") },
                { "space", 2 }, { "paper", PlotOptions.DefaultPaperIndex }, { "lineweight", 0 },
                { "orientation", 0 }, { "mode", 0 },
                { "center", false }, { "fit", false }, { "mono", false }, { "plotstyles", true },
                { "hidden", false },
                { "colWidths", "" },   // 文件列表手工调过的列宽 (逗号分隔的 px), 空 = 用 CSS 默认
                { "theme", _sysTheme }
            };
        }

        // 深浅色主题：settings.ini 里的值为准，没有就跟随系统
        private string Theme()
        {
            string t = _settings.Get("theme", _sysTheme);
            return (t == "dark" || t == "light") ? t : _sysTheme;
        }

        /// <summary>给原生界面初始化用：构造控件前就要知道深浅色，不能等状态轮询回填。</summary>
        public string UiTheme { get { return Theme(); } }

        /// <summary>
        /// 只有浏览器界面需要「页面掉线 / 关窗后自动退出」；原生窗口关闭时会显式调用 api/quit，
        /// 不能因为 10 分钟没收到页面 ping 就把窗口关掉。
        /// </summary>
        public bool AutoQuitWhenClientLost { get; set; }

        private static bool SystemIsDark()
        {
            try
            {
                object v = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "AppsUseLightTheme", 1);
                return v != null && Convert.ToInt32(v) == 0;
            }
            catch { return false; }
        }

        private Dictionary<string, object> CurrentOptions()
        {
            var d = DefaultOptions();
            foreach (var k in _settings.Map.Keys)
                if (d.ContainsKey(k) && (!string.IsNullOrEmpty(_settings.Map[k]) || EmptyOkKeys.Contains(k)))
                    d[k] = _settings.Map[k];   // 空值一般当没设置, 走默认值; 但这几个键的空值本身有意义
            // 打印样式与逐文件列走同一套规则: 用户选的路径失效时先保留原值 (下拉里标「找不到」),
            // 出图时由 StartBatch 用 BatchRunner.ResolvePlotStyle 回退默认样式并写日志, 不静默丢弃选择。
            // 默认值本来就不落盘 (SaveOptions), 程序挪位置后会自动跟着新目录走。
            string fonts = d["fontsDir"] as string;
            if (!string.IsNullOrEmpty(fonts) && !Directory.Exists(fonts)) d["fontsDir"] = DefaultOptions()["fontsDir"];
            return d;
        }

        // 路径类参数: 默认值跟着程序目录走, 用户改了别的值才保存
        private static readonly HashSet<string> PathKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ctb", "outputDir", "fontsDir" };

        // 这些键允许存空值: 参照名留空 = 整张图, 比例留空 = 按图框, ctb 留空 = 不指定样式表,
        // colWidths 留空 = 恢复默认列宽 (双击表头边界时要把存过的宽度清掉)
        private static readonly HashSet<string> EmptyOkKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "refName", "scale", "ctb", "colWidths" };

        private void SaveSettingsCore(Dictionary<string, object> body)
        {
            var o = body.ContainsKey("options") ? body["options"] as Dictionary<string, object> : null;
            SaveOptions(o);
        }

        private void SaveOptions(Dictionary<string, object> o)
        {
            if (o == null) return;
            var defs = DefaultOptions();
            foreach (var k in defs.Keys)
            {
                object v;
                if (!o.TryGetValue(k, out v) || v == null) continue;
                string s = v.ToString();
                if (s.Length == 0 && !EmptyOkKeys.Contains(k)) continue;   // 空值不覆盖已有设置
                if (k == "scale")                       // 比例存规范化后的值 (2 -> 1:2)
                {
                    string n = PlotOptions.NormalizeScale(s);
                    if (n == null) continue;
                    s = n;
                }
                // 路径类: 等于默认值就不落盘, 这样程序挪位置后仍跟着程序目录走
                if (PathKeys.Contains(k) && string.Equals(s, defs[k] as string, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.Remove(k);
                    continue;
                }
                _settings.Set(k, s);
            }
            _settings.Save();
            InvalidatePlotStyles();   // 全局 CTB 可能变了, 下拉候选要重扫
        }

        private static PlotOptions ToOptions(Dictionary<string, object> d)
        {
            var o = new PlotOptions();
            if (d == null) d = new Dictionary<string, object>();
            o.RefName = Str(d, "refName", "图框", true).Trim();
            int space = (int)Dbl(d, "space", 2);
            o.Space = space == 0 ? PlotSpace.Model : space == 1 ? PlotSpace.Layout : PlotSpace.Both;
            string fo = Str(d, "frameOrder", PlotOptions.FrameOrderDefault).Trim();
            o.FrameOrder = fo.Length > 0 ? fo : PlotOptions.FrameOrderDefault;
            int dpi = (int)Dbl(d, "dpi", PlotOptions.DpiDefault);
            o.Dpi = dpi >= 100 && dpi <= 4800 ? dpi : PlotOptions.DpiDefault;
            int paper = (int)Dbl(d, "paper", PlotOptions.DefaultPaperIndex);
            o.PaperPreset = paper >= 0 && paper < PlotOptions.PaperNames.Length ? PlotOptions.PaperNames[paper] : "A3";
            o.Portrait = (int)Dbl(d, "orientation", 0) == 1;
            o.CustomW = Dbl(d, "customW", 420);
            o.CustomH = Dbl(d, "customH", 297);
            o.Center = Bool(d, "center", false);
            o.Fit = Bool(d, "fit", false);
            o.Scale = Str(d, "scale", "", true).Trim();
            string norm = PlotOptions.NormalizeScale(o.Scale);
            if (norm == null)
                throw new ArgumentException("比例格式不对: \"" + o.Scale + "\" (应为 1:100；只写分母如 100 也可以；留空 = 按图框)");
            o.Scale = norm;
            o.OffsetX = Dbl(d, "offsetX", 0);
            o.OffsetY = Dbl(d, "offsetY", 0);
            o.Hidden = Bool(d, "hidden", false);
            o.Mono = Bool(d, "mono", false);
            o.PlotStyles = Bool(d, "plotstyles", true);
            o.CtbFile = o.PlotStyles ? Str(d, "ctb", "").Trim() : "";
            int lw = (int)Dbl(d, "lineweight", 0);
            o.ScaleLineweights = lw == 1;
            o.NoLineweights = lw == 2;
            o.OutputDir = Str(d, "outputDir", "").Trim();
            if (o.OutputDir.Length == 0) throw new Exception("输出目录不能为空");
            o.Mode = (int)Dbl(d, "mode", 0) == 1 ? OutputMode.Merged : OutputMode.PerFile;
            o.MergedName = Str(d, "mergedName", "合并输出");
            o.TimeoutSec = (int)Dbl(d, "timeout", 300);
            if (o.TimeoutSec <= 0) o.TimeoutSec = 300;
            return o;
        }

        private static string Str(Dictionary<string, object> d, string k, string def, bool emptyOk = false)
        {
            object o;
            if (d != null && d.TryGetValue(k, out o) && o != null)
            {
                string s = o.ToString();
                if (s.Length > 0 || emptyOk) return s;   // emptyOk: 空字符串是有效值 (如"留空=整张图")
            }
            return def;
        }

        private static bool Bool(Dictionary<string, object> d, string k, bool def)
        {
            object o;
            if (d != null && d.TryGetValue(k, out o) && o != null)
            {
                if (o is bool) return (bool)o;
                string s = o.ToString().ToLowerInvariant();
                if (s == "1" || s == "true") return true;
                if (s == "0" || s == "false") return false;
            }
            return def;
        }

        private static double Dbl(Dictionary<string, object> d, string k, double def)
        {
            object o;
            double v;
            if (d != null && d.TryGetValue(k, out o) && o != null &&
                double.TryParse(o.ToString(), NumberStyles.Float, CultureInfo.CurrentCulture, out v)) return v;
            return def;
        }

        // ------------------------------------------------------------ 原生对话框 / 其它

        private Dictionary<string, object> PickFiles()
        {
            var files = _dialogs.PickFiles("图纸文件 (*.dwg;*.dxf)|*.dwg;*.dxf|DWG (*.dwg)|*.dwg|DXF (*.dxf)|*.dxf|所有文件 (*.*)|*.*");
            var arr = new List<object>();
            foreach (var f in files) arr.Add(f);
            return new Dictionary<string, object> { { "ok", true }, { "paths", arr } };
        }

        private Dictionary<string, object> PickFolder()
        {
            string dir = _dialogs.PickFolder();
            return new Dictionary<string, object> { { "ok", true }, { "dir", dir ?? "" } };
        }

        private Dictionary<string, object> PickCtb()
        {
            string file = _dialogs.PickCtb();
            return new Dictionary<string, object> { { "ok", true }, { "file", file ?? "" } };
        }

        private void OpenDir(Dictionary<string, object> body)
        {
            string dir = Str(body, "dir", "").Trim();
            if (dir.Length == 0) return;
            try { Directory.CreateDirectory(dir); } catch { }
            // 别直接 Process.Start("explorer.exe", path): 部分机器上子进程会继承异常环境,
            // 弹 "explorer.exe - Application Error 0xc0000142"。走 STA 线程的 ShellExecute。
            Exception ex = _dialogs.OpenFolder(dir);
            if (ex != null) throw new Exception("无法打开输出目录: " + ex.Message);
        }

        /// <summary>打开输出文件 (列表里点输出列的路径)。</summary>
        private void OpenFile(Dictionary<string, object> body)
        {
            string path = Str(body, "path", "").Trim();
            if (path.Length == 0) throw new Exception("没有指定文件");
            if (!File.Exists(path)) throw new Exception("文件不存在: " + path);
            Exception ex = ShellOpen.Open(path);
            if (ex != null) throw new Exception("无法打开文件: " + ex.Message);
        }

        // ------------------------------------------------------------ 静态资源 (嵌入 exe)

        /// <summary>
        /// 独立帮助页: 原生界面的「帮助」按钮打开它。
        /// 旧 HTML 界面的帮助弹窗仍直接拉 help.html 片段, 两者共用同一份正文。
        /// </summary>
        private string HelpPage()
        {
            string body = Asset("help.html").Replace("__VERSION__", Version);
            return Asset("help-page.html")
                .Replace("__THEME__", Theme())
                .Replace("__VERSION__", Version)
                .Replace("__HELP__", body);
        }

        /// <summary>程序版本，取自 csproj 的 &lt;Version&gt;（如 1.0.1）。</summary>
        internal static string Version
        {
            get { return typeof(HtmlHost).Assembly.GetName().Version.ToString(3); }
        }

        internal static string Asset(string name)
        {
            var asm = typeof(HtmlHost).Assembly;
            foreach (var n in asm.GetManifestResourceNames())
            {
                if (!n.EndsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                using (var s = asm.GetManifestResourceStream(n))
                using (var sr = new StreamReader(s, Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            return "<!-- 资源缺失: " + name + " -->";
        }

        internal static byte[] AssetBytes(string name)
        {
            var asm = typeof(HtmlHost).Assembly;
            foreach (var n in asm.GetManifestResourceNames())
            {
                if (!n.EndsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                using (var s = asm.GetManifestResourceStream(n))
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            return new byte[0];
        }
    }

    /// <summary>
    /// 打开目录/文件。
    /// 关键: 本进程自己 CreateProcess(explorer.exe) 在部分机器上会 0xC0000142, 所以优先
    /// 「借已在运行的资源管理器的令牌」去开窗口, 这条路对管理员运行的程序同样有效。
    /// </summary>
    internal static class ShellOpen
    {
        // ---------------- shell32 ----------------

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ILCreateFromPath(string pszPath);

        [DllImport("shell32.dll")]
        private static extern void ILFree(IntPtr pidl);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHELLEXECUTEINFO
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpParameters;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDirectory;
            public int nShow;
            public IntPtr hInstApp;
            public IntPtr lpIDList;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpClass;
            public IntPtr hkeyClass;
            public uint dwHotKey;
            public IntPtr hIcon;
            public IntPtr hProcess;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);

        // ---------------- user32: 判断窗口有没有真的开出来 ----------------

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int max);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int max);

        private const uint SEE_MASK_NOCLOSEPROCESS = 0x00000040;
        private const uint SEE_MASK_FLAG_NO_UI = 0x00000400;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        /// <summary>目标目录的资源管理器窗口是否已经出现。</summary>
        private static bool FolderWindowShown(string dir, int ms)
        {
            string name = Path.GetFileName(dir.TrimEnd('\\', '/'));
            for (int i = 0; i <= Math.Max(0, ms) / 100; i++)
            {
                bool found = false;
                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    var cls = new StringBuilder(64);
                    if (GetClassName(h, cls, 64) == 0 || cls.ToString() != "CabinetWClass") return true;
                    var title = new StringBuilder(512);
                    if (GetWindowText(h, title, 512) == 0) return true;
                    string t = title.ToString();
                    if (t.IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (name.Length > 0 && t.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0))
                    { found = true; return false; }
                    return true;
                }, IntPtr.Zero);
                if (found) return true;
                if (i * 100 >= ms) break;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>ShellExecuteEx(带 NO_UI, 失败也不弹系统框)。</summary>
        private static bool ShellExecuteNoUi(string file, string verb)
        {
            var sei = new SHELLEXECUTEINFO();
            sei.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            sei.fMask = SEE_MASK_FLAG_NO_UI | SEE_MASK_NOCLOSEPROCESS;
            sei.lpVerb = verb;
            sei.lpFile = file;
            sei.nShow = 1;
            if (!ShellExecuteEx(ref sei))
            {
                if (sei.hProcess != IntPtr.Zero) CloseHandle(sei.hProcess);
                return false;
            }
            if (sei.hProcess != IntPtr.Zero) CloseHandle(sei.hProcess);
            return true;
        }

        /// <summary>在资源管理器里打开一个目录(带超时, 绝不卡住界面)。</summary>
        public static Exception OpenFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return new Exception("没有指定目录");
            dir = dir.Trim();
            if (dir.Length > 3) dir = dir.TrimEnd('\\', '/');
            if (!Directory.Exists(dir)) return new Exception("目录不存在: " + dir);
            if (FolderWindowShown(dir, 0)) return null;   // 已经开着, 不再重复开

            Exception error = null;
            Thread th = new Thread(new ThreadStart(delegate { error = OpenFolderCore(dir); }));
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
            if (!th.Join(8000)) error = new Exception("打开目录超时(资源管理器无响应)");
            if (error == null) return null;
            return ClipboardFallback(dir, error.Message);
        }

        /// <summary>依次尝试各种"让资源管理器打开目录"的通道, 全部失败返回带诊断信息的异常。</summary>
        private static Exception OpenFolderCore(string dir)
        {
            var errs = new List<string>();

            // 进程内 shell API: 由已在运行的资源管理器处理, 不创建 explorer.exe 子进程
            try
            {
                int hr = -1;
                IntPtr pidl = ILCreateFromPath(dir);
                if (pidl != IntPtr.Zero)
                {
                    try { hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0); }
                    finally { ILFree(pidl); }
                }
                if (FolderWindowShown(dir, 1500)) return null;
                errs.Add("ShellAPI hr=0x" + hr.ToString("X8"));
            }
            catch (Exception ex) { errs.Add("ShellAPI " + ex.Message); }

            // 不再调用 ShellExecuteEx 打开目录: 它会拉起 explorer.exe 子进程, 在本机直接 0xC0000142
            return new Exception("打开目录失败(" + string.Join("; ", errs.ToArray()) + ")");
        }

        /// <summary>用默认程序打开文件。</summary>
        public static Exception Open(string path)
        {
            try { if (ShellExecuteNoUi(path, "open")) return null; }
            catch { }

            // 兜底: 打开所在目录
            try
            {
                string parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent) && OpenFolder(parent) == null) return null;
            }
            catch { }

            return ClipboardFallback(path, null);
        }

        /// <summary>复制路径兜底，保证用户点一下总有可见结果。</summary>
        private static Exception ClipboardFallback(string path, string reason)
        {
            string why = string.IsNullOrEmpty(reason) ? "资源管理器没有响应" : reason;
            try
            {
                Clipboard.SetText(path);
                return new Exception(why + "，路径已复制到剪贴板: " + path);
            }
            catch { }
            return new Exception(why + ": " + path);
        }
    }

    /// <summary>原生文件/文件夹选择框 (浏览器拿不到真实路径, 只能服务端弹窗)。</summary>
    internal sealed class DialogPump : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEvent _ready = new ManualResetEvent(false);
        private Form _form;

        public DialogPump()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "dialogs" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.WaitOne(5000);
        }

        private void Run()
        {
            _form = new Form
            {
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.None,
                Opacity = 0,
                Size = new Size(1, 1),
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-3000, -3000)
            };
            _form.Load += delegate { _form.Hide(); };
            _ready.Set();
            Application.Run(_form);
        }

        private object Invoke(Func<object> f)
        {
            if (_form == null) return null;
            var done = new ManualResetEvent(false);
            object result = null;
            try
            {
                _form.BeginInvoke((Action)(delegate
                {
                    try { result = f(); } catch { result = null; }
                    done.Set();
                }));
            }
            catch { return null; }
            done.WaitOne(600000);
            return result;
        }

        /// <summary>
        /// 原生对话框由后台进程弹出, 而前台是浏览器窗口 —— 新窗口会被压在浏览器下面。
        /// 办法: 造一个 1x1 全透明、置顶的隐藏窗当 owner, 再用 ShowDialog(owner) 打开对话框,
        /// 对话框就落在置顶带里, 一定盖在浏览器上面。
        /// </summary>
        private Form _owner;

        private void EnsureOwner()
        {
            if (_owner != null) return;
            var scr = Screen.FromPoint(Cursor.Position);
            var wa = scr.WorkingArea;
            _owner = new Form
            {
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.None,
                Opacity = 0,
                Size = new Size(1, 1),
                StartPosition = FormStartPosition.Manual,
                Location = new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2),
                TopMost = true
            };
            _owner.Show();
        }

        public string[] PickFiles(string filter)
        {
            var r = Invoke(delegate
            {
                EnsureOwner();
                using (var dlg = new OpenFileDialog { Filter = filter, Multiselect = true })
                    return dlg.ShowDialog(_owner) == DialogResult.OK ? dlg.FileNames : new string[0];
            }) as string[];
            return r ?? new string[0];
        }

        public string PickFolder()
        {
            return Invoke(delegate
            {
                EnsureOwner();
                using (var dlg = new FolderBrowserDialog())
                    return dlg.ShowDialog(_owner) == DialogResult.OK ? dlg.SelectedPath : null;
            }) as string;
        }

        public string PickCtb()
        {
            return Invoke(delegate
            {
                EnsureOwner();
                using (var dlg = new OpenFileDialog { Filter = "打印样式表 (*.ctb;*.stb)|*.ctb;*.stb|CTB (*.ctb)|*.ctb|STB (*.stb)|*.stb|所有文件 (*.*)|*.*" })
                    return dlg.ShowDialog(_owner) == DialogResult.OK ? dlg.FileName : null;
            }) as string;
        }

        /// <summary>在 STA 线程打开目录；后台线程(HTTP 线程)直接调用 shell 可能报"拒绝访问"。</summary>
        public Exception OpenFolder(string dir)
        {
            if (_form == null) return new InvalidOperationException("对话框线程未就绪");
            Exception error = null;
            Invoke(delegate
            {
                error = ShellOpen.OpenFolder(dir);
                return null;
            });
            return error;
        }

        public void Dispose()
        {
            try { if (_form != null) _form.BeginInvoke((Action)(delegate { Application.ExitThread(); })); } catch { }
        }
    }
}

// 本程序开源免费使用，严禁转卖，否则生儿子没屁眼。
