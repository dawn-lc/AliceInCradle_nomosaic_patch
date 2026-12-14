using System;
using System.Drawing;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace AicNoMosaic.Tests
{
    internal sealed class UiSnapshot
    {
        public string ButtonText;
        public string StatusText;
        public string StateText;
        public bool AutoUpdateChecked;
        public bool InstallEnabled;
    }

    /// <summary>
    /// 离屏跑主窗体：窗口放到 (-6000,-6000)、不进任务栏、不抢焦点，
    /// 泵消息直到状态栏出现结论（或超时），再读控件文本。
    /// </summary>
    internal static class UiHost
    {
        public static UiSnapshot Run(string gameRoot, bool autoUpdate, string switchTo, int maxSeconds)
        {
            UiSnapshot result = null;
            Exception failure = null;
            var thread = new Thread(delegate()
            {
                try { result = RunCore(gameRoot, autoUpdate, switchTo, maxSeconds); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(maxSeconds + 90)))
                throw new TimeoutException("UI 用例超过 " + (maxSeconds + 90) + " 秒仍未结束");
            if (failure != null) throw new InvalidOperationException("UI 用例失败：" + failure.Message, failure);
            return result;
        }

        public static UiSnapshot Run(string gameRoot, bool autoUpdate, string switchTo)
        {
            return Run(gameRoot, autoUpdate, switchTo, 90);
        }

        private static UiSnapshot RunCore(string gameRoot, bool autoUpdate, string switchTo, int maxSeconds)
        {
            TestEnv.WriteSettings(gameRoot, autoUpdate);
            AppSettings.Load();
            Application.EnableVisualStyles();

            Type formType = typeof(MainForm);
            var form = (Form)Activator.CreateInstance(formType);
            form.ShowInTaskbar = false;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-6000, -6000);
            form.Opacity = 1;
            form.Show();

            try
            {
                Pump(form, formType, maxSeconds);
                if (!string.IsNullOrEmpty(switchTo))
                {
                    MethodInfo select = formType.GetMethod("SelectGameRoot",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    if (select == null) throw new InvalidOperationException("找不到 SelectGameRoot，测试需要同步更新");
                    select.Invoke(form, new object[] { switchTo });
                    Pump(form, formType, maxSeconds);
                }
                return Snapshot(form, formType);
            }
            finally
            {
                try { form.Close(); } catch { }
                try { form.Dispose(); } catch { }
            }
        }

        private static void Pump(Form form, Type formType, int maxSeconds)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(maxSeconds);
            while (DateTime.UtcNow < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(80);
                if (IsSettled(ReadStatus(form, formType)))
                {
                    Settle();
                    return;
                }
            }
            Settle();
        }

        private static bool IsSettled(string status)
        {
            if (string.IsNullOrEmpty(status)) return false;
            return status.Contains("已是最新") || status.Contains("更新到") || status.Contains("失败")
                || status.Contains("新版本") || status.Contains("已取消") || status.Contains("未安装");
        }

        private static void Settle()
        {
            for (int i = 0; i < 20; i++)
            {
                Application.DoEvents();
                Thread.Sleep(40);
            }
        }

        private static string ReadStatus(Form form, Type formType)
        {
            Label label = ReadControl(form, formType, "_statusLabel") as Label;
            return label == null ? "" : label.Text;
        }

        private static object ReadControl(Form form, Type formType, string fieldName)
        {
            FieldInfo field = formType.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            return field == null ? null : field.GetValue(form);
        }

        private static UiSnapshot Snapshot(Form form, Type formType)
        {
            var snap = new UiSnapshot();
            var button = ReadControl(form, formType, "_bepInExButton") as Button;
            var status = ReadControl(form, formType, "_statusLabel") as Label;
            var state = ReadControl(form, formType, "_stateLabel") as Label;
            var auto = ReadControl(form, formType, "_autoUpdateCheck") as CheckBox;
            if (button != null)
            {
                snap.ButtonText = button.Text;
                snap.InstallEnabled = button.Enabled;
            }
            if (status != null) snap.StatusText = status.Text;
            if (state != null) snap.StateText = state.Text;
            if (auto != null) snap.AutoUpdateChecked = auto.Checked;
            return snap;
        }
    }
}
