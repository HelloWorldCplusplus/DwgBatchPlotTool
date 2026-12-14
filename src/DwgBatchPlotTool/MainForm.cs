// DwgBatchPlotTool — 纯 WinForms 原生界面
// 不依赖任何浏览器 / WebView / HTML, 通过本机 HTTP 调用 HtmlHost 后端。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DwgBatchPlotTool
{
    internal sealed class MainForm : Form
    {
        private readonly string _apiBase;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly System.Windows.Forms.Timer _poll = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer _saveTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer _wakeTimer = new System.Windows.Forms.Timer();

        private DataGridView _grid;
        private TextBox _log;
        private Label _status, _counts, _engine, _refHint;
        private ToolTip _engineTip;
        private readonly ToolTip _comboTip = new ToolTip();
        private ProgressBar _progress;
        private Button _btnStart, _btnStop;
        private ComboBox _refName, _space, _frameOrder, _dpi, _paper, _orientation,
                         _scale, _timeout, _lineweight, _ctb, _mergedName,
                         _offsetX, _offsetY, _customW, _customH;
        private RoundInput _fontsDir, _outputDir;
        private CheckBox _center, _fit, _hidden, _mono, _plotstyles;
        private RadioButton _modeEach, _modeMerge;
        private DataGridView _refTable;
        private Panel _refPanel, _optScroll;
        private Control _optRoot;
        private TextBox _refFilter;
        private bool _filled;
        private bool _closing;
        private int _lastLogLen = -1;
        private string _lastRefNamesKey = null;
        private string _lastPlotStylesKey = null;
        private string _theme = "light";
        private Label _dropHint;
        private List<Dictionary<string, object>> _plotStyles = new List<Dictionary<string, object>>();
        private readonly Dictionary<string, string> _psPending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _refPending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private bool _rendering;      // 程序回填单元格时不触发 set-* 请求
        private bool _checkToggling;  // 勾选框手动翻转时避免 CellValueChanged 重复提交
        private HelpForm _helpForm;

        // 文件夹控制行: 用私有区字符做前缀, 不会和任何真实图纸路径撞上
        private const string FolderPrefix = "\uE000dir:";
        private const string FollowGlobal = "随全局";
        private const string Mixed = "（混合）";
        private readonly HashSet<string> _collapsedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _folderRefPending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _folderPsPending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public MainForm(string baseUrl, string theme = null, HtmlHost host = null)
        {
            // baseUrl 形如 http://127.0.0.1:17845/t/<token>/index.html, 取目录部分作为 API 基地址
            int slash = baseUrl.LastIndexOf('/');
            _apiBase = slash > 0 ? baseUrl.Substring(0, slash + 1) : baseUrl.TrimEnd('/') + "/";
            _theme = theme == "dark" ? "dark" : "light";
            Text = "DWG/DXF 批量转 PDF v" + HtmlHost.Version;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(1024, 700);
            // 默认开大一档, 并在 Load 时按右侧设置的实际高度再补足, 避免一进来就有滚动条
            var area = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min(1800, Math.Max(1200, area.Width - 40)),
                            Math.Min(1200, Math.Max(760, area.Height - 40)));
            Icon = LoadIcon();
            BuildUi();
            HandleCreated += delegate { DarkTitleBar.Apply(Handle, Dark); };
            _poll.Interval = 800;
            _poll.Tick += delegate { RefreshState(); };
            // 后台识别完一张就尽快刷新; 150ms 合并连续完成的文件, 避免几百次重建整张表。
            _wakeTimer.Interval = 150;
            _wakeTimer.Tick += delegate { _wakeTimer.Stop(); RefreshState(); };
            if (host != null)
                host.StateChanged += delegate
                {
                    try
                    {
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(new Action(delegate
                            {
                                if (!_closing && !_wakeTimer.Enabled) _wakeTimer.Start();
                            }));
                    }
                    catch { }
                };
            _saveTimer.Interval = 500;
            _saveTimer.Tick += delegate { _saveTimer.Stop(); SaveSettings(); };
            Shown += delegate { ApplyGridColumnWidths(); RefreshState(); _poll.Start(); };
            FormClosing += OnFormClosing;
        }

        private static Icon LoadIcon()
        {
            try
            {
                string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "icon.ico");
                p = Path.GetFullPath(p);
                if (File.Exists(p)) return new Icon(p);
            }
            catch { }
            return null;
        }

        // ---------------------------------------------------------------- UI 构建

        private bool Dark { get { return _theme == "dark"; } }

        private void BuildUi()
        {
            BackColor = SwiftTheme.Back(Dark);
            ForeColor = SwiftTheme.Text(Dark);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(12, 8, 12, 8) };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, Ui.S(28)));
            Controls.Add(root);

            root.Controls.Add(BuildToolbar(), 0, 0);

            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterDistance = 900, BackColor = SwiftTheme.Back(Dark), Margin = new Padding(0, 4, 0, 4) };
            root.Controls.Add(split, 0, 1);
            Shown += delegate
            {
                split.SplitterDistance = Math.Max(600, split.Width - 460);
                split.Panel2MinSize = 420;
            };

            var left = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 640, BackColor = SwiftTheme.Back(Dark) };
            split.Panel1.Controls.Add(left);
            var fileCard = new CardPanel(Dark) { Dock = DockStyle.Fill, Padding = new Padding(0) };
            fileCard.Controls.Add(BuildFileList());
            left.Panel1.Controls.Add(fileCard);
            var logCard = new CardPanel(Dark) { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
            logCard.Controls.Add(BuildLogPane());
            left.Panel2.Controls.Add(logCard);
            Shown += delegate
            {
                // 日志栏固定留矮一点, 窗口再高也把空间让给文件列表
                left.SplitterDistance = Math.Max(Ui.S(200), left.Height - Ui.S(140));
            };

            var optScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(2, 0, 2, 0) };
            _optRoot = BuildOptions();
            optScroll.Controls.Add(_optRoot);
            split.Panel2.Controls.Add(optScroll);
            _optScroll = optScroll;
            if (Dark)
            {
                ThemeDraw.DarkScrollbar(optScroll);
                ThemeDraw.DarkScrollbar(_grid);
                ThemeDraw.DarkScrollbar(_refTable);
            }

            root.Controls.Add(BuildStatusBar(), 0, 2);

            _dropHint = new Label
            {
                Text = "松开以添加图纸 / 文件夹",
                AutoSize = false,
                Size = new Size(320, 44),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = SwiftTheme.BodyBold,
                ForeColor = SwiftTheme.Accent,
                BackColor = SwiftTheme.Card(Dark),
                BorderStyle = BorderStyle.FixedSingle,
                Visible = false
            };
            Controls.Add(_dropHint);
            EnableDrop(this);
            Load += delegate { FitWindowToOptions(); };
        }

        /// <summary>初始窗口按右侧设置的实际高度撑够, 保证一打开不出现滚动条 (不超过屏幕可用区域)。</summary>
        private void FitWindowToOptions()
        {
            if (_optRoot == null || _optScroll == null || !_optScroll.IsHandleCreated) return;
            if (_optScroll.ClientSize.Height <= 0) return;          // 还没布局, 量不出高度
            int chrome = Height - _optScroll.ClientSize.Height;   // 标题栏 / 工具栏 / 状态栏 / 内边距
            if (chrome <= 0 || chrome > Height / 2) return;        // 布局异常时别乱改尺寸

            var wa = Screen.FromControl(this).WorkingArea;
            int needH = _optRoot.PreferredSize.Height + chrome + Ui.S(6);
            int h = Math.Min(needH, wa.Height - Ui.S(8));
            if (h <= Height) return;

            Height = h;
            // 撑高后可能顶出屏幕底部, 重新居中一次
            if (Bottom > wa.Bottom || Top < wa.Top)
                Top = Math.Max(wa.Top, wa.Top + (wa.Height - Height) / 2);
        }

        private Control BuildToolbar()
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(0, 2, 0, 0) };
            bar.Controls.Add(MkBtn("添加文件", 96, delegate { Api("pick-files", null, r => { var arr = GetStrings(r, "paths"); if (arr.Count > 0) Api("add", Obj("paths", arr), delegate { RefreshState(); }); }); }));
            bar.Controls.Add(MkBtn("添加文件夹", 116, delegate { Api("pick-folder", null, r => { string d = Str(r, "dir"); if (d.Length > 0) Api("add", Obj("dir", d, "recursive", true), delegate { RefreshState(); }); }); }));
            bar.Controls.Add(MkBtn("移除所选", 88, RemoveSelected));
            bar.Controls.Add(MkBtn("清空列表", 88, delegate { Api("clear", null, delegate { RefreshState(); }); }));
            bar.Controls.Add(new Label { Text = "", Width = 6 });
            _btnStart = MkPrimary("开始转换", 96, StartBatch);
            bar.Controls.Add(_btnStart);
            _btnStop = MkBtn("停止", 64, delegate { Api("cancel", null, delegate { RefreshState(); }); });
            bar.Controls.Add(_btnStop);
            bar.Controls.Add(new Label { Text = "", Width = 6 });
            bar.Controls.Add(MkBtn("帮助", 56, ShowHelp));
            bar.Controls.Add(MkBtn("输出目录", 96, OpenOutputFolder));
            return bar;
        }

        // 先试系统资源管理器; 这台机器不允许外部程序打开资源管理器时,
        // 退回到程序自带的目录窗口, 保证点一下总有东西看。
        private void OpenOutputFolder()
        {
            string dir = (_outputDir.Text ?? "").Trim();
            if (dir.Length == 0) { Msg("请先设置输出目录"); return; }
            try { Directory.CreateDirectory(dir); }
            catch (Exception ex) { Msg("无法创建输出目录: " + ex.Message); return; }
            Exception err = ShellOpen.OpenFolder(dir);
            if (err == null) return;
            using (var f = new OutputFolderForm(dir, Dark))
                f.ShowDialog(this);
        }

        private Button MkBtn(string text, int width, Action click)
        {
            var b = new RoundButton(text, Dark);
            b.Width = Math.Max(width, TextRenderer.MeasureText(text, SwiftTheme.Body).Width + 16);
            b.Height = 32;
            b.Margin = new Padding(2, 3, 2, 3);
            b.Click += delegate { try { click(); } catch (Exception ex) { Msg(ex.Message); } };
            return b;
        }

        private Button MkPrimary(string text, int width, Action click)
        {
            var b = new RoundButton(text, Dark, true);
            b.Width = Math.Max(width, TextRenderer.MeasureText(text, SwiftTheme.Body).Width + 16);
            b.Height = 32;
            b.Margin = new Padding(2, 3, 2, 3);
            b.Click += delegate { try { click(); } catch (Exception ex) { Msg(ex.Message); } };
            return b;
        }

        private Control BuildFileList()
        {
            var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0) };
            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeColumns = false,
                AllowUserToResizeRows = false,
                ReadOnly = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = true,
                // 固定按 FillWeight 分配列宽; Fill 模式会在每次刷新时按内容重算, 添加过程中列宽会跳。
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
                ScrollBars = ScrollBars.Both,
                RowHeadersVisible = false,
                BackgroundColor = SwiftTheme.Card(Dark),
                GridColor = SwiftTheme.SoftSep(Dark),
                BorderStyle = BorderStyle.None,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                Font = SwiftTheme.Body,
                RowTemplate = { Height = 30 },
                ColumnHeadersHeight = 30
            };
            _grid.DefaultCellStyle.BackColor = SwiftTheme.Card(Dark);
            _grid.DefaultCellStyle.ForeColor = SwiftTheme.Text(Dark);
            _grid.DefaultCellStyle.SelectionBackColor = SwiftTheme.Fill(Dark);
            _grid.DefaultCellStyle.SelectionForeColor = SwiftTheme.Text(Dark);
            _grid.EnableHeadersVisualStyles = false;
            _grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                Alignment = DataGridViewContentAlignment.MiddleCenter,
                Font = SwiftTheme.BodyBold,
                ForeColor = SwiftTheme.Text(Dark),
                BackColor = SwiftTheme.Fill(Dark),
                Padding = new Padding(4, 0, 4, 0)
            };
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "文件", Width = 200, MinimumWidth = 140, FillWeight = 26, ReadOnly = true });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "dir", HeaderText = "目录", Width = 180, MinimumWidth = 100, FillWeight = 18, ReadOnly = true });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "大小", Width = 60, MinimumWidth = 50, FillWeight = 6, ReadOnly = true });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "status", HeaderText = "状态", Width = 90, MinimumWidth = 70, FillWeight = 10, ReadOnly = true });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "elapsed", HeaderText = "耗时", Width = 55, MinimumWidth = 45, FillWeight = 6, ReadOnly = true });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "out", HeaderText = "输出", Width = 140, MinimumWidth = 90, FillWeight = 16, ReadOnly = true });
            // 候选来自已识别的块名, 也允许手输; 具体 DropDownStyle 在编辑控件显示时设置
            _grid.Columns.Add(new DataGridViewComboBoxColumn
            {
                Name = "refName", HeaderText = "参照名", Width = 90, MinimumWidth = 70, FillWeight = 10,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton, FlatStyle = FlatStyle.Flat
            });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "scale", HeaderText = "比例", Width = 60, MinimumWidth = 45, FillWeight = 6 });
            _grid.Columns.Add(new DataGridViewComboBoxColumn { Name = "plotStyle", HeaderText = "打印样式", Width = 110, MinimumWidth = 80, FillWeight = 12, FlatStyle = FlatStyle.Flat });
            // 勾选框由 CellMouseClick 手动翻转, 关掉原生编辑避免一次点击触发两次
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "checked", HeaderText = "转换", Width = 50, MinimumWidth = 40, FillWeight = 5, ReadOnly = true });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "path", Visible = false });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "dirFull", Visible = false });
            _grid.CellValueChanged += GridCellChanged;
            _grid.CurrentCellDirtyStateChanged += delegate
            {
                if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellMouseDown += GridCellMouseDown;
            _grid.CellMouseClick += GridCellMouseClick;
            _grid.CellPainting += GridCellPainting;
            _grid.EditingControlShowing += GridEditingControlShowing;
            _grid.ClientSizeChanged += delegate { ApplyGridColumnWidths(); };
            panel.Controls.Add(_grid);

            var cm = new ContextMenuStrip { BackColor = SwiftTheme.Card(Dark), ForeColor = SwiftTheme.Text(Dark) };
            cm.Items.Add("统一指定打印样式…", null, delegate { BatchDialog("plotStyle"); });
            cm.Items.Add("统一设置比例…", null, delegate { BatchDialog("scale"); });
            cm.Items.Add("统一设置参照名…", null, delegate { BatchDialog("refName"); });
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add("清除逐文件设置（恢复随全局）", null, delegate { BatchCmd("clearOverrides"); });
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add("设为「参与转换」", null, delegate { BatchCmd("on"); });
            cm.Items.Add("设为「跳过转换」", null, delegate { BatchCmd("off"); });
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add("移出列表", null, delegate { RemoveSelected(); });
            _grid.ContextMenuStrip = cm;
            return panel;
        }

        private Control BuildLogPane()
        {
            var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 6) };
            var head = new Panel { Dock = DockStyle.Top, Height = Ui.S(24) };
            var clear = new RoundButton("清空", Dark) { Dock = DockStyle.Right, Width = Ui.S(44), Height = Ui.S(22), Margin = Padding.Empty };
            clear.Click += delegate
            {
                try
                {
                    _log.Clear();
                    _lastLogLen = -1;
                    Api("clear-log", null, delegate { RefreshState(); });
                }
                catch (Exception ex) { Msg(ex.Message); }
            };
            var title = new Label { Text = "运行日志", Dock = DockStyle.Left, AutoSize = false, Width = Ui.S(64), TextAlign = ContentAlignment.MiddleLeft, Font = SwiftTheme.BodyBold, ForeColor = SwiftTheme.Text(Dark) };
            head.Controls.Add(clear);
            head.Controls.Add(title);
            _log = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.None, Font = SwiftTheme.Mono, WordWrap = true, BorderStyle = BorderStyle.None, BackColor = SwiftTheme.Card(Dark), ForeColor = SwiftTheme.Text(Dark) };
            panel.Controls.Add(_log);
            panel.Controls.Add(head);
            return panel;
        }

        private Control BuildOptions()
        {
            // 单列 + 百分比列: 让每张卡片的宽度跟着右侧面板走, 卡片内的行也就能撑满宽度。
            var root = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(2, 0, 2, 0) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _refHint = new Label { Visible = false };

            AddGroup(root, Group("基本", new Control[]
            {
                RowWithButtons("全局参照名", _refName = Combo(true, 130), Btn("明细", 60, ToggleRefPanel), Btn("重扫", 60, delegate { Api("rescan", null, delegate { RefreshState(); }); })),
                BuildRefPanel(),
                Row("范围", _space = Combo(false, 140, "仅模型空间|0", "仅布局空间|1", "全部|2")),
                Row("排序", _frameOrder = Combo(false, 160, "左右/上下|xrightydown", "左右/下上|xrightyup", "上下/左右|ydownxright", "下上/左右|yupxright")),
                Row("精度", _dpi = Combo(false, 140, "300 dpi|300", "600 dpi|600", "900 dpi|900", "1200 dpi|1200", "1800 dpi|1800", "2400 dpi|2400", "3600 dpi|3600")),
                Row("纸张", _paper = Combo(false, 140, "按图框(A3)|0", "A4|1", "A3|2", "A2|3", "A1|4", "A0|5", "自定义|6")),
                Row("自定义", _customW = Combo(true, 80), _customH = Combo(true, 80)),
                Row("方向", _orientation = Combo(false, 140, "横向|0", "纵向|1")),
                Row("全局比例", Hint(_scale = Combo(true, 120), "全局比例: 如 1:100 或 100, 为空或为0表示自动计算")),
                HintLine("为空或为0表示自动计算"),
                Row("超时(秒)", Hint(_timeout = Combo(true, 120), "单个文件转换超过该秒数就终止")),
                BrowseRow("字体", RightAlign(_fontsDir = Input(160)), Btn("浏览", 46, delegate { PickFolderInto(_fontsDir); })),
            }));

            AddGroup(root, Group("图纸位置", new Control[]
            {
                CheckRow("选项", out _center, "居中", out _fit, "布满", out _hidden, "消隐"),
                Row("偏移", _offsetX = Combo(true, 90), _offsetY = Combo(true, 90)),
            }));

            AddGroup(root, Group("打印样式", new Control[]
            {
                CheckRow("颜色", out _mono, "单色", out _plotstyles, "按样式"),
                // 线宽和 CTB 分成两行: 样式表路径很长, 单独一行才能撑满整张卡片的宽度
                Row("线宽", _lineweight = Combo(false, 110, "按图纸|0", "按比例|1", "不打印|2")),
                FillRow("全局ctb文件", RightAlign(_ctb = Combo(true, 110))),
            }));

            AddGroup(root, Group("输出", new Control[]
            {
                RadioRow("方式", out _modeEach, "独立PDF", out _modeMerge, "合并PDF", true),
                Row("合并名", _mergedName = Combo(true, 140)),
                BrowseRow("目录", _outputDir = Input(160), Btn("浏览", 46, delegate { PickFolderInto(_outputDir); })),
            }));

            // 卡片本身是按内容宽度自适应的, 这里把面板剩余宽度 (扣除内边距) 全部分给卡片,
            // 保证右侧没有一条空出来的背景带。
            Action fitWidth = delegate
            {
                int w = root.ClientSize.Width - root.Padding.Horizontal;
                if (w <= 0) return;
                foreach (Control g in root.Controls)
                {
                    int cw = Math.Max(Ui.S(200), w - g.Margin.Horizontal);
                    if (g.MaximumSize.Width == cw && g.MinimumSize.Width == cw) continue;
                    g.MinimumSize = new Size(cw, 0);
                    g.MaximumSize = new Size(cw, 0);
                }
            };
            root.SizeChanged += delegate { fitWidth(); };
            fitWidth();

            return root;
        }

        /// <summary>把分组卡片按行塞进选项面板的单列网格 (每行自适应高度, 宽度跟着面板走)。</summary>
        private void AddGroup(TableLayoutPanel root, Control group)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            group.Dock = DockStyle.Fill;
            root.Controls.Add(group, 0, root.RowStyles.Count - 1);
        }

        private Control Group(string title, Control[] rows)
        {
            var card = new CardPanel(Dark) { AutoSize = true, Dock = DockStyle.Fill };
            var head = new SectionLabel(title, Dark) { Dock = DockStyle.Top, Padding = new Padding(2, 0, 0, 2) };
            var list = NewRowStack(Math.Max(1, rows.Count(r => r != null)));
            foreach (var r in rows)
            {
                if (r == null) continue;
                r.Dock = DockStyle.Fill;   // 行跟着卡片宽度撑满, 行里的 FillRow 才能按百分比分配
                NewRow(list, r);
            }
            card.Controls.Add(list);
            card.Controls.Add(head);
            return card;
        }

        /// <summary>单列网格: 宽度取所在容器的宽度, 高度按内容自适应。</summary>
        private static TableLayoutPanel NewRowStack(int rows)
        {
            var p = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = rows,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            return p;
        }

        private static void NewRow(TableLayoutPanel list, Control row)
        {
            list.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            list.Controls.Add(row, 0, list.RowStyles.Count - 1);
        }

        /// <summary>行首标签: 固定起栏宽度, 和勾选框行的缩进对齐。</summary>
        private Label RowLabel(string label)
        {
            return new Label
            {
                Text = label,
                AutoSize = true,
                MinimumSize = new Size(Ui.S(64), Ui.S(24)),
                Margin = new Padding(3, 3, Ui.S(8), 3),
                TextAlign = ContentAlignment.MiddleRight,
                Font = SwiftTheme.Body,
                ForeColor = SwiftTheme.Text(Dark)
            };
        }

        private Control Row(string label, params Control[] fields)
        {
            // 单个字段撑满剩余宽度 (和网页版一致), 两个字段各占一半
            if (fields.Length == 1) return FillRow(label, fields[0]);
            if (fields.Length == 2) return SplitRow(label, fields[0], fields[1]);
            var p = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 0, 0, 0) };
            p.Controls.Add(RowLabel(label));
            foreach (var f in fields) p.Controls.Add(f);
            return p;
        }

        /// <summary>标签 + 两个等宽的字段。</summary>
        private Control SplitRow(string label, Control first, Control second)
        {
            var p = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.Controls.Add(RowLabel(label), 0, 0);
            first.Dock = DockStyle.Fill;
            first.Margin = new Padding(0, 1, Ui.S(3), 1);
            second.Dock = DockStyle.Fill;
            second.Margin = new Padding(0, 1, Ui.S(3), 1);
            p.Controls.Add(first, 1, 0);
            p.Controls.Add(second, 2, 0);
            return p;
        }

        /// <summary>标签 + 撑满宽度的字段 + 右侧按钮 (按钮按文字宽度靠右)。</summary>
        private Control RowWithButtons(string label, Control field, params Control[] buttons)
        {
            var p = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2 + buttons.Length,
                RowCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            foreach (var b in buttons) p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, b.Width + Ui.S(4)));
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.Controls.Add(RowLabel(label), 0, 0);
            field.Dock = DockStyle.Fill;
            field.Margin = new Padding(0, 1, Ui.S(3), 1);
            p.Controls.Add(field, 1, 0);
            for (int i = 0; i < buttons.Length; i++)
            {
                buttons[i].Dock = DockStyle.Right;
                buttons[i].Margin = new Padding(Ui.S(2), 1, 0, 1);
                p.Controls.Add(buttons[i], 2 + i, 0);
            }
            return p;
        }

        /// <summary>标签 + 一个撑满剩余宽度的字段 (长路径之类)。</summary>
        private Control FillRow(string label, Control field)
        {
            var p = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            p.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            p.Controls.Add(RowLabel(label), 0, 0);
            field.Dock = DockStyle.Fill;
            field.Margin = new Padding(0, 1, 3, 1);
            p.Controls.Add(field, 1, 0);
            return p;
        }

        private Control BrowseRow(string label, Control field, Button button)
        {
            var p = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                RowCount = 1,
                ColumnCount = 3,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.S(64) + Ui.S(8) + 3F));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            p.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, button.Width + Ui.S(8)));
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, Ui.S(28)));
            p.Controls.Add(new Label
            {
                Text = label,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight,
                Font = SwiftTheme.Body,
                ForeColor = SwiftTheme.Text(Dark),
                Margin = new Padding(3, 0, Ui.S(8), 0)
            }, 0, 0);
            field.Dock = DockStyle.Fill;
            field.Margin = new Padding(0, 1, 4, 1);
            p.Controls.Add(field, 1, 0);
            button.Dock = DockStyle.Right;
            button.Margin = new Padding(2, 1, 0, 1);
            p.Controls.Add(button, 2, 0);
            return p;
        }

        private Control HintRow(out Label hint, params Control[] fields)
        {
            var p = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 0, 0, 0) };
            hint = new Label { Text = "加入图纸后自动识别参照名", Width = 200, Height = 24, TextAlign = ContentAlignment.MiddleLeft, ForeColor = SwiftTheme.Sub(Dark), Font = SwiftTheme.Body };
            p.Controls.Add(new Label { Text = "", Width = Ui.S(64) + Ui.S(8), Height = Ui.S(24), Margin = new Padding(3, 0, 0, 0) });
            p.Controls.Add(hint);
            foreach (var f in fields) p.Controls.Add(f);
            return p;
        }

        /// <summary>缩进到字段起始处的一行小字说明 (跟在某一行下面)。</summary>
        private Control HintLine(string text)
        {
            var p = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 0, 0, Ui.S(2)) };
            p.Controls.Add(new Label { Text = "", Width = Ui.S(64) + Ui.S(8), AutoSize = false, Height = 1, Margin = new Padding(3, 0, 0, 0) });
            p.Controls.Add(new Label
            {
                Text = text,
                AutoSize = true,
                MinimumSize = new Size(0, Ui.S(18)),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = SwiftTheme.Sub(Dark),
                Font = SwiftTheme.Small,
                Margin = new Padding(0, 0, 0, 0)
            });
            return p;
        }

        private Control CheckRow(out CheckBox chk, string text)
        {
            chk = NewCheck(text);
            chk.Margin = new Padding(Ui.S(64) + Ui.S(8), 1, 0, 1);
            return FlagsRow(chk);
        }

        private Control CheckRow(out CheckBox a, string ta, out CheckBox b, string tb)
        {
            a = NewCheck(ta);
            b = NewCheck(tb);
            return FlagsRow(a, b);
        }

        private Control CheckRow(out CheckBox a, string ta, out CheckBox b, string tb, out CheckBox c, string tc)
        {
            a = NewCheck(ta);
            b = NewCheck(tb);
            c = NewCheck(tc);
            return FlagsRow(a, b, c);
        }

        private Control CheckRow(string label, out CheckBox a, string ta, out CheckBox b, string tb, out CheckBox c, string tc)
        {
            a = NewCheck(ta);
            b = NewCheck(tb);
            c = NewCheck(tc);
            return FlagsRow(label, a, b, c);
        }

        private Control CheckRow(string label, out CheckBox a, string ta, out CheckBox b, string tb)
        {
            a = NewCheck(ta);
            b = NewCheck(tb);
            return FlagsRow(label, a, b);
        }

        private Control RadioRow(string label, out RadioButton a, string ta, out RadioButton b, string tb, bool first)
        {
            a = NewRadio(ta, first);
            b = NewRadio(tb, !first);
            return FlagsRow(label, a, b);
        }

        private CheckBox NewCheck(string text)
        {
            return new RoundCheck(Dark) { Text = text, AutoSize = true, MinimumSize = new Size(0, Ui.S(24)), Margin = new Padding(0, Ui.S(2), Ui.S(12), 0), Font = SwiftTheme.Body };
        }

        private Control RadioRow(out RadioButton rb, string text, bool init)
        {
            rb = NewRadio(text, init);
            rb.Margin = new Padding(Ui.S(64) + Ui.S(8), 1, 0, 1);
            return FlagsRow(rb);
        }

        private Control RadioRow(out RadioButton a, string ta, out RadioButton b, string tb, bool first)
        {
            a = NewRadio(ta, first);
            b = NewRadio(tb, !first);
            return FlagsRow(a, b);
        }

        private RadioButton NewRadio(string text, bool init)
        {
            return new RoundRadio(Dark, init) { Text = text, AutoSize = true, MinimumSize = new Size(0, Ui.S(24)), Margin = new Padding(0, Ui.S(2), Ui.S(12), 0), Font = SwiftTheme.Body };
        }

        private Control FlagsRow(params Control[] flags)
        {
            var p = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 0, 0, 0) };
            // 空标签占住标签列的宽度, 勾选框和上下的下拉框对齐
            p.Controls.Add(new Label { Text = "", Width = Ui.S(64) + Ui.S(8), Height = Ui.S(24), Margin = new Padding(3, 0, 0, 0) });
            foreach (var f in flags) p.Controls.Add(f);
            return p;
        }

        /// <summary>带标签的勾选/单选行: 标签列不留空, 和上下几行的文字对齐。</summary>
        private Control FlagsRow(string label, params Control[] flags)
        {
            var p = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 0, 0, 0) };
            p.Controls.Add(RowLabel(label));
            foreach (var f in flags) p.Controls.Add(f);
            return p;
        }

        private ComboBox Combo(bool editable, int width, params string[] items)
        {
            var c = new RoundCombo(Dark, editable);
            c.Width = width;
            c.Margin = new Padding(0, 1, 3, 1);
            foreach (var it in items)
            {
                int bar = it.LastIndexOf('|');
                c.Items.Add(bar > 0 ? new ComboItem(it.Substring(0, bar), it.Substring(bar + 1)) : (object)it);
            }
            if (!editable && c.Items.Count > 0) c.SelectedIndex = 0;
            Action changed = delegate
            {
                string hint = c.Tag as string;
                _comboTip.SetToolTip(c, string.IsNullOrEmpty(hint)
                    ? c.Text
                    : hint + (c.Text.Length > 0 ? "\r\n当前值: " + c.Text : ""));
                ScheduleSave();
            };
            c.TextChanged += delegate { changed(); };
            c.SelectedIndexChanged += delegate { changed(); };
            _comboTip.SetToolTip(c, c.Text);
            return c;
        }

        /// <summary>给下拉框挂一条常驻说明, 悬停时显示, 编辑后仍保留。</summary>
        private ComboBox Hint(ComboBox c, string hint)
        {
            c.Tag = hint;
            _comboTip.SetToolTip(c, hint);
            return c;
        }

        private RoundInput Input(int width)
        {
            var t = new RoundInput(Dark) { Width = width, Margin = new Padding(0, 1, 3, 1) };
            t.TextChanged += delegate
            {
                _comboTip.SetToolTip(t, t.Text);
                _comboTip.SetToolTip(t.Box, t.Text);
                ScheduleSave();
            };
            _comboTip.SetToolTip(t, t.Text);
            _comboTip.SetToolTip(t.Box, t.Text);
            return t;
        }

        /// <summary>长路径字段靠右显示, 宽度不够时优先看到文件名/末段目录。</summary>
        private static T RightAlign<T>(T control) where T : Control
        {
            var combo = control as RoundCombo;
            if (combo != null) combo.RightAlignText = true;
            var input = control as RoundInput;
            if (input != null) input.Box.TextAlign = HorizontalAlignment.Right;
            return control;
        }

        private Button Btn(string text, int width, Action click)
        {
            var b = new RoundButton(text, Dark);
            b.Width = Math.Max(width, TextRenderer.MeasureText(text, SwiftTheme.Body).Width + Ui.S(14));
            b.Height = Ui.S(24);
            b.Margin = new Padding(Ui.S(2), 1, Ui.S(2), 1);
            b.Click += delegate { try { click(); } catch (Exception ex) { Msg(ex.Message); } };
            return b;
        }

        private Panel BuildRefPanel()
        {
            _refPanel = new Panel { Width = 360, Height = 170, Visible = false, Margin = new Padding(0, 2, 0, 2) };
            _refFilter = new RoundTextBox(Dark) { Dock = DockStyle.Top, Text = "按名字过滤", ForeColor = SwiftTheme.Sub(Dark) };
            _refFilter.TextChanged += delegate { PaintRefs(); };
            _refTable = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToResizeColumns = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                ScrollBars = ScrollBars.Vertical,
                ColumnHeadersHeight = 24,
                RowTemplate = { Height = 22 },
                BorderStyle = BorderStyle.None,
                BackgroundColor = SwiftTheme.Card(Dark),
                GridColor = SwiftTheme.SoftSep(Dark),
                Font = SwiftTheme.Small,
                ForeColor = SwiftTheme.Text(Dark),
                EnableHeadersVisualStyles = false,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None
            };
            _refTable.DefaultCellStyle.BackColor = SwiftTheme.Card(Dark);
            _refTable.DefaultCellStyle.ForeColor = SwiftTheme.Text(Dark);
            _refTable.DefaultCellStyle.SelectionBackColor = SwiftTheme.Fill(Dark);
            _refTable.DefaultCellStyle.SelectionForeColor = SwiftTheme.Text(Dark);
            _refTable.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                Alignment = DataGridViewContentAlignment.MiddleLeft,
                Font = SwiftTheme.Small,
                ForeColor = SwiftTheme.Sub(Dark),
                BackColor = SwiftTheme.Fill(Dark),
                SelectionBackColor = SwiftTheme.Fill(Dark),
                SelectionForeColor = SwiftTheme.Sub(Dark),
                Padding = new Padding(4, 0, 2, 0)
            };
            _refTable.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "参照名", Width = 90, MinimumWidth = 55, FillWeight = 28 });
            _refTable.Columns.Add(new DataGridViewTextBoxColumn { Name = "file", HeaderText = "所在图纸", Width = 100, MinimumWidth = 65, FillWeight = 28 });
            _refTable.Columns.Add(new DataGridViewTextBoxColumn { Name = "count", HeaderText = "实例数", Width = 55, MinimumWidth = 45, FillWeight = 16 });
            _refTable.Columns.Add(new DataGridViewTextBoxColumn { Name = "space", HeaderText = "空间", Width = 50, MinimumWidth = 42, FillWeight = 14 });
            _refTable.Columns.Add(new DataGridViewTextBoxColumn { Name = "size", HeaderText = "尺寸", Width = 65, MinimumWidth = 50, FillWeight = 14 });
            _refTable.CellDoubleClick += delegate
            {
                if (_refTable.CurrentRow == null) return;
                string n = Cell(_refTable.CurrentRow, 0);
                if (string.IsNullOrEmpty(n)) return;
                var sel = _grid.SelectedRows;
                if (sel.Count == 1) Api("set-ref", Obj("path", Cell(sel[0], "path"), "refName", n), delegate { RefreshState(); });
                else { _refName.Text = n; ScheduleSave(); }
                _refPanel.Visible = false;
            };
            _refPanel.Controls.Add(_refTable);
            _refPanel.Controls.Add(_refFilter);
            return _refPanel;
        }

        private Control BuildStatusBar()
        {
            // 一行 6 列: 进度条 / 状态 / 计数 / 弹性空白 / 引擎 / 主题按钮。
            // 所有控件都只锚定底边 (Anchor 里不带 Top), 由网格统一把它们贴到同一条底线上,
            // 这样进度条、状态文字、主题按钮离状态条底边的距离完全一致。
            var p = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                BackColor = SwiftTheme.Back(Dark),
                ColumnCount = 6,
                RowCount = 1,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            for (int i = 0; i < 6; i++)
                p.ColumnStyles.Add(i == 3
                    ? new ColumnStyle(SizeType.Percent, 100F)
                    : new ColumnStyle(SizeType.AutoSize));
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            int gap = Ui.S(2);      // 统一到底边的距离
            int lowGap = 0;         // 状态文字单独再压低一点 (进度条不跟着动)
            int barGap = Ui.S(7);   // 进度条再往上抬, 让它的垂直中心与「就绪」文字中心对齐

            _progress = new ProgressBar
            {
                Width = Ui.S(80),
                Height = Ui.S(6),
                Minimum = 0,
                Maximum = 100,
                ForeColor = SwiftTheme.Accent,
                BackColor = SwiftTheme.Sep(Dark),
                Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
                Margin = new Padding(Ui.S(2), 0, Ui.S(8), barGap)
            };
            _status = new Label { Text = "就绪", AutoSize = true, MinimumSize = new Size(Ui.S(80), Ui.S(20)), TextAlign = ContentAlignment.MiddleLeft, Font = SwiftTheme.Body, ForeColor = SwiftTheme.Text(Dark), Anchor = AnchorStyles.Left | AnchorStyles.Bottom, Margin = new Padding(0, 0, Ui.S(6), lowGap) };
            _counts = new Label { Text = "", AutoSize = true, MinimumSize = new Size(Ui.S(160), Ui.S(20)), TextAlign = ContentAlignment.MiddleLeft, Font = SwiftTheme.Body, ForeColor = SwiftTheme.Text(Dark), Anchor = AnchorStyles.Left | AnchorStyles.Bottom, Margin = new Padding(0, 0, Ui.S(6), lowGap) };
            _engine = new Label { Text = "引擎检测中…", AutoSize = true, MinimumSize = new Size(Ui.S(90), Ui.S(20)), TextAlign = ContentAlignment.MiddleLeft, Font = SwiftTheme.Body, ForeColor = SwiftTheme.Text(Dark), Anchor = AnchorStyles.Right | AnchorStyles.Bottom, Margin = new Padding(0, 0, Ui.S(10), gap) };
            var theme = Btn("☾ 主题", 62, ToggleTheme);
            theme.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
            theme.Margin = new Padding(0, 0, Ui.S(6), gap);

            p.Controls.Add(_progress, 0, 0);
            p.Controls.Add(_status, 1, 0);
            p.Controls.Add(_counts, 2, 0);
            p.Controls.Add(_engine, 4, 0);
            p.Controls.Add(theme, 5, 0);

            _engineTip = new ToolTip();
            _engineTip.SetToolTip(_engine, "ODA 引擎");
            return p;
        }

        /// <summary>按 FillWeight 一次性分配列宽, 之后只在窗口尺寸变化时重算。</summary>
        private void ApplyGridColumnWidths()
        {
            if (_grid == null) return;
            var cols = _grid.Columns.Cast<DataGridViewColumn>().Where(c => c.Visible).ToList();
            int totalWeight = (int)Math.Round(cols.Sum(c => c.FillWeight));
            if (totalWeight <= 0 || cols.Count == 0) return;
            int avail = Math.Max(240, _grid.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2);
            int used = 0;
            for (int i = 0; i < cols.Count; i++)
            {
                int w;
                if (i == cols.Count - 1) w = avail - used;
                else
                {
                    double share = (double)cols[i].FillWeight * avail / totalWeight;
                    w = Math.Max(cols[i].MinimumWidth, (int)Math.Round(share));
                }
                if (w < 20) w = 20;
                cols[i].Width = w;
                used += w;
            }
        }

        // ---------------------------------------------------------------- 文件夹控制行

        private static string FolderKey(string dir)
        {
            string d = (dir ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return FolderPrefix + d;
        }

        private static bool IsFolderKey(string key)
        {
            return !string.IsNullOrEmpty(key) && key.StartsWith(FolderPrefix, StringComparison.Ordinal);
        }

        private static bool IsFolderRow(DataGridViewRow row)
        {
            return row != null && IsFolderKey(Cell(row, "path"));
        }

        private static string FolderDisplayName(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return "(未分组)";
            string d = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(d);
            return string.IsNullOrEmpty(name) ? d : name;
        }

        private static string FolderNameText(string dir, int count, bool collapsed)
        {
            return (collapsed ? "▶  " : "▼  ") + FolderDisplayName(dir) + "  (" + count + ")";
        }

        private static Color FolderBackColor(bool dark)
        {
            return dark ? SwiftTheme.Fill(dark) : Color.FromArgb(238, 242, 248);
        }

        private static string FolderStatusSummary(List<Dictionary<string, object>> items)
        {
            int ok = 0, err = 0, running = 0;
            foreach (var it in items)
            {
                string s = Str(it, "status");
                if (s.StartsWith("成功")) ok++;
                else if (s.StartsWith("失败")) err++;
                else if (s.StartsWith("转换中")) running++;
            }
            if (err > 0) return "失败 " + err;
            if (running > 0) return "转换中";
            if (ok > 0) return "成功 " + ok + "/" + items.Count;
            return items.Count + " 待处理";
        }

        /// <summary>文件夹行的值: 全部一致就显示该值, 全空显示「随全局」, 有分歧显示「（混合）」。</summary>
        private static string CommonFolderValue(List<Dictionary<string, object>> items, string key)
        {
            if (items.Count == 0) return FollowGlobal;
            string first = Str(items[0], key);
            foreach (var it in items)
                if (!string.Equals(first, Str(it, key), StringComparison.OrdinalIgnoreCase)) return Mixed;
            return string.IsNullOrEmpty(first) ? FollowGlobal : first;
        }

        private string CommonFolderPlotStyle(List<Dictionary<string, object>> items)
        {
            if (items.Count == 0) return FollowGlobal;
            string first = Str(items[0], "plotStyle");
            foreach (var it in items)
                if (!string.Equals(first, Str(it, "plotStyle"), StringComparison.OrdinalIgnoreCase)) return Mixed;
            if (string.IsNullOrEmpty(first)) return FollowGlobal;
            return PsName(first) ?? Path.GetFileName(first);
        }

        private List<string> FolderChildPaths(DataGridViewRow folderRow)
        {
            var paths = new List<string>();
            if (!IsFolderRow(folderRow)) return paths;
            string dir = Cell(folderRow, "dirFull");
            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (IsFolderRow(r)) continue;
                if (!string.Equals(Cell(r, "dirFull"), dir, StringComparison.OrdinalIgnoreCase)) continue;
                string p = Cell(r, "path");
                if (p.Length > 0) paths.Add(p);
            }
            return paths;
        }

        /// <summary>右键批量操作: 选到文件夹行时等价于选中它下面的所有图纸。</summary>
        private List<string> SelectedDrawingPaths()
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DataGridViewRow row in _grid.SelectedRows)
            {
                var list = IsFolderRow(row) ? FolderChildPaths(row) : new List<string> { Cell(row, "path") };
                foreach (string p in list)
                    if (p.Length > 0 && seen.Add(p)) paths.Add(p);
            }
            return paths;
        }

        private void ToggleFolder(DataGridViewRow row)
        {
            string key = Cell(row, "path");
            if (!IsFolderKey(key)) return;
            bool collapse = !_collapsedFolders.Contains(key);
            if (collapse) _collapsedFolders.Add(key);
            else _collapsedFolders.Remove(key);

            string dir = Cell(row, "dirFull");
            var children = FolderChildPaths(row);
            row.Cells["name"].Value = FolderNameText(dir, children.Count, collapse);
            foreach (DataGridViewRow r in _grid.Rows)
            {
                if (IsFolderRow(r)) continue;
                if (!string.Equals(Cell(r, "dirFull"), dir, StringComparison.OrdinalIgnoreCase)) continue;
                r.Visible = !collapse;
                if (collapse) r.Selected = false;
            }
            _grid.Invalidate();
        }

        private void OpenFolderDir(DataGridViewRow row)
        {
            string dir = Cell(row, "dirFull");
            if (dir.Length > 0) Api("open-dir", Obj("dir", dir), null);
        }

        // ---------------------------------------------------------------- 状态渲染

        private void RefreshState()
        {
            if (_closing) return;
            Api("state", null, st =>
            {
                if (_closing || st == null) return;
                try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => Render(st))); } catch { }
            }, true);
        }

        private void Render(Dictionary<string, object> st)
        {
            if (_closing) return;
            _engine.Text = Bool(st, "engine") ? "引擎就绪" : "未找到引擎";
            _engineTip.SetToolTip(_engine, Str(st, "engineExe"));
            bool running = Bool(st, "running");
            int done = Int(st, "done"), total = Int(st, "total");
            _progress.Value = total > 0 ? Math.Min(100, done * 100 / total) : 0;
            string summary = Str(st, "summary");

            var items = GetArray(st, "items");
            int nOk = 0, nErr = 0;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in items)
            {
                string s = Str(it, "status");
                if (s.StartsWith("成功")) nOk++;
                if (s.StartsWith("失败")) nErr++;
                paths.Add(Str(it, "path"));
            }

            var cnt = new List<string>();
            if (total > 0) cnt.Add(done + "/" + total + " 个");
            if (nOk > 0) cnt.Add("成功 " + nOk);
            if (nErr > 0) cnt.Add("失败 " + nErr);
            _status.Text = running ? "转换中" : (total > 0 ? (summary.Contains("取消") ? "已取消" : "已完成") : "就绪");
            _counts.Text = string.Join("  ·  ", cnt.ToArray());

            var names = GetStrings(st, "refNames").Where(x => x.Length > 0).ToArray();

            // 增量更新: 不清空整张表, 保留滚动位置/选中行/正在编辑的单元格, 列宽也不会被反复重算。
            // 编辑或鼠标按下期间跳过, 收起后下一帧再同步。
            if (!_grid.IsCurrentCellInEditMode && !_grid.Capture)
            {
                _rendering = true;
                try
                {
                    var ps = GetArray(st, "plotStyles");
                    _plotStyles = ps;

                    string refKey = string.Join("\u0001", names);
                    bool refChanged = refKey != _lastRefNamesKey;
                    _lastRefNamesKey = refKey;
                    string psKey = string.Join("\u0001", ps.Select(c => Str(c, "name")));
                    bool psChanged = psKey != _lastPlotStylesKey;
                    _lastPlotStylesKey = psKey;

                    // 按目录分组, 保持后端返回的先后顺序; 每组前面放一条控制行
                    var groups = new List<Tuple<string, string, List<Dictionary<string, object>>>>();
                    var groupIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var it in items)
                    {
                        string dir = Str(it, "dir");
                        string key = FolderKey(dir);
                        int gi;
                        if (!groupIndex.TryGetValue(key, out gi))
                        {
                            gi = groups.Count;
                            groupIndex[key] = gi;
                            groups.Add(Tuple.Create(key, dir, new List<Dictionary<string, object>>()));
                        }
                        groups[gi].Item3.Add(it);
                    }
                    var folderKeys = new HashSet<string>(groups.Select(g => g.Item1), StringComparer.OrdinalIgnoreCase);

                    int firstRow = _grid.FirstDisplayedScrollingRowIndex;
                    int firstCol = _grid.FirstDisplayedScrollingColumnIndex;
                    int hOffset = _grid.HorizontalScrollingOffset;
                    string firstPath = firstRow >= 0 && firstRow < _grid.Rows.Count ? Cell(_grid.Rows[firstRow], "path") : "";

                    for (int i = _grid.Rows.Count - 1; i >= 0; i--)
                    {
                        string rp = Cell(_grid.Rows[i], "path");
                        bool keep = IsFolderKey(rp) ? folderKeys.Contains(rp) : (rp.Length > 0 && paths.Contains(rp));
                        if (!keep) _grid.Rows.RemoveAt(i);
                    }

                    var byPath = new Dictionary<string, DataGridViewRow>(StringComparer.OrdinalIgnoreCase);
                    var byFolder = new Dictionary<string, DataGridViewRow>(StringComparer.OrdinalIgnoreCase);
                    foreach (DataGridViewRow r in _grid.Rows)
                    {
                        string rp = Cell(r, "path");
                        if (rp.Length == 0) continue;
                        if (IsFolderKey(rp)) { if (!byFolder.ContainsKey(rp)) byFolder[rp] = r; }
                        else if (!byPath.ContainsKey(rp)) byPath[rp] = r;
                    }

                    foreach (var it in items)
                    {
                        string p = Str(it, "path");
                        DataGridViewRow row;
                        bool isNew = !byPath.TryGetValue(p, out row);
                        if (isNew)
                        {
                            row = _grid.Rows[_grid.Rows.Add()];
                            row.Cells["path"].Value = p;
                            byPath[p] = row;
                        }

                        string rawStatus = Str(it, "status");
                        row.Cells["name"].Value = Str(it, "name");
                        row.Cells["name"].Style.Padding = new Padding(Ui.S(24), 0, 0, 0);   // 文件夹内图纸轻微缩进
                        row.Cells["size"].Value = FmtSize(Int64(it, "size"));
                        row.Cells["status"].Value = ShortStatus(rawStatus);
                        row.Cells["elapsed"].Value = Int64(it, "elapsed") > 0
                            ? (Int64(it, "elapsed") / 1000.0).ToString("0.0") + "s" : "";
                        row.Cells["out"].Value = Str(it, "out");
                        row.Cells["scale"].Value = Str(it, "scale");
                        row.Cells["checked"].Value = Bool(it, "checked");
                        string fullDir = Str(it, "dir");
                        string rel = Str(it, "rel");
                        row.Cells["dir"].Value = rel.Length > 0 ? rel : fullDir;
                        row.Cells["dirFull"].Value = fullDir;
                        row.Visible = !_collapsedFolders.Contains(FolderKey(fullDir));
                        if (!row.Visible) row.Selected = false;
                        row.Cells["dir"].ToolTipText = fullDir;
                        row.Cells["name"].ToolTipText = fullDir;
                        row.Cells["status"].ToolTipText = rawStatus;
                        row.Cells["out"].ToolTipText = Str(it, "out");

                        var statusCell = row.Cells["status"];
                        statusCell.Style.ForeColor = rawStatus.StartsWith("成功") ? SwiftTheme.Green
                            : rawStatus.StartsWith("失败") ? SwiftTheme.Red : _grid.DefaultCellStyle.ForeColor;

                        // 参照名列: 已识别的块名做候选, 空值显示「随全局」, 手输的名字保留
                        string refCur = Str(it, "refName");
                        if (_refPending.ContainsKey(p))
                        {
                            if (string.Equals(_refPending[p], refCur, StringComparison.OrdinalIgnoreCase)) _refPending.Remove(p);
                            else refCur = _refPending[p];
                        }
                        string refShown = string.IsNullOrEmpty(refCur) ? FollowGlobal : refCur;
                        var refCell = (DataGridViewComboBoxCell)row.Cells["refName"];
                        bool refItemsChanged = refChanged || isNew;
                        if (refItemsChanged)
                        {
                            refCell.Items.Clear();
                            refCell.Items.Add(FollowGlobal);
                            foreach (string n in names) refCell.Items.Add(n);
                        }
                        if (!refCell.Items.Contains(refShown)) { refCell.Items.Add(refShown); refItemsChanged = true; }
                        if (refItemsChanged) SizeGridCellDropDown(refCell);
                        refCell.Value = refShown;

                        // 打印样式列: 候选项 + 当前值
                        var cell = (DataGridViewComboBoxCell)row.Cells["plotStyle"];
                        bool psItemsChanged = psChanged || isNew;
                        if (psItemsChanged)
                        {
                            cell.Items.Clear();
                            cell.Items.Add(FollowGlobal);
                            foreach (var c in ps) cell.Items.Add(Str(c, "name"));
                        }
                        string cur = Str(it, "plotStyle");
                        if (_psPending.ContainsKey(p))
                        {
                            if (string.Equals(_psPending[p], cur, StringComparison.OrdinalIgnoreCase)) _psPending.Remove(p);
                            else cur = _psPending[p];
                        }
                        string shown = string.IsNullOrEmpty(cur) ? FollowGlobal : (PsName(cur) ?? FollowGlobal);
                        if (!cell.Items.Contains(shown)) { cell.Items.Add(shown); psItemsChanged = true; }
                        if (psItemsChanged) SizeGridCellDropDown(cell);
                        cell.Value = shown;
                    }

                    // 文件夹控制行: 与文件行共用同一批列, 改一项即批量写回该目录所有图纸
                    foreach (var g in groups)
                    {
                        string key = g.Item1, dir = g.Item2;
                        var groupItems = g.Item3;
                        DataGridViewRow row;
                        bool isNew = !byFolder.TryGetValue(key, out row);
                        if (isNew)
                        {
                            row = _grid.Rows[_grid.Rows.Add()];
                            row.Cells["path"].Value = key;
                            byFolder[key] = row;
                        }

                        bool collapsed = _collapsedFolders.Contains(key);
                        row.Cells["dirFull"].Value = dir;
                        row.Cells["name"].Value = FolderNameText(dir, groupItems.Count, collapsed);
                        row.Cells["name"].Style.Padding = new Padding(0);
                        row.Cells["name"].ToolTipText = "单击展开 / 折叠此文件夹";
                        row.Cells["dir"].Value = dir;
                        row.Cells["dir"].ToolTipText = dir;
                        long totalSize = 0;
                        foreach (var it in groupItems) totalSize += Int64(it, "size");
                        row.Cells["size"].Value = FmtSize(totalSize);
                        row.Cells["status"].Value = FolderStatusSummary(groupItems);
                        row.Cells["status"].ToolTipText = "本文件夹共 " + groupItems.Count + " 个图纸";
                        row.Cells["elapsed"].Value = "";
                        row.Cells["out"].Value = "打开目录";
                        row.Cells["out"].ToolTipText = dir;
                        row.Cells["checked"].Value = groupItems.All(i => Bool(i, "checked"));
                        row.Cells["scale"].Value = CommonFolderValue(groupItems, "scale");
                        row.Cells["scale"].ToolTipText = "修改后应用到本文件夹全部图纸；「随全局」= 使用右侧全局比例";
                        row.DefaultCellStyle.BackColor = FolderBackColor(Dark);
                        row.DefaultCellStyle.SelectionBackColor = Dark ? SwiftTheme.Fill(Dark) : Color.FromArgb(214, 226, 244);
                        row.DefaultCellStyle.Font = SwiftTheme.BodyBold;
                        row.DefaultCellStyle.ForeColor = SwiftTheme.Text(Dark);

                        // 参照名: 全一致显示该值, 有分歧显示「（混合）」
                        string refBase = CommonFolderValue(groupItems, "refName");
                        string refShown = refBase;
                        string refPending;
                        if (_folderRefPending.TryGetValue(key, out refPending))
                        {
                            if (string.Equals(refPending, refBase, StringComparison.OrdinalIgnoreCase)) _folderRefPending.Remove(key);
                            else refShown = string.IsNullOrEmpty(refPending) ? FollowGlobal : refPending;
                        }
                        var refCell = (DataGridViewComboBoxCell)row.Cells["refName"];
                        bool refItemsChanged = refChanged || isNew;
                        if (refItemsChanged)
                        {
                            refCell.Items.Clear();
                            refCell.Items.Add(FollowGlobal);
                            refCell.Items.Add(Mixed);
                            foreach (string n in names) refCell.Items.Add(n);
                        }
                        if (!refCell.Items.Contains(refShown)) { refCell.Items.Add(refShown); refItemsChanged = true; }
                        if (refItemsChanged) SizeGridCellDropDown(refCell);
                        refCell.Value = refShown;

                        // 打印样式: 与文件行同源候选, 选一次批量写入该文件夹
                        string psBase = CommonFolderPlotStyle(groupItems);
                        string psShown = psBase;
                        string psPending;
                        if (_folderPsPending.TryGetValue(key, out psPending))
                        {
                            if (string.Equals(psPending, psBase, StringComparison.OrdinalIgnoreCase)) _folderPsPending.Remove(key);
                            else psShown = string.IsNullOrEmpty(psPending) ? FollowGlobal : psPending;
                        }
                        var psCell = (DataGridViewComboBoxCell)row.Cells["plotStyle"];
                        bool psItemsChanged = psChanged || isNew;
                        if (psItemsChanged)
                        {
                            psCell.Items.Clear();
                            psCell.Items.Add(FollowGlobal);
                            psCell.Items.Add(Mixed);
                            foreach (var c in ps) psCell.Items.Add(Str(c, "name"));
                        }
                        if (!psCell.Items.Contains(psShown)) { psCell.Items.Add(psShown); psItemsChanged = true; }
                        if (psItemsChanged) SizeGridCellDropDown(psCell);
                        psCell.Value = psShown;
                    }

                    // 按「控制行 + 子文件」的顺序重排; 只有分组变化时才真的搬行
                    var desired = new List<DataGridViewRow>();
                    foreach (var g in groups)
                    {
                        desired.Add(byFolder[g.Item1]);
                        foreach (var it in g.Item3) desired.Add(byPath[Str(it, "path")]);
                    }
                    if (_grid.Rows.Count == desired.Count)
                    {
                        for (int i = 0; i < desired.Count; i++)
                        {
                            if (ReferenceEquals(_grid.Rows[i], desired[i])) continue;
                            var move = desired[i];
                            _grid.Rows.RemoveAt(move.Index);
                            _grid.Rows.Insert(i, move);
                        }
                    }

                    try
                    {
                        int target = -1;
                        if (firstPath.Length > 0)
                        {
                            for (int i = 0; i < _grid.Rows.Count; i++)
                            {
                                if (string.Equals(Cell(_grid.Rows[i], "path"), firstPath, StringComparison.OrdinalIgnoreCase))
                                { target = i; break; }
                            }
                        }
                        if (target >= 0 && target < _grid.Rows.Count) _grid.FirstDisplayedScrollingRowIndex = target;
                        else if (firstRow >= 0 && firstRow < _grid.Rows.Count) _grid.FirstDisplayedScrollingRowIndex = firstRow;
                        if (firstCol >= 0 && firstCol < _grid.Columns.Count) _grid.FirstDisplayedScrollingColumnIndex = firstCol;
                        _grid.HorizontalScrollingOffset = hOffset;
                    }
                    catch { }
                }
                finally { _rendering = false; }
            }

            var logs = GetStrings(st, "log");
            if (logs.Count != _lastLogLen)
            {
                _lastLogLen = logs.Count;
                var sb = new StringBuilder();
                foreach (var l in logs) sb.AppendLine(l);
                _log.Text = sb.ToString();
                _log.SelectionStart = _log.Text.Length;
                _log.ScrollToCaret();
            }

            SetComboItems(_refName, names);

            string refError = Str(st, "refError");
            if (Bool(st, "refScanning")) _refHint.Text = "正在识别参照名…";
            else if (refError.Length > 0) _refHint.Text = "识别失败: " + refError;
            else if (items.Count > 0 && names.Length > 0) _refHint.Text = "已识别 " + names.Length + " 个参照名";
            else if (items.Count > 0) _refHint.Text = "这些图纸里没识别到参照名, 可直接手动输入";
            else _refHint.Text = "加入图纸后自动识别参照名";

            if (_refPanel.Visible) PaintRefs(st);
            _btnStart.Enabled = !running && items.Count > 0;
            _btnStop.Enabled = running;

            var o = GetObj(st, "options");
            if (o.Count > 0 && !_filled) { Fill(o); _filled = true; }
        }

        private void PaintRefs(Dictionary<string, object> st = null)
        {
            if (st == null) return;
            _refTable.Rows.Clear();
            string key = _refFilter.Text.Trim().ToLowerInvariant();
            foreach (var r in GetArray(st, "refDetails"))
            {
                string n = Str(r, "name");
                if (key.Length > 0 && n.ToLowerInvariant().IndexOf(key) < 0) continue;
                _refTable.Rows.Add(n + (Bool(r, "xref") ? " (外部参照)" : ""), Path.GetFileName(Str(r, "file")),
                    Int(r, "count"), Str(r, "space"), Int(r, "w") + " × " + Int(r, "h"));
            }
        }

        private void Fill(Dictionary<string, object> o)
        {
            _refName.Text = Str(o, "refName");
            SelectCombo(_space, Str(o, "space"));
            SelectCombo(_frameOrder, Str(o, "frameOrder"));
            SelectCombo(_dpi, Str(o, "dpi"));
            SelectCombo(_paper, Str(o, "paper"));
            SelectCombo(_orientation, Str(o, "orientation"));
            _scale.Text = Str(o, "scale");
            _timeout.Text = Str(o, "timeout");
            _fontsDir.Text = Str(o, "fontsDir");
            SelectCombo(_lineweight, Str(o, "lineweight"));
            _ctb.Text = Str(o, "ctb");
            _offsetX.Text = Str(o, "offsetX");
            _offsetY.Text = Str(o, "offsetY");
            _customW.Text = Str(o, "customW");
            _customH.Text = Str(o, "customH");
            _center.Checked = Bool(o, "center");
            _fit.Checked = Bool(o, "fit");
            _hidden.Checked = Bool(o, "hidden");
            _mono.Checked = Bool(o, "mono");
            _plotstyles.Checked = Bool(o, "plotstyles");
            _mergedName.Text = Str(o, "mergedName");
            _outputDir.Text = Str(o, "outputDir");
            (_modeEach.Checked = Int(o, "mode") == 0).ToString();
            _theme = Str(o, "theme");
            if (string.IsNullOrEmpty(_theme)) _theme = "light";
        }

        private Dictionary<string, object> Collect()
        {
            return new Dictionary<string, object>
            {
                { "refName", _refName.Text }, { "scale", _scale.Text },
                { "offsetX", _offsetX.Text }, { "offsetY", _offsetY.Text },
                { "customW", _customW.Text }, { "customH", _customH.Text },
                { "mergedName", _mergedName.Text }, { "outputDir", _outputDir.Text },
                { "ctb", _ctb.Text }, { "timeout", _timeout.Text },
                { "space", Sel(_space) }, { "paper", Sel(_paper) },
                { "lineweight", Sel(_lineweight) }, { "orientation", Sel(_orientation) },
                { "frameOrder", Sel(_frameOrder) }, { "dpi", Sel(_dpi) },
                { "fontsDir", _fontsDir.Text },
                { "center", _center.Checked }, { "fit", _fit.Checked },
                { "mono", _mono.Checked }, { "plotstyles", _plotstyles.Checked },
                { "hidden", _hidden.Checked },
                { "mode", _modeMerge.Checked ? "1" : "0" },
                { "theme", _theme }
            };
        }

        private void ScheduleSave() { if (_filled) _saveTimer.Start(); }

        private void SaveSettings()
        {
            Api("save-settings", Obj("options", Collect()), null);
        }

        // ---------------------------------------------------------------- 事件

        private void ApplyFolderBatch(DataGridViewRow row, string field, object value)
        {
            var paths = FolderChildPaths(row);
            if (paths.Count == 0) return;
            Api("batch-set", Obj("paths", paths, "changes", Obj(field, value)), delegate { RefreshState(); });
        }

        private void GridCellChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_rendering || _checkToggling || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var row = _grid.Rows[e.RowIndex];
            string p = Cell(row, "path");
            string name = _grid.Columns[e.ColumnIndex].Name;

            // 文件夹控制行: 一次写入该目录下所有图纸
            if (IsFolderRow(row))
            {
                string v = Cell(row, e.ColumnIndex);
                if (v == Mixed) return;   // 「（混合）」只是显示状态, 不作为设置值
                if (name == "refName")
                {
                    if (v == FollowGlobal) v = "";
                    _folderRefPending[p] = v;
                    ApplyFolderBatch(row, "refName", v);
                }
                else if (name == "scale")
                {
                    if (v == FollowGlobal) v = "";
                    ApplyFolderBatch(row, "scale", v);
                }
                else if (name == "plotStyle")
                {
                    if (v == FollowGlobal) v = "";
                    else { var it = PsPath(v); if (it != null) v = it; }
                    _folderPsPending[p] = v;
                    ApplyFolderBatch(row, "plotStyle", v);
                }
                return;
            }

            string body = null;
            if (name == "refName")
            {
                string v = Cell(row, e.ColumnIndex);
                if (v == FollowGlobal) v = "";
                _refPending[p] = v;
                body = "{\"path\":" + _json.Serialize(p) + ",\"refName\":" + _json.Serialize(v) + "}";
            }
            else if (name == "scale") body = "{\"path\":" + _json.Serialize(p) + ",\"scale\":" + _json.Serialize(Cell(row, e.ColumnIndex)) + "}";
            else if (name == "plotStyle")
            {
                string v = Cell(row, e.ColumnIndex);
                if (v == FollowGlobal) v = "";
                else { var it = PsPath(v); if (it != null) v = it; }
                _psPending[p] = v;
                body = "{\"path\":" + _json.Serialize(p) + ",\"plotStyle\":" + _json.Serialize(v) + "}";
            }
            else if (name == "checked")
                body = "{\"path\":" + _json.Serialize(p) + ",\"checked\":" + (BoolCell(row, e.ColumnIndex) ? "true" : "false") + "}";
            if (body != null) ApiRaw(name == "checked" ? "check" : name == "refName" ? "set-ref" : name == "scale" ? "set-scale" : "set-plot-style", body, null);
        }

        private void GridCellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
        {
            // 「输出」列在鼠标按下时就打开文件: 800ms 轮询会整表重建, 若重建正好落在按下与抬起之间,
            // 抬起时的 CellMouseClick 就被吃掉, 表现为要双击两次。按下事件一定先到, 单击即跳转。
            if (e.Button == MouseButtons.Left && e.RowIndex >= 0 && e.ColumnIndex >= 0
                && _grid.Columns[e.ColumnIndex].Name == "out")
            {
                var row = _grid.Rows[e.RowIndex];
                if (IsFolderRow(row)) OpenFolderDir(row);
                else OpenOutput(row);
                return;
            }
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                var row = _grid.Rows[e.RowIndex];
                if (!row.Selected) { _grid.ClearSelection(); row.Selected = true; }
            }
        }

        /// <summary>单击「输出」列的路径: 打开生成好的文件; 还没转换就提示一下。</summary>
        private void OpenOutput(DataGridViewRow row)
        {
            string p = Cell(row, "out");
            if (p.Length > 0) Api("open-file", Obj("path", p), null);
            else Msg("这个文件还没有生成输出");
        }

        /// <summary>
        /// FullRowSelect 下单击只会选中整行: 比例要双击才进编辑态, 下拉/勾选也要多点一次。
        /// 这里把左键单击直接转成对应操作, 行为跟表格里常见的「点一下就能改」一致。
        /// </summary>
        private void GridCellMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var row = _grid.Rows[e.RowIndex];
            string name = _grid.Columns[e.ColumnIndex].Name;
            if (IsFolderRow(row) && name == "name")
            {
                ToggleFolder(row);
                return;
            }
            if (name == "checked")
            {
                ToggleCheckCell(row);
                return;
            }
            if (name == "scale" || name == "refName" || name == "plotStyle")
            {
                var cell = row.Cells[e.ColumnIndex];
                if (cell.ReadOnly) return;
                _grid.CurrentCell = cell;
                _grid.BeginEdit(true);   // 下拉进入编辑态后由 GridEditingControlShowing 自动展开
            }
        }

        /// <summary>深色主题下文件列表的「转换」勾选框与下拉列也自己画，不用系统的浅色样式。</summary>
        private void GridCellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (!Dark || e.RowIndex < 0 || e.ColumnIndex < 0 || e.CellBounds.Width <= 0) return;
            string col = _grid.Columns[e.ColumnIndex].Name;
            if (col != "checked" && col != "refName" && col != "plotStyle") return;

            bool folder = IsFolderRow(_grid.Rows[e.RowIndex]);
            bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
            Color bg = selected ? e.CellStyle.SelectionBackColor : e.CellStyle.BackColor;
            if (bg.IsEmpty) bg = folder ? FolderBackColor(Dark) : SwiftTheme.Card(Dark);
            Color innerBg = folder ? bg : SwiftTheme.Card(Dark);

            if (col == "checked")
            {
                e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.SelectionBackground | DataGridViewPaintParts.Border);
                var box = new Rectangle(
                    e.CellBounds.Left + (e.CellBounds.Width - 14) / 2,
                    e.CellBounds.Top + (e.CellBounds.Height - 14) / 2, 14, 14);
                bool on = e.Value is bool && (bool)e.Value;
                ThemeDraw.Check(e.Graphics, box, on, on ? SwiftTheme.Accent : innerBg,
                    on ? SwiftTheme.Accent : SwiftTheme.Sep(Dark), Color.White);
                e.Handled = true;
                return;
            }

            using (var brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, e.CellBounds);
            var r = new Rectangle(e.CellBounds.Left + 2, e.CellBounds.Top + 3, e.CellBounds.Width - 4, e.CellBounds.Height - 6);
            using (var path = CardPanel.RoundRect(r, 4))
            {
                using (var brush = new SolidBrush(innerBg)) e.Graphics.FillPath(brush, path);
                using (var pen = new Pen(SwiftTheme.SoftSep(Dark))) e.Graphics.DrawPath(pen, path);
            }
            var textRect = new Rectangle(r.Left + 5, r.Top, Math.Max(1, r.Width - 20), r.Height);
            TextRenderer.DrawText(e.Graphics, Convert.ToString(e.Value) ?? "", e.CellStyle.Font ?? SwiftTheme.Body,
                textRect, SwiftTheme.Text(Dark),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            ThemeDraw.Chevron(e.Graphics, new Rectangle(r.Right - 16, r.Top, 15, r.Height), SwiftTheme.Sub(Dark), false);
            using (var pen = new Pen(SwiftTheme.SoftSep(Dark)))
                e.Graphics.DrawLine(pen, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
            e.Handled = true;
        }

        private void ToggleCheckCell(DataGridViewRow row)
        {
            var cell = (DataGridViewCheckBoxCell)row.Cells["checked"];
            bool next = !(cell.Value is bool && (bool)cell.Value);
            _checkToggling = true;
            try
            {
                cell.Value = next;
                if (IsFolderRow(row))
                {
                    ApplyFolderBatch(row, "checked", next);
                }
                else
                {
                    string p = Cell(row, "path");
                    Api("check", Obj("path", p, "checked", next), null);
                }
            }
            finally { _checkToggling = false; }
        }

        /// <summary>
        /// FullRowSelect 下点一次单元格往往只是把行设为当前行, 下拉要点第二/第三次才出来。
        /// 单元格进入编辑态时直接把列表展开, 一次点击即可选值; 候选多时顺便加宽下拉。
        /// </summary>
        private void GridEditingControlShowing(object sender, DataGridViewEditingControlShowingEventArgs e)
        {
            var cb = e.Control as ComboBox;
            if (cb == null || _grid.CurrentCell == null) return;
            string col = _grid.Columns[_grid.CurrentCell.ColumnIndex].Name;
            if (col != "refName" && col != "plotStyle") return;

            // 参照名允许输入候选里没有的名字; 打印样式只能从已有的 CTB/STB 里选
            cb.DropDownStyle = col == "refName" ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList;
            ThemeDraw.ThemeCombo(cb, Dark);
            SizeGridDropDown(cb);
            int row = _grid.CurrentCell.RowIndex;
            int colIndex = _grid.CurrentCell.ColumnIndex;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || !IsHandleCreated || cb.IsDisposed) return;
                var cur = _grid.CurrentCell;
                if (cur == null || cur.RowIndex != row || cur.ColumnIndex != colIndex) return;
                if (!_grid.IsCurrentCellInEditMode) return;
                cb.DroppedDown = true;
            }));
        }

        /// <summary>
        /// 按候选文本实测下拉宽度: 尽量显示完整, 同时限制最大宽度。
        /// DataGridView 会用自己的 Cell.DropDownWidth 覆盖编辑控件, 所以两边都要设。
        /// </summary>
        private static int MeasuredDropDownWidth(IEnumerable<object> items, Font font, int minWidth)
        {
            const int maxWidth = 420; // 96 dpi 下的上限, 高 dpi 按 Ui.S 放大
            int contentWidth = 0;
            var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            font = font ?? SystemFonts.DefaultFont;
            foreach (object item in items)
            {
                string text = item == null ? string.Empty : Convert.ToString(item);
                var size = TextRenderer.MeasureText(text ?? string.Empty, font, new Size(int.MaxValue, int.MaxValue), flags);
                contentWidth = Math.Max(contentWidth, size.Width);
            }
            // ComboItem 左右各留 6px, 再给竖向滚动条和边框留位置
            int width = contentWidth + 14 + SystemInformation.VerticalScrollBarWidth + 2;
            return Math.Min(Ui.S(maxWidth), Math.Max(minWidth, width));
        }

        private static void SizeGridDropDown(ComboBox cb)
        {
            cb.DropDownWidth = MeasuredDropDownWidth(cb.Items.Cast<object>(), cb.Font, Math.Max(cb.Width, Ui.S(160)));
        }

        private static void SizeGridCellDropDown(DataGridViewComboBoxCell cell)
        {
            var font = cell.InheritedStyle.Font ?? cell.OwningColumn?.DefaultCellStyle.Font
                       ?? cell.DataGridView?.Font ?? SystemFonts.DefaultFont;
            cell.DropDownWidth = MeasuredDropDownWidth(cell.Items.Cast<object>(), font,
                Math.Max(cell.OwningColumn?.Width ?? 0, Ui.S(160)));
        }

        private void RemoveSelected()
        {
            var paths = SelectedDrawingPaths().ToArray();
            if (paths.Length == 0) { Msg("请先在列表里选择要移除的文件"); return; }
            Api("remove", Obj("paths", paths), delegate { RefreshState(); });
        }

        private void StartBatch()
        {
            Api("start", Obj("options", Collect()), r =>
            {
                if (r != null && !Bool(r, "ok")) { Msg(Str(r, "error")); return; }
                RefreshState();
            });
        }

        private void ToggleRefPanel() { _refPanel.Visible = !_refPanel.Visible; if (_refPanel.Visible) RefreshState(); }

        private void BatchDialog(string kind)
        {
            var paths = SelectedDrawingPaths().ToArray();
            if (paths.Length == 0) { Msg("请先选择文件"); return; }
            string title = kind == "plotStyle" ? "统一指定打印样式" : kind == "scale" ? "统一设置比例" : "统一设置参照名";
            string hint = kind == "scale" ? "格式 1:100 或 100，留空 = 随全局" : "留空 = 随全局";
            using (var d = new Form { Text = title + "（" + paths.Length + " 个文件）", Size = new Size(480, 160), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, BackColor = SwiftTheme.Back(Dark), ForeColor = SwiftTheme.Text(Dark) })
            {
                d.HandleCreated += delegate { DarkTitleBar.Apply(d.Handle, Dark); };
                d.Controls.Add(new Label { Text = hint, Dock = DockStyle.Top, Height = 30, Padding = new Padding(10, 8, 10, 0), Font = SwiftTheme.Body, ForeColor = SwiftTheme.Text(Dark) });
                var input = new RoundCombo(Dark, true) { Dock = DockStyle.Top, Height = 26, Margin = new Padding(10, 6, 10, 6) };
                if (kind == "plotStyle") { input.Items.Add("随全局"); foreach (var c in _plotStyles) input.Items.Add(Str(c, "name")); }
                d.Controls.Add(input);
                var ok = new RoundButton("应用", Dark, true) { DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 32 };
                d.Controls.Add(ok);
                d.AcceptButton = ok;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string v = input.Text;
                if (kind == "plotStyle")
                {
                    if (v == "随全局") v = "";
                    else { var it = PsPath(v); if (it != null) v = it; }
                }
                Api("batch-set", Obj("paths", paths, "changes", Obj(kind == "plotStyle" ? "plotStyle" : kind, v)), delegate { RefreshState(); });
            }
        }

        private void BatchCmd(string act)
        {
            var paths = SelectedDrawingPaths().ToArray();
            if (paths.Length == 0) { Msg("请先选择文件"); return; }
            if (act == "remove") { Api("remove", Obj("paths", paths), delegate { RefreshState(); }); return; }
            object changes = act == "clearOverrides" ? Obj("clearOverrides", true) : Obj("checked", act == "on");
            Api("batch-set", Obj("paths", paths, "changes", changes), delegate { RefreshState(); });
        }

        private void PickFolderInto(RoundInput target)
        {
            Api("pick-folder", null, r => { string d = Str(r, "dir"); if (d.Length > 0 && IsHandleCreated) BeginInvoke(new Action(() => { target.Text = d; ScheduleSave(); })); });
        }

        private void ToggleTheme()
        {
            _theme = _theme == "dark" ? "light" : "dark";
            if (_helpForm != null && !_helpForm.IsDisposed) _helpForm.Close();   // 帮助窗口按主题配色, 切主题时重开
            var opts = _filled ? Collect() : null;
            _poll.Stop();
            Controls.Clear();
            _filled = false;
            _lastLogLen = -1;
            BuildUi();
            if (IsHandleCreated) DarkTitleBar.Apply(Handle, Dark);
            if (opts != null) { Fill(opts); _filled = true; }
            _poll.Start();
            RefreshState();
            ScheduleSave();
        }

        private void ShowHelp()
        {
            // 帮助是程序内的原生窗口 (WinForms), 不打开浏览器、不依赖本机服务;
            // 已经开着就切过去, 不重复开。
            if (_helpForm != null && !_helpForm.IsDisposed)
            {
                if (_helpForm.WindowState == FormWindowState.Minimized) _helpForm.WindowState = FormWindowState.Normal;
                _helpForm.Activate();
                return;
            }
            _helpForm = new HelpForm(Dark);
            _helpForm.FormClosed += delegate { _helpForm = null; };
            _helpForm.Show(this);
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            _closing = true;
            if (_helpForm != null && !_helpForm.IsDisposed) _helpForm.Close();
            _poll.Stop();
            try { Api("quit", null, null); } catch { }
        }

        // ---------------------------------------------------------------- 拖拽添加
        // 原生 WinForms 拖放能直接拿到磁盘真实路径, 不像浏览器那样只能复制文件到临时目录。

        private void EnableDrop(Control root)
        {
            var controls = new List<Control>();
            CollectControls(root, controls);
            foreach (var c in controls)
            {
                c.AllowDrop = true;
                c.DragEnter -= DropEnter;
                c.DragOver -= DropEnter;
                c.DragLeave -= DropLeave;
                c.DragDrop -= DropFiles;
                c.DragEnter += DropEnter;
                c.DragOver += DropEnter;
                c.DragLeave += DropLeave;
                c.DragDrop += DropFiles;
            }
        }

        private static void CollectControls(Control c, List<Control> all)
        {
            all.Add(c);
            foreach (Control child in c.Controls) CollectControls(child, all);
        }

        private static bool HasFileDrop(IDataObject data)
        {
            return data != null && data.GetDataPresent(DataFormats.FileDrop);
        }

        private void DropEnter(object sender, DragEventArgs e)
        {
            if (!HasFileDrop(e.Data)) return;
            e.Effect = DragDropEffects.Copy;
            if (_dropHint == null) return;
            _dropHint.Location = new Point((ClientSize.Width - _dropHint.Width) / 2, 46);
            _dropHint.Visible = true;
            _dropHint.BringToFront();
        }

        private void DropLeave(object sender, EventArgs e)
        {
            if (_dropHint == null || !_dropHint.Visible) return;
            if (!RectangleToScreen(ClientRectangle).Contains(Cursor.Position)) _dropHint.Visible = false;
        }

        private void DropFiles(object sender, DragEventArgs e)
        {
            if (_dropHint != null) _dropHint.Visible = false;
            if (!HasFileDrop(e.Data)) return;
            e.Effect = DragDropEffects.Copy;

            var dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (dropped == null || dropped.Length == 0) return;

            var files = new List<string>();
            int pending = 0;
            foreach (string p in dropped)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (Directory.Exists(p))
                {
                    pending++;
                    Api("add", Obj("dir", p, "recursive", true), delegate { if (--pending == 0) RefreshState(); });
                }
                else if (File.Exists(p) && IsDrawingPath(p))
                {
                    files.Add(p);
                }
            }
            if (files.Count > 0)
            {
                pending++;
                Api("add", Obj("paths", files), delegate { if (--pending == 0) RefreshState(); });
            }
            if (pending == 0) Msg("拖入的内容里没有 dwg / dxf 图纸");
        }

        private static bool IsDrawingPath(string path)
        {
            string ext = Path.GetExtension(path);
            return string.Equals(ext, ".dwg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".dxf", StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------- HTTP 调用

        private void Api(string action, object body, Action<Dictionary<string, object>> done, bool quiet = false)
        {
            string data = body == null ? "{}" : _json.Serialize(body);
            ApiRaw(action, data, done, quiet);
        }

        private void ApiRaw(string action, string body, Action<Dictionary<string, object>> done, bool quiet = false)
        {
            Task.Run(() =>
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(_apiBase + "api/" + action);
                    req.Method = "POST";
                    req.ContentType = "application/json; charset=utf-8";
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = bytes.Length;
                    using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        var obj = _json.Deserialize<Dictionary<string, object>>(text) ?? new Dictionary<string, object>();
                        if (IsHandleCreated && !IsDisposed)
                        {
                            object err;
                            if (obj.TryGetValue("error", out err))
                                BeginInvoke(new Action(() => Msg(Convert.ToString(err))));
                            else if (done != null)
                                BeginInvoke(new Action(() => done(obj)));
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!quiet) try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => Msg(ex.Message))); } catch { }
                }
            });
        }

        private void Msg(string text)
        {
            try { MessageBox.Show(this, text, "DWG/DXF 批量转 PDF", MessageBoxButtons.OK, MessageBoxIcon.Information); } catch { }
        }

        // ---------------------------------------------------------------- 辅助

        private sealed class ComboItem
        {
            public string Text, Value;
            public ComboItem(string t, string v) { Text = t; Value = v; }
            public override string ToString() { return Text; }
        }

        private static Dictionary<string, object> Obj(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[Convert.ToString(kv[i])] = kv[i + 1];
            return d;
        }

        private static Dictionary<string, object> GetObj(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v as Dictionary<string, object> ?? new Dictionary<string, object>() : new Dictionary<string, object>();
        }

        private static List<Dictionary<string, object>> GetArray(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return new List<Dictionary<string, object>>();
            var list = v as System.Collections.ArrayList;
            if (list == null) return new List<Dictionary<string, object>>();
            return list.Cast<object>().OfType<Dictionary<string, object>>().ToList();
        }

        private static List<object> GetArrayObj(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return new List<object>();
            var list = v as System.Collections.ArrayList;
            return list == null ? new List<object>() : list.Cast<object>().ToList();
        }

        private static List<string> GetStrings(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return new List<string>();
            var list = v as System.Collections.ArrayList;
            if (list == null) return new List<string>();
            return list.Cast<object>().Select(x => Convert.ToString(x) ?? "").ToList();
        }

        private static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v) : "";
        }

        private static bool Bool(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return false;
            if (v is bool) return (bool)v;
            string s = Convert.ToString(v);
            return s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static int Int(Dictionary<string, object> d, string key)
        {
            object v;
            int i;
            return d.TryGetValue(key, out v) && int.TryParse(Convert.ToString(v), out i) ? i : 0;
        }

        private static long Int64(Dictionary<string, object> d, string key)
        {
            object v;
            long i;
            return d.TryGetValue(key, out v) && long.TryParse(Convert.ToString(v), out i) ? i : 0;
        }

        private static string FmtSize(long n)
        {
            if (n <= 0) return "";
            if (n < 1024) return n + " B";
            if (n < 1048576) return (n / 1024.0).ToString("0.0") + " KB";
            return (n / 1048576.0).ToString("0.0") + " MB";
        }

        private static string ShortStatus(string s)
        {
            if (string.IsNullOrEmpty(s)) return "·";
            if (s.StartsWith("成功")) return "✓ 成功";
            if (s.StartsWith("失败")) return "✕ 失败";
            if (s.StartsWith("待处理")) return "· 待处理";
            if (s.StartsWith("转换中")) return "… 转换中";
            return s.Length > 6 ? s.Substring(0, 6) : s;
        }

        private static string Cell(DataGridViewRow row, string col)
        {
            if (row == null || !row.DataGridView.Columns.Contains(col)) return "";
            return Convert.ToString(row.Cells[col].Value) ?? "";
        }

        private static string Cell(DataGridViewRow row, int i)
        {
            return row == null || i >= row.Cells.Count ? "" : (Convert.ToString(row.Cells[i].Value) ?? "");
        }

        private static bool BoolCell(DataGridViewRow row, int i)
        {
            object v = row.Cells[i].Value;
            return v is bool && (bool)v;
        }

        private static void SelectCombo(ComboBox c, string value)
        {
            foreach (object o in c.Items)
            {
                string s = o is ComboItem ? ((ComboItem)o).Value : Convert.ToString(o);
                if (string.Equals(s, value, StringComparison.OrdinalIgnoreCase)) { c.SelectedItem = o; return; }
            }
        }

        /// <summary>
        /// 只在候选真的变化时才重建下拉项。参照名下拉以前每 800ms 清一次,
        /// 展开时改 Items 会让原生列表重排/闪一下, 还白白触发自动保存。
        /// 正在展开时干脆跳过, 收起后由下一帧补齐。
        /// </summary>
        private static void SetComboItems(ComboBox c, string[] items)
        {
            if (c == null || c.DroppedDown) return;
            items = items ?? new string[0];
            if (c.Items.Count == items.Length)
            {
                bool same = true;
                for (int i = 0; i < items.Length; i++)
                {
                    if (!string.Equals(Convert.ToString(c.Items[i]), items[i], StringComparison.Ordinal))
                    { same = false; break; }
                }
                if (same) return;
            }
            var rc = c as RoundCombo;
            if (rc != null) rc.SuppressChangeEvents = true;
            c.BeginUpdate();
            try
            {
                c.Items.Clear();
                foreach (string s in items) c.Items.Add(s);
            }
            finally
            {
                c.EndUpdate();
                if (rc != null) rc.SuppressChangeEvents = false;
            }
        }

        private static string Sel(ComboBox c)
        {
            if (c.SelectedItem is ComboItem) return ((ComboItem)c.SelectedItem).Value;
            return c.Text;
        }

        private string PsName(string path)
        {
            foreach (var c in _plotStyles) if (string.Equals(Str(c, "path"), path, StringComparison.OrdinalIgnoreCase)) return Str(c, "name");
            return null;
        }

        private string PsPath(string name)
        {
            foreach (var c in _plotStyles) if (string.Equals(Str(c, "name"), name, StringComparison.OrdinalIgnoreCase)) return Str(c, "path");
            return null;
        }
    }
}
