// DwgBatchPlotTool — SwiftUI 风格原生控件
// 圆角卡片 / 按钮 / 输入控件 / 分组标题, 统一配色与间距。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DwgBatchPlotTool
{
    /// <summary>SwiftUI 风格的配色常量 (浅色 / 深色)。</summary>
    internal static class SwiftTheme
    {
        // 浅色
        public static readonly Color LBack = Color.FromArgb(242, 242, 247);
        public static readonly Color LCard = Color.White;
        public static readonly Color LText = Color.FromArgb(28, 28, 30);
        public static readonly Color LSub = Color.FromArgb(134, 134, 139);
        public static readonly Color LSep = Color.FromArgb(227, 227, 231);
        public static readonly Color LSoftSep = Color.FromArgb(236, 236, 240);
        public static readonly Color LFill = Color.FromArgb(247, 247, 250);

        // 深色
        public static readonly Color DBack = Color.FromArgb(28, 28, 30);
        public static readonly Color DCard = Color.FromArgb(44, 44, 46);
        public static readonly Color DText = Color.FromArgb(242, 242, 247);
        public static readonly Color DSub = Color.FromArgb(152, 152, 157);
        public static readonly Color DSep = Color.FromArgb(72, 72, 74);
        public static readonly Color DSoftSep = Color.FromArgb(58, 58, 60);
        public static readonly Color DFill = Color.FromArgb(58, 58, 60);

        public static readonly Color Accent = Color.FromArgb(0, 122, 255);
        public static readonly Color AccentHover = Color.FromArgb(20, 140, 255);
        public static readonly Color Green = Color.FromArgb(48, 190, 110);
        public static readonly Color Red = Color.FromArgb(255, 69, 58);
        public static readonly Font Body = new Font("Segoe UI", 9F);
        public static readonly Font BodyBold = new Font("Segoe UI", 9F, FontStyle.Bold);
        public static readonly Font Title = new Font("Segoe UI Semibold", 11F);
        public static readonly Font Small = new Font("Segoe UI", 8F);
        public static readonly Font Mono = new Font("Consolas", 9F);

        public static Color Back(bool dark) { return dark ? DBack : LBack; }
        public static Color Card(bool dark) { return dark ? DCard : LCard; }
        public static Color Text(bool dark) { return dark ? DText : LText; }
        public static Color Sub(bool dark) { return dark ? DSub : LSub; }
        public static Color Sep(bool dark) { return dark ? DSep : LSep; }
        public static Color SoftSep(bool dark) { return dark ? DSoftSep : LSoftSep; }
        public static Color Fill(bool dark) { return dark ? DFill : LFill; }
    }

    /// <summary>按屏幕 DPI 缩放界面里的固定像素 (96 dpi 时倍率为 1)。</summary>
    internal static class Ui
    {
        public static readonly float Scale;

        static Ui()
        {
            try
            {
                // 进程是系统级 DPI 感知的, 屏幕 DC 的 DpiX 就是实际缩放后的 DPI
                using (var g = Graphics.FromHwnd(IntPtr.Zero))
                    Scale = Math.Max(1f, g.DpiX / 96f);
            }
            catch { Scale = 1f; }
        }

        public static int S(int v) { return (int)Math.Round(v * Scale, MidpointRounding.AwayFromZero); }

        public static Padding P(int l, int t, int r, int b) { return new Padding(S(l), S(t), S(r), S(b)); }
    }

    /// <summary>让系统标题栏跟随界面主题: 深色时用 DWM 深色标题栏, Win11 上再把配色对齐窗口本体。</summary>
    internal static class DarkTitleBar
    {
        [System.Runtime.InteropServices.DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, int flags);

        private const int ImmersiveDarkMode = 20;     // Win10 20H1+ / Win11
        private const int ImmersiveDarkModeOld = 19;  // Win10 1809 ~ 1903 只有 19
        private const int BorderColor = 34;           // 以下三个仅 Win11 生效
        private const int CaptionColor = 35;
        private const int TextColor = 36;
        private const int ColorDefault = unchecked((int)0xFFFFFFFF);
        private const int SWP_FRAME_ONLY = 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020;

        public static void Apply(IntPtr hwnd, bool dark)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int on = dark ? 1 : 0;
                if (DwmSetWindowAttribute(hwnd, ImmersiveDarkMode, ref on, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, ImmersiveDarkModeOld, ref on, sizeof(int));

                // 自定义标题栏配色: 浅色交还系统默认, 深色则和窗口底色保持一致
                int caption = dark ? ColorRef(SwiftTheme.DBack) : ColorDefault;
                int text = dark ? ColorRef(SwiftTheme.DText) : ColorDefault;
                int border = dark ? ColorRef(SwiftTheme.DSep) : ColorDefault;
                DwmSetWindowAttribute(hwnd, CaptionColor, ref caption, sizeof(int));
                DwmSetWindowAttribute(hwnd, TextColor, ref text, sizeof(int));
                DwmSetWindowAttribute(hwnd, BorderColor, ref border, sizeof(int));

                // 切换主题时标题栏不一定自己重画, 强制重算非客户区
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_FRAME_ONLY);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private static int ColorRef(Color c) { return c.R | (c.G << 8) | (c.B << 16); }
    }

    /// <summary>深色主题下的原生控件绘制辅助 (下拉项、勾选框、单选框、箭头)。</summary>
    internal static class ThemeDraw
    {
        [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
        private static extern int SetWindowTheme(IntPtr hWnd, string subApp, string subId);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ValidateRect(IntPtr hWnd, IntPtr rect);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int crColor);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern int SetTextColor(IntPtr hdc, int crColor);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern int SetBkColor(IntPtr hdc, int crColor);

        private const int WM_PAINT = 0x000F;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_NCPAINT = 0x0085;
        private const int WM_CTLCOLOREDIT = 0x0119;
        private const int WM_CTLCOLORLISTBOX = 0x0137;
        private const uint RDW_INVALIDATE = 0x0001;
        private const uint RDW_ALLCHILDREN = 0x0080;
        private const uint RDW_UPDATENOW = 0x0100;

        public static void Validate(IntPtr handle)
        {
            if (handle != IntPtr.Zero) ValidateRect(handle, IntPtr.Zero);
        }

        /// <summary>让原生 ComboBox / Edit 连同下拉按钮一起走系统深色主题。</summary>
        public static void UseDarkTheme(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            try { SetWindowTheme(handle, "DarkMode_CFD", null); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        /// <summary>让 AutoScroll 面板 / 表格的原生滚动条跟随深色主题 (Win10 1809+)。</summary>
        public static void DarkScrollbar(Control c)
        {
            if (c == null) return;
            // Panel 的滚动条属于自身窗口, DataGridView 的滚动条则是独立的子控件。
            // 两者都要设置, 否则深色表格里仍会露出系统浅色滚动条。
            ApplyScrollbarTheme(c);
            c.HandleCreated += delegate
            {
                ApplyScrollbarTheme(c);
                HookChildScrollbars(c);
            };
            c.ControlAdded += delegate(object sender, ControlEventArgs e) { HookChildScrollbars(e.Control); };
            HookChildScrollbars(c);
        }

        private static void HookChildScrollbars(Control parent)
        {
            if (parent == null) return;
            var bar = parent as ScrollBar;
            if (bar != null)
            {
                if (bar.IsHandleCreated) ApplyScrollbarTheme(bar.Handle);
                else bar.HandleCreated += delegate(object sender, EventArgs e) { ApplyScrollbarTheme(((Control)sender).Handle); };
                return;
            }
            foreach (Control child in parent.Controls) HookChildScrollbars(child);
        }

        private static void ApplyScrollbarTheme(Control c)
        {
            if (c != null && c.IsHandleCreated && !c.IsDisposed) ApplyScrollbarTheme(c.Handle);
        }

        private static void ApplyScrollbarTheme(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            try
            {
                SetWindowTheme(handle, "DarkMode_Explorer", null);
                RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public static void Check(Graphics g, Rectangle box, bool? state, Color fill, Color border, Color mark)
        {
            var mode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                using (var path = CardPanel.RoundRect(box, Math.Max(2, box.Width / 4)))
                {
                    using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                    using (var pen = new Pen(border)) g.DrawPath(pen, path);
                }
                if (state == true) Tick(g, box, mark);
            }
            finally { g.SmoothingMode = mode; }
        }

        /// <summary>对勾: 折点与线宽都按方框比例取, 方框随 DPI 变大时勾也跟着变大。</summary>
        private static void Tick(Graphics g, Rectangle box, Color color)
        {
            float w = box.Width;
            using (var pen = new Pen(color, Math.Max(1.6f, w * 0.15f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new[]
                {
                    new PointF(box.Left + w * 0.26f, box.Top + w * 0.53f),
                    new PointF(box.Left + w * 0.44f, box.Top + w * 0.71f),
                    new PointF(box.Left + w * 0.77f, box.Top + w * 0.31f)
                });
            }
        }

        public static void Radio(Graphics g, Rectangle box, bool? state, Color fill, Color border, Color mark)
        {
            var mode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                using (var brush = new SolidBrush(fill)) g.FillEllipse(brush, box);
                using (var pen = new Pen(border)) g.DrawEllipse(pen, box);
                if (state == true)
                {
                    // 白点直径按 40% 走, 小的 13px 方框和 DPI 放大后的方框看着一样协调
                    float inset = box.Width * 0.3f;
                    var dot = new RectangleF(box.Left + inset, box.Top + inset, box.Width - inset * 2, box.Height - inset * 2);
                    using (var brush = new SolidBrush(mark)) g.FillEllipse(brush, dot);
                }
            }
            finally { g.SmoothingMode = mode; }
        }

        public static void Chevron(Graphics g, Rectangle r, Color color, bool open)
        {
            int cx = r.Left + r.Width / 2;
            int cy = r.Top + r.Height / 2;
            using (var pen = new Pen(color, 1.4f))
            {
                if (open)
                {
                    g.DrawLine(pen, cx - 4, cy - 1, cx, cy - 5);
                    g.DrawLine(pen, cx, cy - 5, cx + 4, cy - 1);
                }
                else
                {
                    g.DrawLine(pen, cx - 4, cy - 1, cx, cy + 3);
                    g.DrawLine(pen, cx, cy + 3, cx + 4, cy - 1);
                }
            }
        }

        public static void ComboItem(DrawItemEventArgs e, string text, Font font, bool dark, bool enabled)
        {
            if (e.Index < 0) return;
            Color bg = (e.State & DrawItemState.Selected) != 0
                ? (enabled ? SwiftTheme.Accent : SwiftTheme.Fill(dark))
                : SwiftTheme.Card(dark);
            Color fg = (e.State & DrawItemState.Selected) != 0 && enabled
                ? Color.White
                : (enabled ? SwiftTheme.Text(dark) : SwiftTheme.Sub(dark));
            using (var brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, e.Bounds);
            TextRenderer.DrawText(e.Graphics, text ?? "", font ?? SwiftTheme.Body,
                new Rectangle(e.Bounds.Left + 6, e.Bounds.Top, e.Bounds.Width - 12, e.Bounds.Height),
                fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        /// <summary>给 DataGridView 编辑态 / 普通 ComboBox 套上深色下拉样式。</summary>
        public static void ThemeCombo(ComboBox cb, bool dark)
        {
            cb.FlatStyle = FlatStyle.Flat;
            cb.BackColor = SwiftTheme.Card(dark);
            cb.ForeColor = SwiftTheme.Text(dark);
            var old = cb.Tag as ComboThemeState;
            if (old != null)
            {
                cb.DrawItem -= old.Handler;
                if (old.HandleCreated != null) cb.HandleCreated -= old.HandleCreated;
                if (old.Painter != null) old.Painter.Detach();
            }
            var state = new ComboThemeState(dark);
            state.Handler = delegate(object sender, DrawItemEventArgs e)
            {
                var c = sender as ComboBox;
                if (c == null || e.Index < 0 || e.Index >= c.Items.Count) return;
                ComboItem(e, c.GetItemText(c.Items[e.Index]), c.Font, dark, c.Enabled);
            };
            cb.Tag = state;
            cb.DrawMode = DrawMode.OwnerDrawFixed;
            cb.DrawItem += state.Handler;
            if (dark)
            {
                Action hook = delegate
                {
                    UseDarkTheme(cb.Handle);
                    state.Painter = new ComboPainter(cb, dark);
                    state.Painter.AssignHandle(cb.Handle);
                };
                if (cb.IsHandleCreated) hook();
                else
                {
                    state.HandleCreated = delegate { hook(); };
                    cb.HandleCreated += state.HandleCreated;
                }
            }
        }

        private sealed class ComboThemeState
        {
            public readonly bool Dark;
            public DrawItemEventHandler Handler;
            public EventHandler HandleCreated;
            public ComboPainter Painter;
            public ComboThemeState(bool dark) { Dark = dark; }
        }

        /// <summary>完整接管 ComboBox 的绘制：包括文本区、边框和右侧按钮。</summary>
        internal sealed class ComboPainter : NativeWindow
        {
            private readonly ComboBox _cb;
            private readonly bool _dark;
            private IntPtr _brush;

            public ComboPainter(ComboBox cb, bool dark)
            {
                _cb = cb;
                _dark = dark;
                _brush = CreateSolidBrush(ColorTranslator.ToWin32(SwiftTheme.Card(dark)));
            }

            public void Detach()
            {
                try { ReleaseHandle(); }
                catch (InvalidOperationException) { }
                if (_brush != IntPtr.Zero) { DeleteObject(_brush); _brush = IntPtr.Zero; }
            }

            protected override void WndProc(ref Message m)
            {
                switch (m.Msg)
                {
                    case WM_ERASEBKGND:
                        m.Result = (IntPtr)1;
                        return;
                    case WM_NCPAINT:
                        m.Result = IntPtr.Zero;
                        return;
                    case WM_CTLCOLOREDIT:
                    case WM_CTLCOLORLISTBOX:
                        SetTextColor(m.WParam, ColorTranslator.ToWin32(
                            _cb.Enabled ? SwiftTheme.Text(_dark) : SwiftTheme.Sub(_dark)));
                        SetBkColor(m.WParam, ColorTranslator.ToWin32(SwiftTheme.Card(_dark)));
                        m.Result = _brush;
                        return;
                    case WM_PAINT:
                        using (var g = Graphics.FromHwnd(Handle)) Paint(g);
                        ValidateRect(Handle, IntPtr.Zero);
                        m.Result = IntPtr.Zero;
                        return;
                }
                base.WndProc(ref m);
            }

            private void Paint(Graphics g)
            {
                var size = _cb.ClientSize;
                if (size.Width <= 0 || size.Height <= 0) return;

                using (var bg = new SolidBrush(SwiftTheme.Card(_dark)))
                    g.FillRectangle(bg, new Rectangle(0, 0, size.Width, size.Height));

                int capW = Math.Min(18, Math.Max(12, size.Height - 4));
                var textRect = new Rectangle(5, 0, Math.Max(1, size.Width - capW - 8), size.Height);
                if (_cb.DropDownStyle == ComboBoxStyle.DropDownList)
                {
                    TextRenderer.DrawText(g, _cb.Text, _cb.Font, textRect,
                        _cb.Enabled ? SwiftTheme.Text(_dark) : SwiftTheme.Sub(_dark),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                }

                var cap = new Rectangle(size.Width - capW, 1, capW - 1, size.Height - 2);
                using (var brush = new SolidBrush(SwiftTheme.Card(_dark))) g.FillRectangle(brush, cap);
                using (var path = CardPanel.RoundRect(new Rectangle(0, 0, size.Width - 1, size.Height - 1), 6))
                using (var pen = new Pen(SwiftTheme.SoftSep(_dark))) g.DrawPath(pen, path);
                using (var pen = new Pen(SwiftTheme.SoftSep(_dark)))
                    g.DrawLine(pen, cap.Left, 2, cap.Left, size.Height - 2);
                Chevron(g, cap, SwiftTheme.Sub(_dark), _cb.DroppedDown);
            }
        }
    }

    /// <summary>圆角卡片容器 (带细边框, 模拟 SwiftUI 的 Grouped 样式)。</summary>
    internal sealed class CardPanel : Panel
    {
        private readonly bool _dark;
        public CardPanel(bool dark)
        {
            _dark = dark;
            BackColor = SwiftTheme.Card(dark);
            Padding = Ui.P(10, 6, 10, 6);
            Margin = Ui.P(0, 0, 0, 6);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = RoundRect(rect, Ui.S(12)))
            {
                Region = new Region(path);
                using (var pen = new Pen(SwiftTheme.SoftSep(_dark), 1))
                    e.Graphics.DrawPath(pen, path);
            }
        }

        internal static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            if (r.Width < d || r.Height < d) radius = Math.Max(1, Math.Min(r.Width, r.Height) / 4);
            d = radius * 2;
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>圆角按钮, 支持悬停与禁用态。</summary>
    internal sealed class RoundButton : Button
    {
        private readonly bool _dark;
        private readonly bool _primary;
        private bool _hover;
        public RoundButton(string text, bool dark, bool primary = false)
        {
            Text = text;
            _dark = dark;
            _primary = primary;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Font = SwiftTheme.Body;
            Height = Ui.S(28);
            Padding = Ui.P(3, 0, 3, 0);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            MouseEnter += delegate { _hover = true; Invalidate(); };
            MouseLeave += delegate { _hover = false; Invalidate(); };
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = CardPanel.RoundRect(rect, Ui.S(8)))
            {
                Region = new Region(path);
                Color bg;
                Color fg;
                if (!Enabled) { bg = SwiftTheme.Fill(_dark); fg = SwiftTheme.Sub(_dark); }
                else if (_primary) { bg = _hover ? SwiftTheme.AccentHover : SwiftTheme.Accent; fg = Color.White; }
                else { bg = _hover ? SwiftTheme.Fill(_dark) : SwiftTheme.Card(_dark); fg = SwiftTheme.Text(_dark); }
                using (var brush = new SolidBrush(bg)) e.Graphics.FillPath(brush, path);
                if (!_primary && Enabled)
                    using (var pen = new Pen(SwiftTheme.SoftSep(_dark))) e.Graphics.DrawPath(pen, path);
                TextRenderer.DrawText(e.Graphics, Text, Font, rect, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }

    /// <summary>圆角文本框 / 下拉框 / 数字框的边框绘制器。</summary>
    internal sealed class RoundTextBox : TextBox
    {
        private readonly bool _dark;
        public RoundTextBox(bool dark)
        {
            _dark = dark;
            BorderStyle = BorderStyle.None;
            Font = SwiftTheme.Body;
            BackColor = SwiftTheme.Card(dark);
            ForeColor = SwiftTheme.Text(dark);
            Height = Ui.S(24);
            Padding = Ui.P(5, 3, 5, 3);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = CardPanel.RoundRect(rect, Ui.S(6)))
            using (var pen = new Pen(SwiftTheme.SoftSep(_dark)))
                e.Graphics.DrawPath(pen, path);
        }
    }

    /// <summary>圆角单行输入框: 内嵌无边框 TextBox, 圆角边框由外层自绘 (取代只用来当编辑框的下拉框)。</summary>
    internal sealed class RoundInput : Panel
    {
        private readonly bool _dark;
        private readonly TextBox _box;
        private bool _focus;

        public RoundInput(bool dark)
        {
            _dark = dark;
            BackColor = SwiftTheme.Card(dark);
            Cursor = Cursors.IBeam;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            _box = new TextBox
            {
                BorderStyle = BorderStyle.None,
                AutoSize = false,
                Font = SwiftTheme.Body,
                BackColor = SwiftTheme.Card(dark),
                ForeColor = SwiftTheme.Text(dark)
            };
            _box.TextChanged += delegate { OnTextChanged(EventArgs.Empty); };
            _box.GotFocus += delegate { _focus = true; Invalidate(); };
            _box.LostFocus += delegate { _focus = false; Invalidate(); };
            Controls.Add(_box);
            Click += delegate { _box.Focus(); };
            Height = Ui.S(24);   // 等 _box 建好再改高度, 否则 OnSizeChanged 会用到 null
        }

        public override string Text
        {
            get { return _box.Text; }
            set { if (_box.Text != (value ?? "")) _box.Text = value ?? ""; }
        }

        /// <summary>内嵌的编辑框, 供挂提示等使用。</summary>
        public TextBox Box { get { return _box; } }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (_box == null) return;   // 构造期间 Height 变化时 _box 还没建好
            int h = Math.Min(_box.PreferredHeight, Math.Max(12, Height - Ui.S(6)));
            _box.SetBounds(Ui.S(7), Math.Max(0, (Height - h) / 2), Math.Max(8, Width - Ui.S(14)), h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            if (rect.Width <= 1 || rect.Height <= 1) return;
            using (var path = CardPanel.RoundRect(rect, Ui.S(6)))
            using (var pen = new Pen(_focus ? SwiftTheme.Accent : SwiftTheme.SoftSep(_dark)))
                e.Graphics.DrawPath(pen, path);
        }
    }

    internal sealed class RoundCombo : ComboBox
    {
        private const int GWL_STYLE = -16;
        private const int ES_CENTER = 0x0001;
        private const int ES_RIGHT = 0x0002;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowName);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool InvalidateRect(IntPtr hWnd, IntPtr rect, bool erase);

        private readonly bool _dark;
        private ThemeDraw.ComboPainter _painter;
        private bool _rightAlign;

        /// <summary>程序回填值时临时置 true, 避免 Clear/赋值触发自动保存和提示刷新。</summary>
        public bool SuppressChangeEvents;

        /// <summary>可编辑下拉框的文本靠右显示 (ComboBox 没有 TextAlign 属性)。</summary>
        public bool RightAlignText
        {
            get { return _rightAlign; }
            set { if (_rightAlign == value) return; _rightAlign = value; if (IsHandleCreated) ApplyRightAlign(); }
        }

        public RoundCombo(bool dark, bool editable)
        {
            _dark = dark;
            DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            Font = SwiftTheme.Body;
            FlatStyle = FlatStyle.Flat;
            BackColor = SwiftTheme.Card(dark);
            ForeColor = SwiftTheme.Text(dark);
            Height = Ui.S(24);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            if (!SuppressChangeEvents) base.OnTextChanged(e);
        }

        protected override void OnSelectedIndexChanged(EventArgs e)
        {
            if (!SuppressChangeEvents) base.OnSelectedIndexChanged(e);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index >= 0 && e.Index < Items.Count)
                ThemeDraw.ComboItem(e, GetItemText(Items[e.Index]), Font, _dark, Enabled);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_dark)
            {
                ThemeDraw.UseDarkTheme(Handle);
                _painter = new ThemeDraw.ComboPainter(this, _dark);
                _painter.AssignHandle(Handle);
            }
            ApplyRightAlign();
        }

        // 只改可编辑组合框内部的 Edit 控件, 下拉箭头仍留在右侧。
        private void ApplyRightAlign()
        {
            if (!_rightAlign || DropDownStyle != ComboBoxStyle.DropDown || IsDisposed) return;
            try
            {
                IntPtr edit = FindWindowEx(Handle, IntPtr.Zero, "Edit", null);
                if (edit == IntPtr.Zero) return;
                int style = GetWindowLong(edit, GWL_STYLE);
                int next = (style & ~ES_CENTER) | ES_RIGHT;
                if (next == style) return;
                SetWindowLong(edit, GWL_STYLE, next);
                InvalidateRect(edit, IntPtr.Zero, true);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _painter != null) { _painter.Detach(); _painter = null; }
            base.Dispose(disposing);
        }

        protected override void OnDropDown(EventArgs e)
        {
            base.OnDropDown(e);
            Invalidate();
        }

        protected override void OnDropDownClosed(EventArgs e)
        {
            base.OnDropDownClosed(e);
            Invalidate();
        }
    }

    /// <summary>深色主题勾选框：整体自绘，文字起点按原生 CheckBox 的位置对齐。</summary>
    internal sealed class RoundCheck : CheckBox
    {
        private readonly bool _dark;
        public RoundCheck(bool dark)
        {
            _dark = dark;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            BackColor = SwiftTheme.Card(dark);
            ForeColor = SwiftTheme.Text(dark);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var s = base.GetPreferredSize(proposedSize);
            return new Size(s.Width + Ui.S(4), s.Height);
        }

        private const int WM_PAINT = 0x000F;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_NCPAINT = 0x0085;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND) { m.Result = (IntPtr)1; return; }
            if (m.Msg == WM_NCPAINT) { m.Result = IntPtr.Zero; return; }
            if (m.Msg == WM_PAINT)
            {
                using (var g = Graphics.FromHwnd(Handle)) Draw(g);
                ThemeDraw.Validate(Handle);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private void Draw(Graphics g)
        {
            using (var brush = new SolidBrush(SwiftTheme.Card(_dark)))
                g.FillRectangle(brush, ClientRectangle);

            int glyph = Ui.S(13);
            var box = new Rectangle(0, (Height - glyph) / 2, glyph, glyph);
            Color fill = Checked ? SwiftTheme.Accent : SwiftTheme.Card(_dark);
            Color border = Checked ? SwiftTheme.Accent : SwiftTheme.Sep(_dark);
            if (!Enabled) { fill = SwiftTheme.Fill(_dark); border = SwiftTheme.Sep(_dark); }
            ThemeDraw.Check(g, box, Checked, fill, border,
                Enabled ? Color.White : SwiftTheme.Sub(_dark));

            TextRenderer.DrawText(g, Text, Font,
                new Rectangle(Ui.S(16), 0, Math.Max(1, Width - Ui.S(16)), Height),
                Enabled ? ForeColor : SwiftTheme.Sub(_dark),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            if (Focused) ControlPaint.DrawFocusRectangle(g, new Rectangle(0, 0, Width - 1, Height - 1));
        }
    }

    /// <summary>深色主题单选框：同 RoundCheck，整体自绘。</summary>
    internal sealed class RoundRadio : RadioButton
    {
        private readonly bool _dark;
        public RoundRadio(bool dark, bool init)
        {
            _dark = dark;
            Checked = init;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            BackColor = SwiftTheme.Card(dark);
            ForeColor = SwiftTheme.Text(dark);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var s = base.GetPreferredSize(proposedSize);
            return new Size(s.Width + Ui.S(4), s.Height);
        }

        private const int WM_PAINT = 0x000F;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_NCPAINT = 0x0085;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND) { m.Result = (IntPtr)1; return; }
            if (m.Msg == WM_NCPAINT) { m.Result = IntPtr.Zero; return; }
            if (m.Msg == WM_PAINT)
            {
                using (var g = Graphics.FromHwnd(Handle)) Draw(g);
                ThemeDraw.Validate(Handle);
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private void Draw(Graphics g)
        {
            using (var brush = new SolidBrush(SwiftTheme.Card(_dark)))
                g.FillRectangle(brush, ClientRectangle);

            int glyph = Ui.S(13);
            var box = new Rectangle(0, (Height - glyph) / 2, glyph, glyph);
            Color fill = Checked ? SwiftTheme.Accent : SwiftTheme.Card(_dark);
            Color border = Checked ? SwiftTheme.Accent : SwiftTheme.Sep(_dark);
            if (!Enabled) { fill = SwiftTheme.Fill(_dark); border = SwiftTheme.Sep(_dark); }
            ThemeDraw.Radio(g, box, Checked, fill, border,
                Enabled ? Color.White : SwiftTheme.Sub(_dark));

            TextRenderer.DrawText(g, Text, Font,
                new Rectangle(Ui.S(16), 0, Math.Max(1, Width - Ui.S(16)), Height),
                Enabled ? ForeColor : SwiftTheme.Sub(_dark),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            if (Focused) ControlPaint.DrawFocusRectangle(g, new Rectangle(0, 0, Width - 1, Height - 1));
        }
    }

    /// <summary>分组标题 (SwiftUI Section header 风格)。</summary>
    internal sealed class SectionLabel : Label
    {
        public SectionLabel(string text, bool dark)
        {
            Text = text;
            Font = SwiftTheme.BodyBold;
            ForeColor = SwiftTheme.Sub(dark);
            AutoSize = true;
            Margin = new Padding(0, 0, 0, 2);
        }
    }
}
