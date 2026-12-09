using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;

namespace DwgBatchPlotTool
{
    /// <summary>
    /// 块参照扫描器: 把已加入图纸里的块参照 (参照图框名) 读出来, 供参照名下拉框挑选。
    /// 用纯 C# 解析器在进程内多线程扫描, 不再为每张图启动 ODA 引擎; 结果按文件缓存。
    /// </summary>
    internal sealed class RefScanner
    {
        private readonly Dictionary<string, List<RefInfo>> _cache =
            new Dictionary<string, List<RefInfo>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _errors =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _inFlight =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();
        private int _activeRequests;

        // 磁盘缓存: 同一批图纸下次打开不用再解析。键 = 路径, 值带大小/修改时间校验。
        private sealed class CachedRefs
        {
            public string Path = "";
            public long Size;
            public long Ticks;
            public List<RefInfo> Refs = new List<RefInfo>();
        }
        private static readonly string CacheFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "refcache.json");
        private static readonly object _diskSync = new object();
        private static readonly Dictionary<string, CachedRefs> _diskCache = LoadDiskCache();
        private static bool _diskDirty;

        /// <summary>是否有扫描在跑。</summary>
        public volatile bool Scanning;

        /// <summary>扫描结束(后台线程)时触发。</summary>
        public event Action Changed;

        /// <summary>把没读过的文件排进后台扫描, 立即返回。</summary>
        public void Request(IEnumerable<string> paths)
        {
            var pending = new List<string>();
            lock (_sync)
            {
                foreach (var p in paths)
                {
                    if (string.IsNullOrEmpty(p) || _cache.ContainsKey(p) || _inFlight.Contains(p)) continue;
                    _inFlight.Add(p);
                    pending.Add(p);
                }
            }
            if (pending.Count == 0) return;

            Interlocked.Increment(ref _activeRequests);
            Scanning = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var options = new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(4, Math.Max(2, Environment.ProcessorCount))
                    };
                    Parallel.ForEach(pending, options, delegate(string p)
                    {
                        string err;
                        var refs = ScanFile(p, out err);
                        lock (_sync) { _cache[p] = refs; _errors[p] = err; }
                        if (!string.IsNullOrEmpty(err)) OnError(p, err);
                        var changed = Changed;
                        if (changed != null) changed();
                    });
                }
                finally
                {
                    lock (_sync)
                        foreach (var p in pending) _inFlight.Remove(p);
                    if (Interlocked.Decrement(ref _activeRequests) == 0) { Scanning = false; SaveDiskCache(); }
                    var done = Changed;
                    if (done != null) done();
                }
            });
        }

        private static Dictionary<string, CachedRefs> LoadDiskCache()
        {
            try
            {
                if (!File.Exists(CacheFile)) return new Dictionary<string, CachedRefs>(StringComparer.OrdinalIgnoreCase);
                var json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                var d = json.Deserialize<Dictionary<string, CachedRefs>>(File.ReadAllText(CacheFile, System.Text.Encoding.UTF8));
                return d ?? new Dictionary<string, CachedRefs>(StringComparer.OrdinalIgnoreCase);
            }
            catch { return new Dictionary<string, CachedRefs>(StringComparer.OrdinalIgnoreCase); }
        }

        private static void SaveDiskCache()
        {
            lock (_diskSync)
            {
                if (!_diskDirty) return;
                try
                {
                    var json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
                    File.WriteAllText(CacheFile, json.Serialize(_diskCache), new System.Text.UTF8Encoding(false));
                    _diskDirty = false;
                }
                catch { }
            }
        }

        private static List<RefInfo> CachedResult(string path)
        {
            CachedRefs c;
            lock (_diskSync)
                if (!_diskCache.TryGetValue(path, out c)) return null;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || c.Size != fi.Length || c.Ticks != fi.LastWriteTimeUtc.Ticks) return null;
            }
            catch { return null; }
            return c.Refs ?? new List<RefInfo>();
        }

        private static void StoreResult(string path, List<RefInfo> refs)
        {
            try
            {
                var fi = new FileInfo(path);
                var c = new CachedRefs
                {
                    Path = path,
                    Size = fi.Exists ? fi.Length : 0,
                    Ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
                    Refs = refs
                };
                lock (_diskSync) { _diskCache[path] = c; _diskDirty = true; }
            }
            catch { }
        }

        /// <summary>进程内解析一张图纸的块参照。</summary>
        private static List<RefInfo> ScanFile(string path, out string error)
        {
            error = "";
            var cached = CachedResult(path);
            if (cached != null) return cached;

            List<RefInfo> refs = null;
            if (path.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase) && !IsBinaryDxf(path))
            {
                // DXF 是文本: 流式扫一遍即可, 不必构造整个 CAD 对象模型。
                refs = ScanDxfFast(path, out error);
            }
            if (error.Length > 0 || refs == null)
                refs = ScanWithAcadSharp(path, out error);

            if (error.Length == 0) StoreResult(path, refs);
            return refs;
        }

        private static bool IsBinaryDxf(string path)
        {
            try
            {
                var buf = new byte[24];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int n = fs.Read(buf, 0, buf.Length);
                    return System.Text.Encoding.ASCII.GetString(buf, 0, n).StartsWith("AutoCAD Binary DXF", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        /// <summary>DXF 老版本多用 GBK, 2007+ 多为 UTF-8; 先试严格 UTF-8, 不行再用系统 ANSI。</summary>
        private static System.Text.Encoding DetectDxfEncoding(string path)
        {
            try
            {
                var buf = new byte[64 * 1024];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int n = fs.Read(buf, 0, buf.Length);
                    if (n > 4) n -= 4;   // 别把末尾截断的多字节字符算成非法
                    var strict = new System.Text.UTF8Encoding(false, true);
                    strict.GetString(buf, 0, n);
                    return System.Text.Encoding.UTF8;
                }
            }
            catch { }
            return System.Text.Encoding.Default;
        }

        /// <summary>
        /// 快速扫描 ASCII DXF: 只在 BLOCKS 段记 xref 路径, 在 ENTITIES 段数 INSERT 的块名。
        /// </summary>
        private static List<RefInfo> ScanDxfFast(string path, out string error)
        {
            error = "";
            var result = new List<RefInfo>();
            var map = new Dictionary<string, RefInfo>(StringComparer.OrdinalIgnoreCase);
            var xrefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string section = "", blockName = "", blockXref = "";
            bool inBlock = false, inBlockHeader = false;
            int inserts = 0;

            using (var reader = new StreamReader(path, DetectDxfEncoding(path), true))
            {
                string codeLine;
                while ((codeLine = reader.ReadLine()) != null)
                {
                    string valLine = reader.ReadLine();
                    if (valLine == null) break;
                    string code = codeLine.Trim();
                    string val = valLine.Trim();

                    if (code == "0")
                    {
                        if (inBlock && val != "BLOCK" && val != "ENDBLK") inBlockHeader = false;
                        if (val == "SECTION") { section = ""; continue; }
                        if (val == "ENDSEC") { section = ""; inBlock = false; inBlockHeader = false; continue; }
                        if (section == "BLOCKS")
                        {
                            if (val == "BLOCK") { inBlock = true; inBlockHeader = true; blockName = ""; blockXref = ""; continue; }
                            if (val == "ENDBLK")
                            {
                                if (blockName.Length > 0 && blockXref.Length > 0) xrefs[blockName] = blockXref;
                                inBlock = false; inBlockHeader = false;
                                continue;
                            }
                        }
                        if (section == "ENTITIES" && val == "INSERT") { inserts++; continue; }
                        continue;
                    }

                    if (section == "" && code == "2") { section = val; continue; }
                    if (inBlockHeader && section == "BLOCKS")
                    {
                        if (code == "2" && blockName.Length == 0) blockName = val;
                        else if (code == "1" && blockXref.Length == 0) blockXref = val;
                        continue;
                    }
                    if (section == "ENTITIES" && code == "2" && inserts > 0)
                    {
                        inserts = 0;   // 无论名字是否有效, 这个 INSERT 已经读完
                        string name = val;
                        bool isXref = false;
                        string src;
                        if (name.Length > 0 && xrefs.TryGetValue(name, out src) && src.Length > 0)
                        {
                            name = Path.GetFileNameWithoutExtension(src);
                            isXref = true;
                        }
                        if (name.Length == 0 || name.StartsWith("*")) continue;

                        string key = (isXref ? "X:" : "B:") + name;
                        RefInfo st;
                        if (!map.TryGetValue(key, out st))
                        {
                            st = new RefInfo { Name = name, File = path, IsXref = isXref };
                            map[key] = st;
                        }
                        st.Count++;
                        if (st.Space.Length == 0) st.Space = "模型";
                    }
                }
            }

            result.AddRange(map.Values
                .OrderByDescending(r => r.Count)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase));
            return result;
        }

        private static List<RefInfo> ScanWithAcadSharp(string path, out string error)
        {
            error = "";
            var result = new List<RefInfo>();
            try
            {
                var doc = (CadDocument)DwgReader.Read(path);

                var map = new Dictionary<string, RefInfo>(StringComparer.OrdinalIgnoreCase);
                Action<IEnumerable<Entity>, string> collect = delegate(IEnumerable<Entity> entities, string space)
                {
                    foreach (var ins in entities.OfType<Insert>())
                    {
                        var br = ins.Block;
                        if (br == null) continue;
                        string source = Convert.ToString(br.Source) ?? "";
                        bool isXref = source.Length > 0;
                        string name = isXref ? Path.GetFileName(source) : (br.Name ?? "");
                        if (name.Length == 0 || name.StartsWith("*")) continue;

                        string key = (isXref ? "X:" : "B:") + name;
                        RefInfo st;
                        if (!map.TryGetValue(key, out st))
                        {
                            st = new RefInfo { Name = name, File = path, IsXref = isXref };
                            map[key] = st;
                        }
                        st.Count++;
                        if (st.Space.Length == 0) st.Space = space;
                        else if (st.Space != space && st.Space.IndexOf(space, StringComparison.Ordinal) < 0)
                            st.Space = st.Space + "," + space;
                    }
                };

                collect(doc.Entities, "模型");
                foreach (var layout in doc.Layouts)
                {
                    if (string.Equals(layout.Name, "Model", StringComparison.OrdinalIgnoreCase)) continue;
                    if (layout.AssociatedBlock != null)
                        collect(layout.AssociatedBlock.Entities, layout.Name);
                }

                result.AddRange(map.Values
                    .OrderByDescending(r => r.Count)
                    .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            return result;
        }

        /// <summary>扫描失败时回调 (文件路径, 错误原因)。</summary>
        public event Action<string, string> Error;

        private void OnError(string path, string err)
        {
            var h = Error;
            if (h != null) h(path, err);
        }

        /// <summary>最近一次扫描失败的原因 (没有则空串)。</summary>
        public string LastError()
        {
            lock (_sync)
            {
                foreach (var kv in _errors)
                    if (!string.IsNullOrEmpty(kv.Value))
                        return Path.GetFileName(kv.Key) + ": " + kv.Value;
            }
            return "";
        }

        /// <summary>忘掉所有缓存, 下次 Request 会重新读一遍。</summary>
        public void Clear()
        {
            lock (_sync) { _cache.Clear(); _errors.Clear(); _inFlight.Clear(); }
            lock (_diskSync) { _diskCache.Clear(); _diskDirty = false; }
            try { if (File.Exists(CacheFile)) File.Delete(CacheFile); } catch { }
        }

        /// <summary>同步读一个文件 (立刻要结果时用), 并进缓存。</summary>
        public List<RefInfo> ReadNow(string path, int timeoutSec, out string error)
        {
            var refs = ScanFile(path, out error);
            lock (_sync) { _cache[path] = refs; }
            return refs;
        }

        /// <summary>该文件是否已读过。</summary>
        public bool Has(string path)
        {
            lock (_sync) { return _cache.ContainsKey(path); }
        }

        /// <summary>所有参照名 (去重, 按名称排序)。</summary>
        public List<string> Names()
        {
            var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (_sync)
            {
                foreach (var kv in _cache)
                    foreach (var r in kv.Value) set.Add(r.Name);
            }
            return new List<string>(set);
        }

        /// <summary>参照行 (每行 = 某张图纸里的一个参照名), 按给定文件顺序。</summary>
        public List<RefInfo> Rows(IEnumerable<string> paths)
        {
            var rows = new List<RefInfo>();
            lock (_sync)
            {
                foreach (var p in paths)
                {
                    List<RefInfo> refs;
                    if (!_cache.TryGetValue(p, out refs)) continue;
                    rows.AddRange(refs);
                }
            }
            return rows;
        }

        /// <summary>丢掉不再需要的文件缓存。</summary>
        public void Forget(IEnumerable<string> keep)
        {
            var alive = new HashSet<string>(keep ?? new string[0], StringComparer.OrdinalIgnoreCase);
            lock (_sync)
            {
                var dead = new List<string>();
                foreach (var kv in _cache) if (!alive.Contains(kv.Key)) dead.Add(kv.Key);
                foreach (var d in dead) _cache.Remove(d);
            }
        }
    }
}

// 本程序开源免费使用，严禁转卖，否则生儿子没屁眼。
