// DwgBatchPlotTool — DWG/DXF 批量转 PDF 的界面程序
// 作者: 唐明龙 (QQ 979123550)
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// 隐藏声明: 写进程序集元数据, 界面不显示, 但 exe 里可提取
[assembly: System.Reflection.AssemblyMetadata("LicenseNotice", "本程序开源免费使用，严禁转卖，否则生儿子没屁眼。")]

namespace DwgBatchPlotTool
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var host = new HtmlHost();
            string url;
            if (!host.Start(out url))
            {
                MessageBox.Show("无法启动本机服务 (17845-17889 端口都被占用)。\r\n请关闭占用这些端口的程序后重试。",
                    "DWG/DXF 批量转 PDF", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }

            if (Array.IndexOf(args, "--no-browser") >= 0)
            {
                // 无界面模式: 只把地址打印出来, 供脚本使用
                host.AutoQuitWhenClientLost = true;
                Console.WriteLine("URL: " + url);
                Console.Out.Flush();
                host.WaitForExit();
                return 0;
            }

            // 开发/文档用: 原生界面也把地址打出来, 截图脚本靠它调用接口塞样例图纸
            if (Array.IndexOf(args, "--print-url") >= 0)
            {
                Console.WriteLine("URL: " + url);
                Console.Out.Flush();
            }

            // 纯 WinForms 原生界面, 不打开浏览器
            Application.Run(new MainForm(url, host.UiTheme, host));
            return 0;
        }
    }
}

// 本程序开源免费使用，严禁转卖，否则生儿子没屁眼。
