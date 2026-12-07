// DwgBatchPlotTool — 帮助文档: 解析 ui\help.html 并用原生控件 / RTF 渲染
// 不依赖浏览器: 正文来自编译进 exe 的 help.html, 转成 RichTextBox 能吃的 RTF,
// 表格 / 图片 / 流程图都画在程序自己的窗口里。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DwgBatchPlotTool
{
    /// <summary>一段同格式的文字 (加粗 / 代码 / 灰字 / 换行)。</summary>
    internal sealed class HelpRun
    {
        public string Text = "";
        public bool Bold, Code, Muted, LineBreak;
    }

    /// <summary>帮助正文里的一个块。</summary>
    internal sealed class HelpBlock
    {
        public string Kind = "";             // "h3" "p" "ol" "ul" "table" "note" "image" "diagram" "pre"
        public string Text = "";             // h3 标题 / pre 正文
        public List<HelpRun> Runs;           // 普通段落
        public List<List<HelpRun>> Items;    // 列表项
        public List<List<HelpRun>> Header;   // 表头
        public List<List<List<HelpRun>>> Rows;
        public Image Image;
        public string Caption = "";
        public string Diagram = "";          // workflow / frames / paper
        public int Width;                    // 图片目标宽 (逻辑像素), 0 = 占满
        public bool Muted;                   // help-lead 里的灰字
        public List<List<HelpRun>> Paras;    // 提示框里的多段文字
    }

    internal sealed class HelpSection
    {
        public string Title = "";
        public readonly List<HelpBlock> Blocks = new List<HelpBlock>();
    }

    /// <summary>help.html → 章节 + 块。内容是固定的, 解析只覆盖文档里用到的标签。</summary>
    internal static class HelpDoc
    {
        public static List<HelpSection> Load()
        {
            string html = HtmlHost.Asset("help.html").Replace("__VERSION__", HtmlHost.Version);
            return Parse(html);
        }

        public static List<HelpSection> Parse(string html)
        {
            var sections = new List<HelpSection>();
            string body = ExtractDoc(html);
            body = Regex.Replace(body, "<!--.*?-->", "", RegexOptions.Singleline);

            var re = new Regex(@"<(h2|h3|p|ol|ul|table|figure|pre|div)\b([^>]*)>([\s\S]*?)</\1>", RegexOptions.IgnoreCase);
            HelpSection current = null;
            foreach (Match m in re.Matches(body))
            {
                string tag = m.Groups[1].Value.ToLowerInvariant();
                string attrs = m.Groups[2].Value;
                string inner = m.Groups[3].Value;

                if (tag == "h2")
                {
                    current = new HelpSection { Title = Plain(inner) };
                    sections.Add(current);
                    continue;
                }
                if (current == null) { current = new HelpSection(); sections.Add(current); }
                if (tag == "h3") { current.Blocks.Add(new HelpBlock { Kind = "h3", Text = Plain(inner) }); continue; }
                if (tag == "p") { AddParagraph(current, attrs, inner); continue; }
                if (tag == "ol" || tag == "ul") { current.Blocks.Add(ListBlock(tag, inner)); continue; }
                if (tag == "table") { current.Blocks.Add(TableBlock(inner)); continue; }
                if (tag == "figure") { AddFigure(current, inner); continue; }
                if (tag == "pre") { current.Blocks.Add(new HelpBlock { Kind = "pre", Text = Pre(inner) }); continue; }
                if (tag == "div" && attrs.IndexOf("help-note", StringComparison.OrdinalIgnoreCase) >= 0)
                { current.Blocks.Add(NoteBlock(inner)); continue; }
            }
            return sections;
        }

        // ------------------------------------------------------------ 块

        private static void AddParagraph(HelpSection sec, string attrs, string inner)
        {
            bool muted = attrs.IndexOf("help-lead", StringComparison.OrdinalIgnoreCase) >= 0;

            // 只有一张图 (打赏码): 当图片块
            string img = SingleImage(inner);
            if (img != null)
            {
                Image im = LoadImage(img);
                if (im == null) return;
                var b = new HelpBlock { Kind = "image", Image = im };
                var mm = Regex.Match(inner, @"style\s*=\s*""[^""]*width\s*:\s*(\d+)\s*px", RegexOptions.IgnoreCase);
                if (mm.Success) b.Width = int.Parse(mm.Groups[1].Value);
                sec.Blocks.Add(b);
                return;
            }

            var runs = TrimRuns(Runs(inner, muted));
            if (runs.Count == 0) return;
            sec.Blocks.Add(new HelpBlock { Kind = "p", Runs = runs, Muted = muted });
        }

        private static HelpBlock ListBlock(string tag, string inner)
        {
            var items = new List<List<HelpRun>>();
            foreach (Match li in Regex.Matches(inner, @"<li\b[^>]*>([\s\S]*?)</li>", RegexOptions.IgnoreCase))
            {
                var runs = TrimRuns(Runs(li.Groups[1].Value, false));
                if (runs.Count > 0) items.Add(runs);
            }
            return new HelpBlock { Kind = tag, Items = items };
        }

        private static HelpBlock TableBlock(string inner)
        {
            var header = new List<List<HelpRun>>();
            var rows = new List<List<List<HelpRun>>>();
            foreach (Match tr in Regex.Matches(inner, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
            {
                var cells = new List<List<HelpRun>>();
                bool th = false;
                foreach (Match td in Regex.Matches(tr.Groups[1].Value, @"<t([hd])\b[^>]*>([\s\S]*?)</t[hd]\s*>", RegexOptions.IgnoreCase))
                {
                    if (td.Groups[1].Value.ToLowerInvariant() == "h") th = true;
                    cells.Add(TrimRuns(Runs(td.Groups[2].Value, false)));
                }
                if (cells.Count == 0) continue;
                if (th && header.Count == 0) { header = cells; continue; }
                rows.Add(cells);
            }
            return new HelpBlock { Kind = "table", Header = header, Rows = rows };
        }

        private static HelpBlock NoteBlock(string inner)
        {
            var paras = new List<List<HelpRun>>();
            var ps = Regex.Matches(inner, @"<p\b[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase);
            if (ps.Count > 0)
            {
                foreach (Match p in ps)
                {
                    var r = TrimRuns(Runs(p.Groups[1].Value, false));
                    if (r.Count > 0) paras.Add(r);
                }
            }
            else
            {
                var r = TrimRuns(Runs(inner, false));
                if (r.Count > 0) paras.Add(r);
            }
            return new HelpBlock { Kind = "note", Paras = paras };
        }

        private static void AddFigure(HelpSection sec, string inner)
        {
            string cap = "";
            var fc = Regex.Match(inner, @"<figcaption\b[^>]*>([\s\S]*?)</figcaption>", RegexOptions.IgnoreCase);
            if (fc.Success) cap = Plain(fc.Groups[1].Value);

            string src = SingleImage(inner);
            if (src != null)
            {
                Image im = LoadImage(src);
                if (im != null) sec.Blocks.Add(new HelpBlock { Kind = "image", Image = im, Caption = cap });
                return;
            }

            // 内联 SVG 示意图: 按 aria-label 换成原生绘制
            var svg = Regex.Match(inner, @"<svg\b[^>]*\baria-label\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (!svg.Success) return;
            string label = svg.Groups[1].Value;
            string kind = null;
            if (label.IndexOf("转换流程", StringComparison.Ordinal) >= 0) kind = "workflow";
            else if (label.IndexOf("参照图框", StringComparison.Ordinal) >= 0) kind = "frames";
            else if (label.IndexOf("纸张", StringComparison.Ordinal) >= 0) kind = "paper";
            if (kind != null) sec.Blocks.Add(new HelpBlock { Kind = "diagram", Diagram = kind, Caption = cap });
        }

        // ------------------------------------------------------------ 文本

        private static List<HelpRun> Runs(string html, bool muted)
        {
            var runs = new List<HelpRun>();
            Collect(html, 0, html.Length, false, false, muted, runs);
            return runs;
        }

        private static void Collect(string html, int start, int end, bool bold, bool code, bool muted, List<HelpRun> runs)
        {
            int i = start;
            while (i < end)
            {
                int lt = html.IndexOf('<', i, end - i);
                if (lt < 0) { AddText(runs, html.Substring(i, end - i), bold, code, muted); return; }
                if (lt > i) AddText(runs, html.Substring(i, lt - i), bold, code, muted);

                int gt = html.IndexOf('>', lt + 1, end - lt - 1);
                if (gt < 0) { AddText(runs, html.Substring(lt, end - lt), bold, code, muted); return; }

                string tag = html.Substring(lt + 1, gt - lt - 1).Trim().ToLowerInvariant();
                int next = gt + 1;
                if (tag.StartsWith("br", StringComparison.Ordinal))
                {
                    runs.Add(new HelpRun { LineBreak = true });
                }
                else if (tag == "b" || tag == "strong" || tag == "code" || tag == "kbd")
                {
                    string close = "</" + tag + ">";
                    int closeAt = IndexOf(html, close, next, end);
                    if (closeAt < 0) { i = next; continue; }
                    bool b = bold || tag == "b" || tag == "strong";
                    bool c = code || tag == "code" || tag == "kbd";
                    Collect(html, next, closeAt, b, c, muted, runs);
                    next = closeAt + close.Length;
                }
                i = next;
            }
        }

        private static void AddText(List<HelpRun> runs, string raw, bool bold, bool code, bool muted)
        {
            if (raw.Length == 0) return;
            string t = WebUtility.HtmlDecode(raw).Replace('\u00A0', ' ');
            t = Regex.Replace(t, @"\s+", " ");
            if (t.Length == 0) return;
            if (runs.Count > 0)
            {
                HelpRun last = runs[runs.Count - 1];
                if (!last.LineBreak && last.Bold == bold && last.Code == code && last.Muted == muted)
                { last.Text += t; return; }
            }
            runs.Add(new HelpRun { Text = t, Bold = bold, Code = code, Muted = muted });
        }

        private static List<HelpRun> TrimRuns(List<HelpRun> runs)
        {
            if (runs.Count > 0 && !runs[0].LineBreak) runs[0].Text = runs[0].Text.TrimStart();
            if (runs.Count > 0 && !runs[runs.Count - 1].LineBreak) runs[runs.Count - 1].Text = runs[runs.Count - 1].Text.TrimEnd();
            runs.RemoveAll(delegate(HelpRun r) { return !r.LineBreak && r.Text.Length == 0; });
            return runs;
        }

        private static string Plain(string html)
        {
            string t = Regex.Replace(html, "<[^>]+>", " ");
            t = WebUtility.HtmlDecode(t).Replace('\u00A0', ' ');
            return Regex.Replace(t, @"\s+", " ").Trim();
        }

        private static string Pre(string html)
        {
            string t = WebUtility.HtmlDecode(html.Replace("\r\n", "\n"));
            return t.Trim('\n').Replace("\t", "    ");
        }

        private static int IndexOf(string s, string value, int start, int end)
        {
            int at = s.IndexOf(value, start, StringComparison.OrdinalIgnoreCase);
            return at >= 0 && at < end ? at : -1;
        }

        private static string SingleImage(string html)
        {
            var m = Regex.Match(html, @"<img\b[^>]*\bsrc\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string rest = Regex.Replace(html, "<img\b[^>]*>", "", RegexOptions.IgnoreCase);
            return Plain(rest).Length == 0 ? m.Groups[1].Value : null;
        }

        private static Image LoadImage(string name)
        {
            try
            {
                byte[] bytes = HtmlHost.AssetBytes(name);
                if (bytes.Length == 0) return null;
                using (var ms = new MemoryStream(bytes))
                using (var src = Image.FromStream(ms))
                    return new Bitmap(src);
            }
            catch { return null; }
        }

        private static string ExtractDoc(string html)
        {
            const string open = "<div class=\"help-doc\">";
            int at = html.IndexOf(open, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return html;
            int start = at + open.Length;
            int depth = 1;
            int i = start;
            while (i < html.Length && depth > 0)
            {
                int lt = html.IndexOf('<', i);
                if (lt < 0) break;
                int gt = html.IndexOf('>', lt + 1);
                if (gt < 0) break;
                string tag = html.Substring(lt + 1, gt - lt - 1).Trim().ToLowerInvariant();
                if (tag.StartsWith("div", StringComparison.Ordinal)) depth++;
                else if (tag == "/div") depth--;
                i = gt + 1;
                if (depth == 0) return html.Substring(start, lt - start);
            }
            return html.Substring(start);
        }
    }

    /// <summary>把解析出来的章节转成 RichTextBox 的 RTF。</summary>
    internal sealed class HelpRtf
    {
        private readonly StringBuilder _sb = new StringBuilder();
        private readonly bool _dark;
        private readonly int _widthTw;

        public HelpRtf(bool dark, int widthTw)
        {
            _dark = dark;
            _widthTw = Math.Max(4000, widthTw);
        }

        public string Build(List<HelpSection> sections)
        {
            Header();
            foreach (HelpSection s in sections)
            {
                Heading(s.Title);
                foreach (HelpBlock b in s.Blocks) Emit(b);
            }
            _sb.Append('}');
            return _sb.ToString();
        }

        // ------------------------------------------------------------ 头部

        private void Header()
        {
            Color text = SwiftTheme.Text(_dark), sub = SwiftTheme.Sub(_dark), sep = SwiftTheme.Sep(_dark), fill = SwiftTheme.Fill(_dark);
            _sb.Append(@"{\rtf1\ansi\ansicpg936\uc1\deff0");
            _sb.Append(@"{\fonttbl{\f0\fnil\fcharset134 Microsoft YaHei UI;}{\f1\fmodern\fcharset134 Consolas;}}");
            _sb.Append(@"{\colortbl ;");
            _sb.Append(Rgb(text)).Append(';');
            _sb.Append(Rgb(sub)).Append(';');
            _sb.Append(Rgb(SwiftTheme.Accent)).Append(';');
            _sb.Append(Rgb(sep)).Append(';');
            _sb.Append(Rgb(fill)).Append(';');
            _sb.Append(Rgb(fill)).Append(';');
            _sb.Append(@"}");
            _sb.Append(@"\viewkind4\widowctrl\f0\fs21\cf1");
        }

        private static string Rgb(Color c)
        {
            return @"\red" + c.R + @"\green" + c.G + @"\blue" + c.B;
        }

        // ------------------------------------------------------------ 块

        private void Heading(string title)
        {
            _sb.Append(@"\pard\sb360\sa160\brdrb\brdrs\brdrw10\brdrcf4\f0\b\fs30\cf1 ");
            _sb.Append(Esc(title));
            _sb.Append(@"\b0\par");
        }

        private void Emit(HelpBlock b)
        {
            switch (b.Kind)
            {
                case "h3":
                    Para(@"\sb240\sa100\b\fs24", Esc(b.Text) + @"\b0");
                    break;
                case "p":
                    Para((b.Muted ? @"\cf2" : "") + @"\sa120", Runs(b.Runs));
                    break;
                case "ul":
                    Bullets(b.Items, false);
                    break;
                case "ol":
                    Bullets(b.Items, true);
                    break;
                case "table":
                    Table(b);
                    break;
                case "note":
                    Note(b);
                    break;
                case "pre":
                    Para(@"\li320\ri200\sb80\sa180\f1\fs18\cf2", Esc(b.Text));
                    break;
                case "image":
                    Picture(b.Image, b.Caption, b.Width);
                    break;
                case "diagram":
                    Picture(HelpDiagram.Draw(b.Diagram, Math.Max(320, _widthTw / 15), _dark), b.Caption, 0);
                    break;
            }
        }

        private void Para(string props, string content)
        {
            _sb.Append(@"\pard\slmult1\sl-320").Append(props).Append(' ').Append(content).Append(@"\par");
        }

        private void Bullets(List<List<HelpRun>> items, bool ordered)
        {
            for (int i = 0; i < items.Count; i++)
            {
                string mark = ordered ? (i + 1).ToString() + ".  " : "•  ";
                Para(@"\li460\fi-280\sa70", Esc(mark) + Runs(items[i]));
            }
        }

        private void Note(HelpBlock b)
        {
            if (b.Paras == null) return;
            for (int i = 0; i < b.Paras.Count; i++)
            {
                int sb = i == 0 ? 140 : 50;
                int sa = i == b.Paras.Count - 1 ? 180 : 50;
                Para(@"\li300\ri220\sb" + sb + @"\sa" + sa + @"\cbpat5\brdrl\brdrs\brdrw30\brdrcf3", Runs(b.Paras[i]));
            }
        }

        private void Table(HelpBlock b)
        {
            List<List<HelpRun>> header = b.Header != null && b.Header.Count > 0 ? b.Header : null;
            if (header != null) Row(header, true);
            foreach (List<List<HelpRun>> r in b.Rows) Row(r, false);
            _sb.Append(@"\pard\sa140\par");
        }

        private void Row(List<List<HelpRun>> cells, bool head)
        {
            int n = Math.Max(1, cells.Count);
            int first = n == 2 ? (int)(_widthTw * 0.28) : _widthTw / n;
            _sb.Append(@"\trowd\trgaph108\trleft0");
            int x = 0;
            for (int i = 0; i < n; i++)
            {
                x += i == 0 && n == 2 ? first : (_widthTw - x) / (n - i);
                _sb.Append(@"\clvertalt\clbrdrt\brdrs\brdrw10\brdrcf4\clbrdrl\brdrs\brdrw10\brdrcf4");
                _sb.Append(@"\clbrdrb\brdrs\brdrw10\brdrcf4\clbrdrr\brdrs\brdrw10\brdrcf4");
                if (head) _sb.Append(@"\clcbpat6");
                _sb.Append(@"\cellx").Append(x);
            }
            for (int i = 0; i < n; i++)
            {
                _sb.Append(@"\pard\intbl\f0\fs19\cf1\sa50");
                if (head) _sb.Append(@"\b");
                _sb.Append(Runs(i < cells.Count ? cells[i] : new List<HelpRun>()));
                if (head) _sb.Append(@"\b0");
                _sb.Append(@"\cell");
            }
            _sb.Append(@"\row");
        }

        private void Picture(Image img, string caption, int targetPx)
        {
            if (img == null) return;
            int maxTw = _widthTw - 260;
            int goal = targetPx > 0 ? Math.Min(targetPx * 15, maxTw) : maxTw;
            int goalPx = Math.Max(80, (int)Math.Round(goal / 15.0));
            int goalH = (int)Math.Round((double)goal * img.Height / img.Width);

            // RichTextBox 只认 DIB 位图 (pngblip/jpegblip 会静默丢图), 所以先缩到显示宽度再转 24 位 DIB
            Image scaled = Resize(img, goalPx);
            byte[] dib = Dib(scaled);

            _sb.Append(@"\pard\qc\sb160\sa40");
            _sb.Append(@"{\pict\dibitmap0\picw").Append(scaled.Width).Append(@"\pich").Append(scaled.Height);
            _sb.Append(@"\picwgoal").Append(goal).Append(@"\pichgoal").Append(goalH).Append(' ');
            _sb.Append(Hex(dib)).Append('}');
            _sb.Append(@"\par");
            if (!string.IsNullOrEmpty(caption)) Para(@"\qc\sa240\f0\fs18\cf2", Esc(caption));
        }

        private static Image Resize(Image src, int width)
        {
            try
            {
                int height = Math.Max(1, (int)Math.Round((double)src.Height * width / src.Width));
                var bmp = new Bitmap(width, height);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(src, new Rectangle(0, 0, width, height));
                }
                return bmp;
            }
            catch { return src; }
        }

        /// <summary>24 位 DIB (BITMAPINFOHEADER + 自底向上的像素), 给 RTF 的 \dibitmap0 用。</summary>
        private static byte[] Dib(Image src)
        {
            using (var bmp = new Bitmap(Math.Max(1, src.Width), Math.Max(1, src.Height), PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    g.DrawImage(src, new Rectangle(0, 0, bmp.Width, bmp.Height));
                }

                int w = bmp.Width, h = bmp.Height, stride = ((w * 3 + 3) / 4) * 4;
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    using (var ms = new MemoryStream(stride * h + 64))
                    using (var bw = new BinaryWriter(ms))
                    {
                        bw.Write(40); bw.Write(w); bw.Write(h);
                        bw.Write((short)1); bw.Write((short)24);
                        bw.Write(0); bw.Write(stride * h);
                        bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
                        var row = new byte[stride];
                        for (int y = h - 1; y >= 0; y--)
                        {
                            Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, stride);
                            bw.Write(row);
                        }
                        bw.Flush();
                        return ms.ToArray();
                    }
                }
                finally { bmp.UnlockBits(data); }
            }
        }

        private static string Hex(byte[] data)
        {
            var sb = new StringBuilder(data.Length * 2);
            foreach (byte b in data) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        // ------------------------------------------------------------ 文字

        private static string Runs(List<HelpRun> runs)
        {
            var sb = new StringBuilder();
            if (runs == null) return "";
            foreach (HelpRun r in runs)
            {
                if (r.LineBreak) { sb.Append(@"\line "); continue; }
                string text = Esc(r.Text);
                if (text.Length == 0) continue;
                string style = "";
                if (r.Bold) style += @"\b";
                if (r.Code) style += @"\f1\cf3";
                else if (r.Muted) style += @"\cf2";
                if (style.Length > 0) sb.Append('{').Append(style).Append(' ').Append(text).Append('}');
                else sb.Append(text);
            }
            return sb.ToString();
        }

        private static string Esc(string s)
        {
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                if (c == '\\' || c == '{' || c == '}') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append(@"\line ");
                else if (c == '\r') continue;
                else if (c == '\t') sb.Append(@"\tab ");
                else if (c == '\u00A0') sb.Append(' ');
                else if (c > 127)
                    sb.Append(@"\u").Append((int)c > 32767 ? (int)c - 65536 : (int)c).Append('?');
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }

    /// <summary>帮助里的三张示意图: 用 GDI+ 直接画, 不再走 SVG。</summary>
    internal static class HelpDiagram
    {
        public static Bitmap Draw(string kind, int logicalWidth, bool dark)
        {
            float s = Math.Max(0.35f, logicalWidth * Ui.Scale / 1000f);
            // 画布高度贴合内容: workflow 的方块画到 y=102, 留一点下边距即可, 否则图片底下会空出一大块
            int h = (int)Math.Round((kind == "workflow" ? 118 : 270) * s);
            var bmp = new Bitmap(Math.Max(320, (int)(1000 * s)), Math.Max(40, h));
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.Clear(SwiftTheme.Card(dark));
                g.ScaleTransform(s, s);

                Color text = SwiftTheme.Text(dark), sub = SwiftTheme.Sub(dark);
                Color border = SwiftTheme.Sep(dark), fill = SwiftTheme.Fill(dark), accent = SwiftTheme.Accent;
                using (var fTitle = new Font("Microsoft YaHei UI", 15f * 0.75f, FontStyle.Regular, GraphicsUnit.Point))
                using (var fSub = new Font("Microsoft YaHei UI", 11f * 0.75f, FontStyle.Regular, GraphicsUnit.Point))
                using (var fBold = new Font("Microsoft YaHei UI", 15f * 0.75f, FontStyle.Bold, GraphicsUnit.Point))
                {
                    if (kind == "workflow") Workflow(g, text, sub, border, fill, fTitle, fSub);
                    else if (kind == "frames") Frames(g, text, sub, border, fill, accent, fTitle, fSub, fBold);
                    else Paper(g, text, sub, border, fill, fTitle, fSub, fBold);
                }
            }
            return bmp;
        }

        private static void Workflow(Graphics g, Color text, Color sub, Color border, Color fill, Font fTitle, Font fSub)
        {
            string[] titles = { "① 添加文件", "② 识别参照", "③ 开始转换", "④ 引擎出图", "⑤ 输出 PDF" };
            string[] subs = { ".dwg / .dxf", "填入参照名", "逐文件出图", "ODA 子进程", "单个 / 合并" };
            int[] xs = { 8, 206, 404, 602, 800 };
            int[] ws = { 176, 176, 176, 176, 192 };
            for (int i = 0; i < xs.Length; i++)
            {
                var r = new RectangleF(xs[i], 26, ws[i], 76);
                using (var path = Round(r, 6))
                using (var b = new SolidBrush(fill))
                using (var p = new Pen(border))
                { g.FillPath(b, path); g.DrawPath(p, path); }
                Center(g, titles[i], fTitle, text, r.X, r.Y + 10, r.Width, 24);
                Center(g, subs[i], fSub, sub, r.X, r.Y + 44, r.Width, 20);
            }
            for (int i = 0; i < 4; i++)
                Arrow(g, xs[i] + ws[i] + 4, 64, xs[i + 1] - 6, 64, sub);
        }

        private static void Frames(Graphics g, Color text, Color sub, Color border, Color fill, Color accent,
            Font fTitle, Font fSub, Font fBold)
        {
            Left(g, "图纸", fBold, text, 16, 12);
            DrawRect(g, 16, 38, 420, 196, fill, border);
            Frame(g, 46, 66, 140, 70, "图框 A", "块参照_1", text, sub, accent, fill, fTitle, fSub);
            Frame(g, 266, 66, 140, 70, "图框 B", "块参照_2", text, sub, accent, fill, fTitle, fSub);
            Frame(g, 46, 156, 140, 58, "图框 C", "块参照_3", text, sub, accent, fill, fTitle, fSub);
            Arrow(g, 446, 136, 524, 136, sub);
            Center(g, "按参照名过滤", fSub, sub, 430, 108, 120, 20);
            Left(g, "输出 PDF（3 页）", fBold, text, 540, 12);
            for (int i = 0; i < 3; i++)
            {
                int x = 540 + i * 136;
                DrawRect(g, x, 52, 120, 170, fill, border);
                Center(g, "第 " + (i + 1) + " 页", fSub, sub, x, 122, 120, 20);
            }
        }

        private static void Paper(Graphics g, Color text, Color sub, Color border, Color fill, Font fTitle, Font fSub, Font fBold)
        {
            Center(g, "横向（默认）", fTitle, text, 50, 16, 210, 22);
            DrawRect(g, 50, 56, 210, 149, fill, border);
            Center(g, "420 × 297", fSub, text, 50, 110, 210, 22);
            Center(g, "A3", fSub, sub, 50, 132, 210, 20);

            Center(g, "纵向", fTitle, text, 320, 16, 149, 22);
            DrawRect(g, 320, 42, 149, 210, fill, border);
            Center(g, "297 × 420", fSub, text, 320, 126, 149, 22);
            Center(g, "A3", fSub, sub, 320, 148, 149, 20);

            Left(g, "要点", fBold, text, 520, 14);
            string[] lines =
            {
                "· 页面大小 = 布局里的纸张，",
                "  引擎会改成你选的规格；",
                "· 留白 = 打印机页边距",
                "  （约 7.5 / 20 mm）",
                "  图框铺满可打印区；",
                "· 「按图框」= 不指定纸张，",
                "  由长宽比决定：",
                "  长边 420mm ≈ A3。",
            };
            for (int i = 0; i < lines.Length; i++) Left(g, lines[i], fSub, sub, 520, 38 + i * 24);
        }

        // ------------------------------------------------------------ 小工具

        private static void Frame(Graphics g, int x, int y, int w, int h, string title, string sub,
            Color text, Color muted, Color accent, Color fill, Font fTitle, Font fSub)
        {
            var r = new RectangleF(x, y, w, h);
            using (var path = Round(r, 3))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(accent))
            { g.FillPath(b, path); g.DrawPath(p, path); }
            Center(g, title, fTitle, text, x, y + h / 2 - 20, w, 20);
            Center(g, sub, fSub, muted, x, y + h / 2 + 2, w, 18);
        }

        private static void DrawRect(Graphics g, int x, int y, int w, int h, Color fill, Color border)
        {
            var r = new RectangleF(x, y, w, h);
            using (var path = Round(r, 3))
            using (var b = new SolidBrush(fill))
            using (var p = new Pen(border))
            { g.FillPath(b, path); g.DrawPath(p, path); }
        }

        private static void Arrow(Graphics g, int x1, int y1, int x2, int y2, Color color)
        {
            using (var p = new Pen(color, 1.6f))
            using (var b = new SolidBrush(color))
            {
                g.DrawLine(p, x1, y1, x2 - 8, y2);
                g.FillPolygon(b, new PointF[] { new PointF(x2, y2), new PointF(x2 - 10, y2 - 6), new PointF(x2 - 10, y2 + 6) });
            }
        }

        private static void Center(Graphics g, string text, Font f, Color c, float x, float y, float w, float h)
        {
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                g.DrawString(text, f, b, new RectangleF(x, y, w, h), sf);
        }

        private static void Left(Graphics g, string text, Font f, Color c, float x, float y)
        {
            using (var b = new SolidBrush(c))
                g.DrawString(text, f, b, x, y);
        }

        private static GraphicsPath Round(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
