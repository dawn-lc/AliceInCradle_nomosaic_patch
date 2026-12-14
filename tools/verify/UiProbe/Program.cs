using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace UiTest2
{
    internal static class Program
    {
        private static object Field(object obj, string name, Type type)
        {
            FieldInfo f = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f == null) throw new InvalidOperationException("no field " + name);
            return f.GetValue(obj);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            // 备份用户真实设置，跑完必须还原——否则会把临时游戏目录写进用户配置
            string settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AIC_nomosaic_tool", "settings.txt");
            string backup = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;

            try
            {
                return Run(args);
            }
            finally
            {
                try
                {
                    if (backup != null) File.WriteAllText(settingsPath, backup);
                    else if (File.Exists(settingsPath)) File.Delete(settingsPath);
                }
                catch { }
            }
        }

        private static int Run(string[] args)
        {
            string toolPath = args[0];
            string gameRoot = args[1];
            bool autoUpdate = args.Length > 2 && args[2] == "1";

            string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIC_nomosaic_tool");
            Directory.CreateDirectory(appData);
            File.WriteAllText(Path.Combine(appData, "settings.txt"),
                "GamePath=" + gameRoot + "\r\nAutoUpdateBepInEx=" + (autoUpdate ? "1" : "0") + "\r\nLastBepInExCheckUtc=0\r\n");

            Application.EnableVisualStyles();
            Assembly asm = Assembly.LoadFrom(toolPath);
            Type formType = asm.GetType("AicNoMosaic.MainForm", true);
            object form = Activator.CreateInstance(formType);
            var f = (Form)form;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new System.Drawing.Point(-6000, -6000);   // 屏幕外，避免打扰用户
            f.Opacity = 1;
            f.Show();

            string last = "";
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(100);
                var status = (Label)Field(form, "_statusLabel", formType);
                last = status.Text ?? "";
                if (last.Contains("已是最新") || last.Contains("更新到") || last.Contains("失败") ||
                    last.Contains("新版本") || last.Contains("已取消"))
                {
                    // 再多泵一会儿，让 RefreshState 完成
                    for (int i = 0; i < 30; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(50); }
                    break;
                }
            }

            // 可选：模拟用户切换到另一个游戏目录，验证「切换后也会自动检查」
            if (args.Length > 4)
            {
                string switchTo = args[4];
                formType.GetMethod("SelectGameRoot", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(form, new object[] { switchTo });
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 60)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(100);
                    var st = ((Label)Field(form, "_statusLabel", formType)).Text ?? "";
                    if (st.Contains("已是最新") || st.Contains("更新到") || st.Contains("失败") || st.Contains("新版本")) break;
                }
                Console.WriteLine("after switch to " + switchTo);
            }

            var btn = (Button)Field(form, "_bepInExButton", formType);
            var chk = (CheckBox)Field(form, "_autoUpdateCheck", formType);
            var state = (Label)Field(form, "_stateLabel", formType);
            var status2 = (Label)Field(form, "_statusLabel", formType);
            var install = (Button)Field(form, "_installButton", formType);
            Console.WriteLine("btn      = " + btn.Text + "  enabled=" + btn.Enabled);
            Console.WriteLine("checkbox = " + chk.Text + "  checked=" + chk.Checked);
            Console.WriteLine("state    = " + state.Text);
            Console.WriteLine("status   = " + status2.Text);
            Console.WriteLine("install  = " + install.Text);
            Console.WriteLine("--- menus ---");
            foreach (ToolStripMenuItem top in f.MainMenuStrip.Items)
            {
                Console.WriteLine("[" + top.Text + "]");
                foreach (ToolStripItem it in top.DropDownItems)
                {
                    var mi = it as ToolStripMenuItem;
                    Console.WriteLine("   - " + (mi == null ? "<separator>" : mi.Text));
                }
            }

            if (args.Length > 3)
            {
                string png = args[3];
                using (var bmp = new System.Drawing.Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, f.Width, f.Height));
                    bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
                }
                Console.WriteLine("png = " + png + "  size=" + f.Width + "x" + f.Height);
            }

            f.Close();
            f.Dispose();
            return 0;
        }
    }
}