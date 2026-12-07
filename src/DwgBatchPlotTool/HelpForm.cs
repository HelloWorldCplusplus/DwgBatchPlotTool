// DwgBatchPlotTool — 原生帮助窗口 (WinForms, 不打开浏览器)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace DwgBatchPlotTool
{
    /// <summary>帮助窗口: 左侧章节目录, 右侧帮助正文 (RichTextBox 渲染 RTF)。</summary>
    internal sealed class HelpForm : Form
    {
        private readonly bool _dark;
        private readonly ListBox _nav;
        private readonly RichTextBox _doc;
        private readonly List<HelpSection> _sections;
        private readonly List<int> _navIndex = new List<int>();
        private bool _syncing;
        private bool _built;

        private const int EM_LINESCROLL = 0x00B6;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public HelpForm(bool dark)
        {
            _dark = dark;
            Text = "使用帮助 — DWG/DXF 批量转 PDF v" + HtmlHost.Version;
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(900, 620);
            Size = new Size(1200, 900);
            BackColor = SwiftTheme.Back(dark);
            ForeColor = SwiftTheme.Text(dark);
            KeyPreview = true;
            HandleCreated += delegate { DarkTitleBar.Apply(Handle, dark); };
            KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = Ui.P(12, 10, 12, 10) };
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Ui.S(44)));
            Controls.Add(root);

            var body = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2, Margin = new Padding(0) };
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.S(258)));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.Controls.Add(body, 0, 0);

            var navCard = new CardPanel(dark) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Ui.S(8), 0), Padding = Ui.P(8, 10, 8, 8) };
            var navTitle = new Label
            {
                Text = "目录",
                Dock = DockStyle.Top,
                Height = Ui.S(24),
                Font = SwiftTheme.BodyBold,
                ForeColor = SwiftTheme.Sub(dark),
                Padding = new Padding(Ui.S(8), 0, 0, 0)
            };
            _nav = new ListBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = SwiftTheme.Card(dark),
                ForeColor = SwiftTheme.Text(dark),
                Font = SwiftTheme.Body,
                ItemHeight = Ui.S(30),
                DrawMode = DrawMode.OwnerDrawFixed,
                IntegralHeight = false,
                TabStop = false
            };
            _nav.DrawItem += DrawNavItem;
            _nav.SelectedIndexChanged += delegate { if (!_syncing && _built) GoTo(_nav.SelectedIndex); };
            navCard.Controls.Add(_nav);
            navCard.Controls.Add(navTitle);
            body.Controls.Add(navCard, 0, 0);

            var docCard = new CardPanel(dark) { Dock = DockStyle.Fill, Margin = new Padding(0), Padding = Ui.P(18, 10, 10, 10) };
            _doc = new RichTextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                ReadOnly = true,
                BackColor = SwiftTheme.Card(dark),
                ForeColor = SwiftTheme.Text(dark),
                Font = SwiftTheme.Body,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                DetectUrls = false,
                WordWrap = true,
                TabStop = false,
                ShortcutsEnabled = true
            };
            _doc.VScroll += delegate { SyncNav(); };
            docCard.Controls.Add(_doc);
            body.Controls.Add(docCard, 1, 0);

            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0, Ui.S(8), 0, 0) };
            var close = new RoundButton("关闭", dark, true) { Width = Ui.S(92), Height = Ui.S(32), Margin = new Padding(Ui.S(6), 0, 0, 0) };
            close.Click += delegate { Close(); };
            var ver = new Label
            {
                Text = "v" + HtmlHost.Version + " · 作者：唐明龙（QQ 979123550）",
                AutoSize = true,
                Font = SwiftTheme.Small,
                ForeColor = SwiftTheme.Sub(dark),
                Margin = new Padding(Ui.S(8), Ui.S(8), 0, 0)
            };
            bar.Controls.Add(close);
            bar.Controls.Add(ver);
            root.Controls.Add(bar, 0, 1);

            _sections = HelpDoc.Load();
            Shown += delegate { BuildDocument(); };
        }

        private void BuildDocument()
        {
            if (_built) return;
            _built = true;

            foreach (HelpSection s in _sections)
            {
                if (s.Title.Length == 0) continue;
                _nav.Items.Add(s.Title);
            }

            // RTF 里的 twips 按物理 dpi 换算, 这里用逻辑像素折算, 表格 / 图片才不会在 150% 缩放下超宽;
            // 再扣掉 RichEdit 自己的左右内边距和竖向滚动条, 否则表格右边框会被裁掉
            int avail = _doc.ClientSize.Width - Ui.S(28);
            int width = Math.Max(380, (int)(avail / Math.Max(1f, Ui.Scale)));
            var rtf = new HelpRtf(_dark, width * 15).Build(_sections);
            _doc.Rtf = rtf;
            _doc.Select(0, 0);
            _doc.ZoomFactor = 1f;
            MapSections();

            _syncing = true;
            if (_nav.Items.Count > 0) _nav.SelectedIndex = 0;
            _syncing = false;
        }

        /// <summary>把每个章节标题在正文里的字符位置记下来, 目录跳转 / 滚动高亮都靠它。</summary>
        private void MapSections()
        {
            _navIndex.Clear();
            int pos = 0;
            foreach (HelpSection s in _sections)
            {
                if (s.Title.Length == 0) continue;
                int idx = _doc.Find(s.Title, pos, RichTextBoxFinds.None);
                if (idx < 0) idx = pos;
                _navIndex.Add(idx);
                pos = Math.Min(_doc.TextLength, idx + s.Title.Length);
            }
        }

        private void GoTo(int index)
        {
            if (index < 0 || index >= _navIndex.Count) return;
            int at = _navIndex[index];
            int line = _doc.GetLineFromCharIndex(at);
            int top = _doc.GetLineFromCharIndex(_doc.GetCharIndexFromPosition(new Point(Ui.S(2), Ui.S(2))));
            SendMessage(_doc.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(line - top));
        }

        private void SyncNav()
        {
            if (!_built || _syncing || _navIndex.Count == 0) return;
            int top = _doc.GetCharIndexFromPosition(new Point(Ui.S(2), Ui.S(2)));
            int active = 0;
            for (int i = 0; i < _navIndex.Count; i++)
                if (_navIndex[i] <= top) active = i;
            if (active == _nav.SelectedIndex) return;
            _syncing = true;
            _nav.SelectedIndex = active;
            _syncing = false;
        }

        private void DrawNavItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var bg = new SolidBrush(selected ? SwiftTheme.Accent : SwiftTheme.Card(_dark)))
                e.Graphics.FillRectangle(bg, e.Bounds);
            var textRect = new Rectangle(e.Bounds.X + Ui.S(9), e.Bounds.Y, e.Bounds.Width - Ui.S(14), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, Convert.ToString(_nav.Items[e.Index]), SwiftTheme.Body, textRect,
                selected ? Color.White : SwiftTheme.Text(_dark),
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}
