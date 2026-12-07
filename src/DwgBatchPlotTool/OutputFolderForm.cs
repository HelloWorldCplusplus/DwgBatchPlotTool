// DwgBatchPlotTool — 输出目录窗口 (不依赖资源管理器, 系统限制外部程序打开文件夹时也能用)
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace DwgBatchPlotTool
{
    /// <summary>程序内的文件夹浏览窗口: 列表显示文件和子目录, 双击用默认程序打开。</summary>
    internal sealed class OutputFolderForm : Form
    {
        private readonly bool _dark;
        private readonly Label _path;
        private readonly Label _hint;
        private readonly ListView _list;
        private string _current;
        private readonly string _note;

        public OutputFolderForm(string dir, bool dark, string note = null)
        {
            _dark = dark;
            _current = dir;
            _note = note;
            Text = "输出目录 — " + dir;
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(720, 420);
            Size = new Size(900, 620);
            BackColor = SwiftTheme.Back(dark);
            ForeColor = SwiftTheme.Text(dark);
            HandleCreated += delegate { DarkTitleBar.Apply(Handle, dark); };

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(12, 10, 12, 10) };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 74));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            Controls.Add(root);

            var head = new Panel { Dock = DockStyle.Fill };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 32, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
            _hint = new Label
            {
                Text = "系统限制了程序直接打开资源管理器，这里直接显示目录内容",
                Dock = DockStyle.Top,
                Height = 18,
                Font = SwiftTheme.Small,
                ForeColor = SwiftTheme.Sub(dark),
                AutoEllipsis = true
            };
            _path = new Label
            {
                Text = dir,
                Dock = DockStyle.Top,
                Height = 20,
                Font = SwiftTheme.BodyBold,
                ForeColor = SwiftTheme.Text(dark),
                AutoEllipsis = true
            };
            buttons.Controls.Add(MkBtn("上一级", 80, delegate { Go(Path.GetDirectoryName(Current)); }));
            buttons.Controls.Add(MkBtn("刷新", 64, RefreshList));
            buttons.Controls.Add(MkBtn("打开所选", 92, OpenSelected));
            buttons.Controls.Add(MkBtn("在资源管理器中打开", 160, OpenInExplorer));
            buttons.Controls.Add(MkBtn("复制路径", 92, CopyPath));
            head.Controls.Add(buttons);
            head.Controls.Add(_hint);
            head.Controls.Add(_path);
            root.Controls.Add(head, 0, 0);

            _list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = false,
                BorderStyle = BorderStyle.None,
                BackColor = SwiftTheme.Card(dark),
                ForeColor = SwiftTheme.Text(dark),
                Font = SwiftTheme.Body
            };
            _list.Columns.Add("名称", 400);
            _list.Columns.Add("大小", 90, HorizontalAlignment.Right);
            _list.Columns.Add("修改时间", 150);
            _list.DoubleClick += delegate { OpenSelected(); };
            root.Controls.Add(_list, 0, 1);

            var foot = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
            foot.Controls.Add(MkBtn("关闭", 80, delegate { Close(); }));
            root.Controls.Add(foot, 0, 2);

            RefreshList();
        }

        internal string Current { get { return _current ?? ""; } }

        private string HintText
        {
            get
            {
                const string tip = "已在此显示目录内容；如需在资源管理器中打开，可能需要以管理员权限运行本程序";
                return string.IsNullOrEmpty(_note) ? tip : tip + "（" + _note + "）";
            }
        }

        private Button MkBtn(string text, int width, Action click)
        {
            var b = new RoundButton(text, _dark);
            b.Width = width;
            b.Height = 30;
            b.Margin = new Padding(0, 2, 6, 2);
            b.Click += delegate { try { click(); } catch (Exception ex) { Msg(ex.Message); } };
            return b;
        }

        private void Go(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            if (!Directory.Exists(dir)) { Msg("目录不存在: " + dir); return; }
            _current = dir;
            RefreshList();
        }

        private void RefreshList()
        {
            if (string.IsNullOrEmpty(_current)) return;
            if (!Directory.Exists(_current))
            {
                _hint.Text = "目录不存在: " + _current;
                _list.Items.Clear();
                return;
            }
            _path.Text = _current;
            Text = "输出目录 — " + _current;
            _hint.Text = HintText;

            _list.BeginUpdate();
            _list.Items.Clear();
            try
            {
                foreach (var d in new DirectoryInfo(_current).GetDirectories()
                             .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var it = new ListViewItem(d.Name) { Tag = d.FullName, ForeColor = SwiftTheme.Sub(_dark) };
                    it.SubItems.Add("");
                    it.SubItems.Add(d.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                    _list.Items.Add(it);
                }
                foreach (var f in new DirectoryInfo(_current).GetFiles()
                             .OrderByDescending(x => x.LastWriteTime))
                {
                    var it = new ListViewItem(f.Name) { Tag = f.FullName };
                    it.SubItems.Add(SizeText(f.Length));
                    it.SubItems.Add(f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                    _list.Items.Add(it);
                }
            }
            catch (Exception ex) { _hint.Text = "读取目录失败: " + ex.Message; }
            _list.EndUpdate();
            if (_list.Items.Count == 0) _hint.Text = "这个目录里还没有文件";
        }

        private static string SizeText(long n)
        {
            if (n < 1024) return n + " B";
            if (n < 1024 * 1024) return (n / 1024.0).ToString("0.0") + " KB";
            return (n / 1048576.0).ToString("0.0") + " MB";
        }

        private void OpenSelected()
        {
            if (_list.SelectedItems.Count == 0) return;
            string path = _list.SelectedItems[0].Tag as string;
            if (string.IsNullOrEmpty(path)) return;
            if (Directory.Exists(path)) { Go(path); return; }
            Exception err = ShellOpen.Open(path);
            if (err != null) Msg(err.Message);
        }

        private void OpenInExplorer()
        {
            Exception err = ShellOpen.OpenFolder(Current);
            if (err != null) Msg(err.Message);
        }

        private void CopyPath()
        {
            try { Clipboard.SetText(Current); _hint.Text = "路径已复制到剪贴板: " + Current; } catch { }
        }

        private void Msg(string text)
        {
            MessageBox.Show(this, text, "输出目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}

// 本程序开源免费使用，严禁转卖，否则生儿子没屁眼。
