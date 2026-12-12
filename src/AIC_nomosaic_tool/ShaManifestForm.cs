using System;
using System.Drawing;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AicNoMosaic
{
    /// <summary>
    /// 完整性清单体检（只读）：把 ShaManifest.Inspect 的结果渲染成可直接粘贴到 issue 的报告。
    ///
    /// 设计要点：
    ///   * 绝对只读 —— 不打补丁、不改清单、不建任何文件；
    ///   * 扫描（30+ 个文件的 SHA-256）放到线程池上跑，窗口保持可拖动/可关闭；
    ///   * 报告是纯文本、等宽字体，便于用户复制反馈。
    /// 用途：游戏提示"文件完整性校验失败"、怀疑装过别家补丁/手工替换过 DLL 时自查。
    /// </summary>
    internal sealed class ShaManifestForm : Form
    {
        private readonly string _gameRoot;

        private Label _pathLabel;
        private Label _statusLabel;
        private TextBox _reportBox;
        private Button _refreshButton;
        private Button _copyButton;
        private Button _closeButton;

        public ShaManifestForm(string gameRoot)
        {
            _gameRoot = gameRoot;
            InitUi();
            Shown += (s, e) => RefreshReport();
        }

        // ================================ UI ================================

        private void InitUi()
        {
            Text = "完整性清单体检（只读）";
            Font = new Font("Microsoft YaHei", 10F);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowIcon = false;
            ClientSize = new Size(680, 500);
            MinimumSize = new Size(560, 380);

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Padding = new Padding(12),
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40F));       // 路径说明
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));       // 报告正文
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));            // 摘要
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));            // 按钮
            Controls.Add(layout);

            _pathLabel = new Label
            {
                Text = "",
                Dock = DockStyle.Fill,
                AutoSize = false,
                AutoEllipsis = true,
                ForeColor = Color.DimGray,
                Margin = new Padding(0, 0, 0, 6),
            };
            layout.Controls.Add(_pathLabel, 0, 0);

            _reportBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                WordWrap = false,
                ScrollBars = ScrollBars.Both,
                Font = new Font("Consolas", 9F),
                BackColor = Color.White,
                Text = "正在读取清单…",
                Margin = new Padding(0),
            };
            layout.Controls.Add(_reportBox, 0, 1);

            _statusLabel = new Label
            {
                Text = "",
                AutoSize = true,
                ForeColor = Color.DimGray,
                Margin = new Padding(0, 6, 0, 6),
            };
            layout.Controls.Add(_statusLabel, 0, 2);

            var buttons = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft,
                Dock = DockStyle.Fill,
                AutoSize = true,
                Margin = new Padding(0),
            };
            _closeButton = new Button
            {
                Text = "关闭",
                AutoSize = true,
                MinimumSize = new Size(96, 30),
                DialogResult = DialogResult.Cancel,
            };
            _copyButton = new Button { Text = "复制报告", AutoSize = true, MinimumSize = new Size(96, 30) };
            _refreshButton = new Button { Text = "重新扫描", AutoSize = true, MinimumSize = new Size(96, 30) };

            _copyButton.Click += (s, e) => CopyReport();
            _refreshButton.Click += (s, e) => RefreshReport();
            buttons.Controls.Add(_closeButton);
            buttons.Controls.Add(_copyButton);
            buttons.Controls.Add(_refreshButton);
            layout.Controls.Add(buttons, 0, 3);

            AcceptButton = _refreshButton;
            CancelButton = _closeButton;
        }

        // ============================== 扫描 ================================

        private async void RefreshReport()
        {
            SetBusy(true);
            _statusLabel.Text = "扫描中…";
            _reportBox.Text = "正在计算清单条目的 SHA-256，请稍候…";

            string dataDir = GameFiles.DataDir(_gameRoot);
            string manifest = GameFiles.ShaManifestPath(_gameRoot);
            string report;
            string summary;
            try
            {
                ShaManifest.ManifestReport result =
                    await Task.Run(() => ShaManifest.Inspect(manifest, dataDir));
                report = BuildReport(result, dataDir);
                summary = result.Found
                    ? "条目 " + result.EntryCount
                      + " / 不一致 " + result.MismatchedCount
                      + " / 读不到 " + result.UnreadableCount
                      + " / 非法 " + result.InvalidCount
                    : "未找到清单文件（该版本可能不做完整性校验）";
            }
            catch (Exception ex)
            {
                report = "读取清单失败：" + ex.GetType().Name + " " + ex.Message;
                summary = "读取失败";
            }

            if (IsDisposed || Disposing) return;   // 扫描期间用户关掉窗口：别再碰已释放的控件
            SetBusy(false);
            _reportBox.Text = report;
            _statusLabel.Text = summary;
            _pathLabel.Text = "游戏目录：" + _gameRoot + Environment.NewLine + "清单文件：" + manifest;
        }

        private void CopyReport()
        {
            try { Clipboard.SetText(_reportBox.Text ?? ""); }
            catch { /* 剪贴板被占用等异常不影响窗口 */ }
        }

        private void SetBusy(bool busy)
        {
            _refreshButton.Enabled = !busy;
            _copyButton.Enabled = !busy;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }

        // ============================== 报告 ================================

        private static string BuildReport(ShaManifest.ManifestReport r, string dataDir)
        {
            var sb = new StringBuilder(2048);
            sb.AppendLine("完整性清单体检（只读，不会修改任何文件）");
            sb.AppendLine("------------------------------------------------------------");
            sb.AppendLine("清单文件：" + (r.ManifestPath ?? ""));
            sb.AppendLine("基准目录：" + (r.DataDir ?? dataDir));

            if (!r.Found)
            {
                sb.AppendLine();
                sb.AppendLine("结论：未找到清单文件。");
                sb.AppendLine("  * AIC 0.30 起才有 StreamingAssets/_sha.txt（上游文档里提到过 hash.txt 备名，本工具两种都认）；");
                sb.AppendLine("  * 老版本（如 0.20 及更早）不做完整性校验，不显示清单属于正常现象，无需处理。");
                return sb.ToString();
            }

            sb.AppendLine();
            sb.AppendLine("条目总数：" + r.EntryCount);
            sb.AppendLine("哈希不一致：" + r.MismatchedCount);
            sb.AppendLine("读不到文件：" + r.UnreadableCount);
            sb.AppendLine("非法条目：" + r.InvalidCount
                + "（绝对路径 / 含 .. / 哈希格式异常 —— 只统计，绝不读取）");
            sb.AppendLine("行数为奇数：" + (r.OddTrailingLine ? "是（末行按原样保留，不参与配对）" : "否"));
            sb.AppendLine();

            sb.AppendLine("目标条目 " + ShaManifest.ManagedEntry + "：");
            if (!r.TargetEntryPresent)
            {
                sb.AppendLine("  清单中没有该条目。");
                sb.AppendLine("  本工具只更新清单里已有的条目，不会追加新条目；去码补丁仍会正常生效。");
            }
            else
            {
                sb.AppendLine("  清单记录：" + (r.TargetEntryHash ?? "(无)"));
                sb.AppendLine("  磁盘实际：" + (r.TargetEntryActualHash ?? "(读取失败)"));
                bool same = r.TargetEntryActualHash != null
                    && string.Equals(r.TargetEntryHash, r.TargetEntryActualHash, StringComparison.OrdinalIgnoreCase);
                sb.AppendLine("  结论：" + (same ? "一致" : "不一致"));
            }
            sb.AppendLine();

            AppendDetail(sb, "不一致条目", r.Mismatched, r.MismatchedCount,
                "打补丁后这里的 Assembly-CSharp.dll 应随之更新；若它不一致，说明装过别家补丁或手工替换过 DLL，重新安装一次本工具补丁即可让工具重写清单。");
            AppendDetail(sb, "读不到条目", r.Unreadable, r.UnreadableCount,
                "文件缺失或被独占锁定；若这些文件本就不存在（如删过 DLC/插件），游戏校验可能报错。");
            AppendDetail(sb, "非法条目", r.Invalid, r.InvalidCount,
                "清单内容被改坏，或来自其它版本；本工具不会读取这些路径。");

            sb.AppendLine("------------------------------------------------------------");
            sb.AppendLine("提示：本窗口只读。若游戏提示“文件完整性校验失败”，先重新安装一次去码补丁");
            sb.AppendLine("      （工具会把清单里 Assembly-CSharp.dll 的哈希改成补丁后的实际值）。");
            return sb.ToString();
        }

        private static void AppendDetail(StringBuilder sb, string title, System.Collections.Generic.List<string> items,
            int total, string hint)
        {
            sb.AppendLine(title + "（" + total + " 条" + (total > items.Count ? "，仅显示前 " + items.Count + " 条" : "") + "）：");
            if (items.Count == 0)
            {
                sb.AppendLine("  （无）");
            }
            else
            {
                foreach (string item in items) sb.AppendLine("  " + item);
            }
            if (total > 0) sb.AppendLine("  说明：" + hint);
            sb.AppendLine();
        }
    }
}
