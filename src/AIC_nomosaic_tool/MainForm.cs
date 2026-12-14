using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AicNoMosaic
{
    /// <summary>
    /// 主窗口：选择游戏目录 → 安装/卸载补丁 → 调试设置。
    /// 动识别/exe 选择/调试编辑，并新增：
    /// 拖拽支持、记住上次目录、原子写回、自动备份、补丁状态显示。
    /// </summary>
    internal sealed class MainForm : Form
    {
        private const string AppVersion = "v2.8.0";
        private const string ReleasesUrl = "https://github.com/dawn-lc/AliceInCradle_nomosaic_patch/releases";
        private const string ReadmeUrl = "https://github.com/dawn-lc/AliceInCradle_nomosaic_patch/blob/main/README.md";

        private Label _titleLabel;
        private Label _versionLabel;
        private Label _pathLabel;
        private Label _stateLabel;
        private Label _statusLabel;
        private Button _chooseButton;
        private Button _bepInExButton;
        private CheckBox _autoUpdateCheck;
        private Button _installButton;
        private Button _uninstallButton;
        private string _gameRoot = "";

        /// <summary>最近一次查到的 BepInEx 最新版（空 = 未知/未查）。</summary>
        private string _latestBepInExVersion = "";

        /// <summary>本次会话是否已做过自动更新检查（避免重复联网/写盘）。</summary>
        private bool _autoUpdateAttempted;

        /// <summary>自动更新流程互斥（防止与手动安装并发写盘）。</summary>
        private bool _autoUpdateRunning;

        private readonly System.Threading.CancellationTokenSource _lifetimeCts =
            new System.Threading.CancellationTokenSource();

        public MainForm()
        {
            InitUi();
            InitWiring();
            LoadOrDetectGame();

            // BepInEx 自动检查/更新放在窗体显示后（此时才有句柄，能安全更新状态栏）
            Shown += (s, e) => MaybeAutoUpdateBepInExAsync();
            FormClosing += (s, e) =>
            {
                try { _lifetimeCts.Cancel(); } catch { }
            };
        }

        // ================================ UI ================================

        private void InitUi()
        {
            Font baseFont = new Font("Microsoft YaHei", 10F);
            Font bigFont = new Font("Microsoft YaHei", 17F, FontStyle.Bold);
            Font smallFont = new Font("Microsoft YaHei", 8.5F);

            Text = "Alice In Cradle 补丁工具 " + AppVersion;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            // 标题栏：无图标、无最大化/最小化（仅留 ✕；退出另有 文件→退出）
            MaximizeBox = false;
            MinimizeBox = false;
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = baseFont;
            AllowDrop = true;

            var menu = new MenuStrip();
            var toolsMenu = new ToolStripMenuItem("工具(&T)");
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("检查 BepInEx 更新(&U)…", null, (s, e) => CheckBepInExUpdateAsync()));
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("安装或更新 BepInEx 框架(&B)…", null, (s, e) => InstallBepInExAsync()));
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("从本地 zip 安装 BepInEx…", null, (s, e) => InstallBepInExFromZipAsync()));
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("从缓存离线安装 BepInEx…", null, (s, e) => InstallBepInExFromCacheAsync()));
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("打开 BepInEx 下载页(&P)", null, (s, e) => OpenUrl(BepInExRelease.ReleasesPage)));
            toolsMenu.DropDownItems.Add(new ToolStripSeparator());
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("游戏调试设置(&D)", null, (s, e) => ShowDebugSettings()));
            toolsMenu.DropDownItems.Add(new ToolStripMenuItem("完整性清单体检(&S)…", null, (s, e) => ShowShaManifestDiagnostics()));
            var helpMenu = new ToolStripMenuItem("帮助(&H)");
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("教程文档（工具说明）(&A)", null, (s, e) => OpenUrl(ReadmeUrl)));
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("更新本工具(&U)", null, (s, e) => OpenUrl(ReleasesUrl)));
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("版本信息(&V)", null, (s, e) => ShowAbout()));
            helpMenu.DropDownItems.Add(new ToolStripMenuItem("版本检测诊断(&G)", null, (s, e) => ShowVersionDiagnostics()));
            menu.Items.Add(toolsMenu);
            menu.Items.Add(helpMenu);
            MainMenuStrip = menu;   // 挂菜单源与 Alt 快捷键；控件本体作 root 首行（见下）

            var root = new TableLayoutPanel
            {
                // 官方 AutoSize 测量链要求：容器自带 AutoSize+GrowAndShrink（不能被 Dock=Fill 短路）
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                Padding = new Padding(24, 8, 24, 12),   // 左右对称 —— 内容居中不偏轴
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Controls.Add(menu);
            Controls.Add(root);

            int rowIndex = 0;
            void AddRow(Control control)
            {
                root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                root.Controls.Add(control, 0, rowIndex++);
            }

            // ── 标题区（Anchor=None → 在 100% 宽单元格里水平居中）──
            _titleLabel = new Label
            {
                Text = "Alice In Cradle",
                Font = bigFont,
                ForeColor = Color.Black,
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = new Padding(0, 20, 0, 0),
            };
            AddRow(_titleLabel);

            var subtitle = new Label
            {
                Text = "全版本通用补丁",
                ForeColor = Color.DimGray,
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = new Padding(0),
            };
            AddRow(subtitle);

            // ── ① 第一步：选游戏目录 ──
            _chooseButton = new Button
            {
                Text = "① 选择游戏目录（或把游戏 exe 拖进来）",
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = new Padding(0, 12, 0, 6),
            };
            _chooseButton.Click += (s, e) => ChooseGameFolder();
            AddRow(_chooseButton);

            _versionLabel = InfoValue("未知", baseFont);
            _pathLabel = InfoValue("", smallFont);
            _pathLabel.ForeColor = Color.DimGray;
            _stateLabel = InfoValue("未选择游戏目录", baseFont);

            var infoGrid = new TableLayoutPanel
            {
                ColumnCount = 2,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0),
                Anchor = AnchorStyles.None,       // 所有块都在列内居中，同一参考系
            };
            infoGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            infoGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 320));   // 数值列固定宽（检测出的最长路径）
            infoGrid.Controls.Add(InfoKey("游戏版本：", baseFont), 0, 0);
            infoGrid.Controls.Add(_versionLabel, 1, 0);
            infoGrid.Controls.Add(InfoKey("游戏路径：", baseFont), 0, 1);
            infoGrid.Controls.Add(_pathLabel, 1, 1);
            infoGrid.Controls.Add(InfoKey("补丁状态：", baseFont), 0, 2);
            infoGrid.Controls.Add(_stateLabel, 1, 2);
            AddRow(infoGrid);

            // ── ② 第二步：安装 BepInEx 框架（自动下载，缺框架时才需要）──
            _bepInExButton = new Button
            {
                Text = "② 安装 BepInEx 框架（自动下载）",
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = new Padding(0, 10, 0, 2),
                Enabled = false,
            };
            _bepInExButton.Click += (s, e) => InstallBepInExAsync();
            AddRow(_bepInExButton);

            // ── 自动更新开关（默认开启；关闭后只保留 ② 手动安装/更新）──
            _autoUpdateCheck = new CheckBox
            {
                Text = "启动时自动检查并更新 BepInEx（游戏未运行才写入）",
                AutoSize = true,
                Anchor = AnchorStyles.None,
                Margin = new Padding(0, 0, 0, 4),
                Checked = true,
            };
            _autoUpdateCheck.CheckedChanged += (s, e) =>
            {
                AppSettings.AutoUpdateBepInEx = _autoUpdateCheck.Checked;
                AppSettings.Save();
            };
            AddRow(_autoUpdateCheck);

            // ── ③④ 操作按钮：两列固定等宽 + 按钮 Dock.Fill（文字完整、两按钮严格同宽）──
            _installButton = new Button
            {
                Text = "③ 安装去码补丁",
                Dock = DockStyle.Fill,
                Height = 42,
                Margin = new Padding(0, 8, 8, 0),
                Enabled = false,
            };
            _uninstallButton = new Button
            {
                Text = "④ 卸载去码补丁",
                Dock = DockStyle.Fill,
                Height = 42,
                Margin = new Padding(8, 8, 0, 0),
                Enabled = false,
            };
            var buttonGrid = new TableLayoutPanel
            {
                ColumnCount = 2,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0),
                Anchor = AnchorStyles.None,       // 与 infoGrid 同参考系，两块中轴对齐
            };
            buttonGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            buttonGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            buttonGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            buttonGrid.Controls.Add(_installButton, 0, 0);
            buttonGrid.Controls.Add(_uninstallButton, 1, 0);
            AddRow(buttonGrid);

            _statusLabel = new Label
            {
                Text = "",
                Font = smallFont,
                ForeColor = Color.DimGray,
                AutoSize = true,
                Margin = new Padding(0, 10, 0, 0),
            };
            AddRow(_statusLabel);

            // ── ⑤ 注意事项（流末尾）──
            var tip = new Label
            {
                Text = "安装/卸载均需约 5~10 秒，请勿重复操作\n" +
                    "② 自动获取 GitHub 上 BepInEx 的最新正式版（约 0.6 MB），按官方 SHA256/大小校验后解压到游戏目录\n" +
                    "检测到 BepInEx 时自动改用插件方式（免改游戏文件，删除插件即还原）\n" +
                    "无 BepInEx 时安装自动备份原始 DLL（Assembly-CSharp.dll.bak）",
                Font = smallFont,
                ForeColor = Color.Firebrick,
                AutoSize = true,
                Margin = new Padding(0, 6, 0, 0),
            };
            AddRow(tip);
        }

        private static Label InfoKey(string text, Font font)
        {
            return new Label
            {
                Text = text,
                Font = font,
                AutoSize = true,                  // 标签贴内容宽度（"游戏版本："≈5字），绝不留大空白
                Margin = new Padding(0, 7, 0, 2),
            };
        }

        private static Label InfoValue(string text, Font font)
        {
            return new Label
            {
                Text = text,
                Font = font,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Margin = new Padding(4, 7, 0, 2),
            };
        }

        private void InitWiring()
        {
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
            _installButton.Click += (s, e) => InstallPatch();
            _uninstallButton.Click += (s, e) => UninstallPatch();
        }

        // ============================== 逻辑 ================================

        private void LoadOrDetectGame()
        {
            // 1) 记住的上次目录
            AppSettings.Load();
            if (_autoUpdateCheck != null) _autoUpdateCheck.Checked = AppSettings.AutoUpdateBepInEx;
            if (TrySelectGameRoot(AppSettings.GamePath)) return;

            // 2) 工具所在目录即游戏目录
            try
            {
                string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (TrySelectGameRoot(exeDir)) return;
            }
            catch { }
        }

        private bool TrySelectGameRoot(string dir)
        {
            if (!GameFiles.IsGameRoot(dir)) return false;
            SelectGameRoot(Path.GetFullPath(dir));
            return true;
        }

        private void SelectGameRoot(string dir)
        {
            _gameRoot = dir;
            AppSettings.GamePath = dir;
            AppSettings.Save();

            _pathLabel.Text = dir;
            _versionLabel.Text = string.IsNullOrEmpty(GameVersion.FromFolder(dir))
                ? "未知"
                : GameVersion.FromFolder(dir);
            _installButton.Enabled = true;
            _uninstallButton.Enabled = true;
            _bepInExButton.Enabled = true;
            _statusLabel.Text = "";

            // 换了游戏目录：重置「本次会话已检查过」与已知最新版，允许对新目录重新检查
            _autoUpdateAttempted = false;
            _latestBepInExVersion = "";

            if (GameFiles.IsFileInUse(GameFiles.AssemblyPath(_gameRoot)))
                MessageBox.Show("游戏文件被占用，请先关闭游戏。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            RefreshState();

            // 用户切换到新目录时也自动检查一次；构造阶段（句柄未建）交给 Shown 处理，避免重复
            if (IsHandleCreated) MaybeAutoUpdateBepInExAsync();
        }

        private void ChooseGameFolder()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "请选择游戏主程序",
                Filter = "可执行文件 (*.exe)|*.exe",
                FileName = "AliceInCradle.exe",
                CheckFileExists = true,
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string root;
                try { root = Path.GetDirectoryName(dialog.FileName); }
                catch { return; }
                if (!GameFiles.IsGameRoot(root))
                {
                    MessageBox.Show("未找到游戏文件，请确认选择的是游戏主程序。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                SelectGameRoot(root);
            }
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            string first = files[0];
            try
            {
                string root = Directory.Exists(first)
                    ? first
                    : Path.GetDirectoryName(first);
                if (!GameFiles.IsGameRoot(root))
                {
                    MessageBox.Show("未找到游戏文件，请拖入游戏主程序或游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                SelectGameRoot(Path.GetFullPath(root));
            }
            catch { }
        }

        // ----------------------------- 安装/卸载 -----------------------------

        // ----------------------------- BepInEx 框架安装 -----------------------------

        /// <summary>
        /// ② 手动安装/更新 BepInEx：先查 GitHub 最新正式版（版本/资源/大小/哈希都由 API 给），
        /// 按「已装 vs 最新」给出不同确认文案，再下载 → 校验 → 解压落位。
        /// 网络失败时给两条退路：本地缓存自动复用、手动选择已下载 zip。
        /// </summary>
        private async void InstallBepInExAsync()
        {
            if (!GameFiles.IsGameRoot(_gameRoot))
            {
                MessageBox.Show(this, "请先选择游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_autoUpdateRunning)
                return;   // 自动更新正在写盘，避免并发覆盖

            SetButtonsEnabled(false);
            Cursor = Cursors.WaitCursor;
            _statusLabel.Text = "正在查询 BepInEx 最新版本 …";

            BepInExRelease.ReleaseInfo info;
            try
            {
                info = await Task.Run(() => BepInExRelease.QueryLatest(false, CurrentProgress(), _lifetimeCts.Token));
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                SetButtonsEnabled(true);
                _statusLabel.Text = "BepInEx 版本查询失败";
                ShowBepInExQueryError(ex);
                return;
            }
            finally
            {
                Cursor = Cursors.Default;
                SetButtonsEnabled(true);
            }

            if (IsDisposed) return;

            _latestBepInExVersion = info.Version;
            UpdateBepInExButtonText();

            string installed = BepInExInstaller.GetInstalledVersion(_gameRoot);
            bool present = BepInExDeployer.IsFrameworkPresent(_gameRoot);

            string title;
            string message;
            if (!present && installed.Length == 0)
            {
                title = "安装 BepInEx";
                message = "将安装 GitHub 上的 BepInEx 最新正式版：\n  " + info.Describe() +
                          "\n\n到游戏目录：\n" + _gameRoot +
                          "\n\n只会写入 winhttp.dll、doorstop_config.ini 与 BepInEx\\ 目录，" +
                          "不改动游戏本体文件。\n继续？";
            }
            else if (installed.Length == 0)
            {
                title = "重装 BepInEx";
                message = "检测到 BepInEx 目录但读不出版本（可能是第三方构建）。\n" +
                          "是否用最新正式版 " + info.Version + " 覆盖核心文件？\n" +
                          "（BepInEx\\config 与 BepInEx\\plugins\\ 不会被删除）";
            }
            else if (BepInExRelease.CompareVersions(info.Version, installed) > 0)
            {
                title = "更新 BepInEx";
                message = "已安装：BepInEx " + installed +
                          "\n最新正式版：" + info.Version +
                          "\n\n是否现在更新？（BepInEx\\config 与 BepInEx\\plugins\\ 保留）" +
                          "\n只会写入 winhttp.dll、doorstop_config.ini 与 BepInEx\\ 目录。";
            }
            else
            {
                title = "重装 BepInEx";
                message = "已是最新版本：BepInEx " + installed +
                          "\n\n是否仍要重新下载覆盖安装（修复核心文件用，不会改动 BepInEx\\config）？";
            }

            message += DigestNote(info);   // 缺 digest 时在确认框里明说，避免用户以为仍按官方 SHA256 校验

            if (MessageBox.Show(this, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            await RunBepInExWorkAsync(
                () => BepInExInstaller.Install(_gameRoot, info, CurrentProgress(), _lifetimeCts.Token),
                auto: false, allowLocalFallback: true);
        }

        /// <summary>从本地 zip 安装（离线 / 下载失败时的退路；版本从包内读，不预设）。</summary>
        private async void InstallBepInExFromZipAsync()
        {
            if (!GameFiles.IsGameRoot(_gameRoot))
            {
                MessageBox.Show(this, "请先选择游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_autoUpdateRunning) return;

            using (var dialog = new OpenFileDialog
            {
                Title = "选择 BepInEx 发布包（BepInEx_*.zip）",
                Filter = "BepInEx 压缩包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
                CheckFileExists = true,
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string zip = dialog.FileName;
                await RunBepInExWorkAsync(
                    () => BepInExInstaller.InstallFromLocalZip(_gameRoot, zip, CurrentProgress(), _lifetimeCts.Token),
                    auto: false, allowLocalFallback: false);
            }
        }

        /// <summary>完全离线：用之前下载并校验过的缓存包安装（版本取自缓存记录）。</summary>
        private async void InstallBepInExFromCacheAsync()
        {
            if (!GameFiles.IsGameRoot(_gameRoot))
            {
                MessageBox.Show(this, "请先选择游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_autoUpdateRunning) return;

            if (!BepInExInstaller.HasCachedPackage())
            {
                MessageBox.Show(this,
                    "本地还没有可用的 BepInEx 安装包缓存。\n请联网安装一次，或改用菜单「从本地 zip 安装 BepInEx…」。",
                    "没有缓存", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            await RunBepInExWorkAsync(
                () => BepInExInstaller.InstallFromCachedZip(_gameRoot, CurrentProgress(), _lifetimeCts.Token),
                auto: false, allowLocalFallback: false);
        }

        /// <summary>菜单「检查 BepInEx 更新」：只查询并报告，不写盘。</summary>
        private async void CheckBepInExUpdateAsync()
        {
            if (!GameFiles.IsGameRoot(_gameRoot))
            {
                MessageBox.Show(this, "请先选择游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _statusLabel.Text = "正在检查 BepInEx 更新 …";
            BepInExRelease.ReleaseInfo info;
            try
            {
                info = await Task.Run(() => BepInExRelease.QueryLatest(false, CurrentProgress(), _lifetimeCts.Token));
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                _statusLabel.Text = "BepInEx 更新检查失败";
                ShowBepInExQueryError(ex);
                return;
            }
            if (IsDisposed) return;

            AppSettings.LastBepInExCheckUtcTicks = DateTime.UtcNow.Ticks;
            AppSettings.Save();
            _latestBepInExVersion = info.Version;
            UpdateBepInExButtonText();

            string installed = BepInExInstaller.GetInstalledVersion(_gameRoot);
            bool present = BepInExDeployer.IsFrameworkPresent(_gameRoot);

            string report;
            if (!present && installed.Length == 0)
            {
                report = "当前未安装 BepInEx。\n\n最新正式版：" + info.Describe() + "\n点主界面 ② 按钮即可安装。";
                _statusLabel.Text = "未安装 BepInEx（最新版 " + info.Version + "）";
            }
            else if (installed.Length == 0)
            {
                report = "检测到 BepInEx 目录，但读不出版本（可能是第三方构建）。\n\n最新正式版：" + info.Version +
                         "\n如需统一版本，点主界面 ② 覆盖安装（config/plugins 保留）。";
                _statusLabel.Text = "BepInEx 版本未知（最新版 " + info.Version + "）";
            }
            else if (BepInExRelease.CompareVersions(info.Version, installed) > 0)
            {
                report = "已安装：BepInEx " + installed +
                         "\n最新正式版：" + info.Version +
                         "\n\n点主界面 ② 即可更新（只替换核心文件，config/plugins 保留）。";
                _statusLabel.Text = "BepInEx 有新版本：" + installed + " → " + info.Version + "（点 ② 更新）";
            }
            else
            {
                report = "已安装：BepInEx " + installed + "（已是最新）" +
                         "\n最新正式版：" + info.Version + "。";
                _statusLabel.Text = "BepInEx " + installed + " 已是最新";
            }

            if (string.IsNullOrEmpty(info.AssetSha256))
            {
                // 兜底通道（解析 releases/latest 的 302）拿不到官方 digest，降级必须可见而不是静默
                report += "\n\n注意：本次未取到 GitHub 官方 SHA256，将改用大小 + 包内版本绑定 + 本地旁注校验。";
                _statusLabel.Text += "（未取到官方 SHA256）";
            }

            MessageBox.Show(this, report, "BepInEx 更新检查", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>按「已装/最新」刷新 ② 按钮文案（不联网，只读本地 + 已查到的版本）。</summary>
        private void UpdateBepInExButtonText()
        {
            if (_bepInExButton == null || IsDisposed) return;

            bool present = BepInExDeployer.IsFrameworkPresent(_gameRoot);
            string installed = present ? BepInExInstaller.GetInstalledVersion(_gameRoot) : "";

            if (!present)
            {
                _bepInExButton.Text = "② 安装 BepInEx 框架（自动下载最新版）";
            }
            else if (installed.Length == 0)
            {
                _bepInExButton.Text = "② BepInEx 版本未知（点击重装/修复）";
            }
            else if (_latestBepInExVersion.Length > 0 &&
                     BepInExRelease.CompareVersions(_latestBepInExVersion, installed) > 0)
            {
                _bepInExButton.Text = "② BepInEx " + installed + " → " + _latestBepInExVersion + "（点击更新）";
            }
            else if (_latestBepInExVersion.Length > 0)
            {
                _bepInExButton.Text = "② BepInEx " + installed + "（已是最新）";
            }
            else
            {
                _bepInExButton.Text = "② BepInEx " + installed + "（点击检查更新）";
            }
        }

        /// <summary>版本查询失败的统一提示（区分限流/网络/其它）。</summary>
        private void ShowBepInExQueryError(Exception ex)
        {
            var query = ex as BepInExRelease.ReleaseQueryException;
            bool rateLimited = query != null && query.RateLimited;

            string head = rateLimited
                ? "GitHub 接口已被限流（未认证每小时 60 次）。\n可稍后重试，或设置环境变量 GITHUB_TOKEN 后重启本工具。"
                : "无法获取 BepInEx 最新版本信息（网络或代理问题）。";

            DialogResult answer = MessageBox.Show(this,
                head + "\n\n" + FirstLine(ex.Message) +
                "\n\n是否改用本地 zip 安装（先手动下载好 BepInEx 发布包）？",
                "BepInEx 版本查询失败", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (answer == DialogResult.Yes) InstallBepInExFromZipAsync();
        }

        /// <summary>
        /// 启动后自动检查：已装 BepInEx 时查最新正式版，有新版且游戏未运行就静默更新。
        /// 自动路径绝不弹模态框 —— 失败只写状态栏，按钮仍在可手动重试。
        /// </summary>
        private async void MaybeAutoUpdateBepInExAsync()
        {
            if (_autoUpdateAttempted) return;
            _autoUpdateAttempted = true;

            if (!AppSettings.AutoUpdateBepInEx) { UpdateBepInExButtonText(); return; }
            if (_autoUpdateRunning || !GameFiles.IsGameRoot(_gameRoot)) return;
            if (!BepInExDeployer.IsFrameworkPresent(_gameRoot)) { UpdateBepInExButtonText(); return; }

            string installed = BepInExInstaller.GetInstalledVersion(_gameRoot);
            if (installed.Length == 0) { UpdateBepInExButtonText(); return; }   // 版本未知 → 不自动覆盖

            // async void 抛出的异常会直接终结进程：检查还没回来时用户关掉窗口，控件已释放，
            // 后续写状态栏/按钮就会抛 ObjectDisposedException —— 这里统一兜住，静默收场。
            try
            {
                TrySetStatus("正在检查 BepInEx 更新（当前 " + installed + "）…");

                BepInExRelease.ReleaseInfo info;
                try
                {
                    info = await Task.Run(() => BepInExRelease.QueryLatest(true, null, _lifetimeCts.Token));
                }
                catch (Exception ex)
                {
                    TrySetStatus("BepInEx 更新检查失败：" + FirstLine(ex.Message) + "（可点 ② 手动重试）");
                    UpdateBepInExButtonText();
                    return;
                }
                if (IsDisposed) return;

                AppSettings.LastBepInExCheckUtcTicks = DateTime.UtcNow.Ticks;
                AppSettings.Save();
                _latestBepInExVersion = info.Version;
                UpdateBepInExButtonText();

                if (BepInExRelease.CompareVersions(info.Version, installed) <= 0)
                {
                    TrySetStatus("BepInEx " + installed + " 已是最新");
                    return;
                }

                if (BepInExInstaller.IsGameRunning(_gameRoot))
                {
                    TrySetStatus("发现 BepInEx 新版本 " + info.Version + "（当前 " + installed + "），请关闭游戏后点 ② 更新");
                    return;
                }

                await RunBepInExWorkAsync(
                    () => BepInExInstaller.Install(_gameRoot, info, CurrentProgress(), _lifetimeCts.Token),
                    auto: true, allowLocalFallback: false);
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (OperationCanceledException) { }
        }

        /// <summary>写状态栏的安全版本：窗体已销毁/正在销毁/句柄未建时静默跳过。</summary>
        private void TrySetStatus(string text)
        {
            if (IsDisposed || Disposing || !IsHandleCreated || _statusLabel == null) return;
            try { _statusLabel.Text = text; }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private IProgress<string> CurrentProgress()
        {
            return new Progress<string>(msg => _statusLabel.Text = msg);
        }

        /// <summary>
        /// 统一安装执行/提示流程（UI 副作用全部在 await 之后的主线程）。
        /// auto=true 时为自动更新：不弹任何模态框，失败只写状态栏。
        /// </summary>
        private async Task RunBepInExWorkAsync(Func<BepInExInstaller.InstallResult> work, bool auto, bool allowLocalFallback)
        {
            _autoUpdateRunning = true;
            SetButtonsEnabled(false);
            Cursor = Cursors.WaitCursor;
            if (!auto) _statusLabel.Text = "正在安装 BepInEx …";

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                BepInExInstaller.InstallResult result = await Task.Run(work);
                stopwatch.Stop();

                _latestBepInExVersion = result.Version;
                string headline = result.Updated
                    ? "BepInEx 已从 " + result.PreviousVersion + " 更新到 " + result.Version
                    : "BepInEx " + result.Version + " 安装完成";
                _statusLabel.Text = headline + "（" + result.Source + "，" + result.FileCount +
                    " 个文件，" + stopwatch.Elapsed.TotalSeconds.ToString("0.0") + " 秒）";

                if (auto)
                {
                    // 自动路径：静默完成，只更新界面
                    UpdateBepInExButtonText();
                    return;
                }

                DialogResult answer = MessageBox.Show(this,
                    headline + "。\n\n来源：" + result.Source +
                    "\n\nBepInEx 首次启动会自动生成 BepInEx\\config 与 plugins 目录。\n" +
                    "是否现在启动一次游戏完成初始化？（启动后请关闭游戏，再回来点 ③ 释放去码插件）",
                    "安装完成", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (answer == DialogResult.Yes)
                {
                    LaunchGameOnce();
                }
                else if (MessageBox.Show(this,
                             "是否现在就把去码插件释放到 BepInEx\\plugins\\？",
                             "下一步", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    InstallPatch();
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                _statusLabel.Text = "BepInEx 安装失败（无写入权限）";
                if (auto)
                {
                    _statusLabel.Text = "BepInEx 自动更新失败：无写入权限（可点 ② 手动处理）";
                    return;
                }
                if (MessageBox.Show(this,
                        "写入游戏目录被拒绝（通常游戏在 Program Files 等受保护目录）。\n是否以管理员身份重新运行本工具？",
                        "需要管理员权限", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    if (Elevation.RestartAsAdmin()) Close();
                }
                MessageBox.Show(this, ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (OperationCanceledException)
            {
                _statusLabel.Text = "BepInEx 操作已取消";
            }
            catch (Exception ex)
            {
                _statusLabel.Text = (auto ? "BepInEx 自动更新失败：" : "BepInEx 安装失败：") + FirstLine(ex.Message);

                if (auto) return;   // 自动路径不弹窗

                bool offerLocal = allowLocalFallback &&
                    MessageBox.Show(this,
                        "自动下载/安装失败：\n" + ex.Message + "\n\n是否改用本地 zip 安装（先手动下载好 BepInEx 发布包）？",
                        "下载失败", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
                if (offerLocal) InstallBepInExFromZipAsync();
                else if (!allowLocalFallback) MessageBox.Show(this, ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _autoUpdateRunning = false;
                Cursor = Cursors.Default;
                SetButtonsEnabled(true);
                if (!IsDisposed) RefreshState();
            }
        }

        /// <summary>取异常首行，用于状态栏一行显示。</summary>
        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int cut = text.IndexOfAny(new[] { '\r', '\n' });
            return cut < 0 ? text : text.Substring(0, cut);
        }

        /// <summary>元数据缺官方 digest 时的提示尾注（正常为空串）。</summary>
        private static string DigestNote(BepInExRelease.ReleaseInfo info)
        {
            if (info != null && !string.IsNullOrEmpty(info.AssetSha256)) return "";
            return "\n\n注意：本次未取到 GitHub 官方 SHA256，安装时会改用大小 + 包内版本绑定 + 本地旁注校验。";
        }

        /// <summary>启动一次游戏（让 BepInEx 生成 config/plugins 目录）。</summary>
        private void LaunchGameOnce()
        {
            try
            {
                string exe = Path.Combine(_gameRoot, "AliceInCradle.exe");
                if (!File.Exists(exe))
                {
                    MessageBox.Show(this, "未找到游戏主程序 AliceInCradle.exe，请手动启动一次游戏。",
                        "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = _gameRoot,
                    UseShellExecute = true,
                });
                _statusLabel.Text = "已启动游戏：首次运行会生成 BepInEx\\config，生成后请关闭游戏";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "启动游戏失败：" + ex.Message + "\n请手动启动一次游戏完成初始化。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>补丁执行结果（工作函数纯返回值，UI 层据此弹窗/更新状态栏）。</summary>
        private enum PatchOutcome
        {
            Succeeded,           // dnlib 修改 + 自校验通过 + 已原子替换
            RestoredFromBackup,  // 从 .bak 直接还原
            AlreadyApplied,      // 已是目标状态
            NotFound,            // 未找到补丁位置
            VerifyOrIoFailed,    // 内部校验/IO 失败
            BlockedInUse,        // 游戏文件被占用
            NoGameRoot,          // 未选择游戏目录
            PluginDeployed,      // 已释放/更新 BepInEx 插件（免改游戏文件）
            PluginFresh,         // 插件已是当前版本（无需重复写入）
            PluginRemoved,       // 已移除 BepInEx 插件
        }

        /// <summary>
        /// 补丁工作结果：Outcome 决定弹窗/状态行；StaticRestored 说明本次操作
        /// 是否顺带还原了残留的静态补丁（BepInEx 插件方式的附加动作）。
        /// </summary>
        private sealed class PatchResult
        {
            public PatchOutcome Outcome;
            public bool StaticRestored;
            /// <summary>校验清单（清单未找到/无条目/更新失败）的可见提示；空串表示无需提示。</summary>
            public string ManifestNote = "";
        }

        private void InstallPatch()
        {
            RunPatchingAsync(install: true, verb: "安装");
        }

        private void UninstallPatch()
        {
            RunPatchingAsync(install: false, verb: "卸载");
        }

        /// <summary>
        /// 补丁执行（async）：dnlib 加载/改 IL/写盘的 5~10 秒放在线程池上执行，
        /// UI 线程保持响应（窗口可拖动/重绘；上游"窗口卡顿属正常现象"的根源
        /// 就是这段同步跑在 UI 线程上）。UI 副作用（弹窗/状态栏）全部留在
        /// await 之后的主线程，工作函数 PerformPatchWork 纯计算/IO 无弹窗。
        /// </summary>
        private async void RunPatchingAsync(bool install, string verb)
        {
            SetButtonsEnabled(false);
            _statusLabel.Text = "正在" + verb + "…";
            Cursor = Cursors.WaitCursor;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                PatchResult result = await Task.Run(() => PerformPatchWork(install));
                stopwatch.Stop();
                string elapsed = verb + "完成，耗时 " + stopwatch.Elapsed.TotalSeconds.ToString("0.0") + " 秒";
                string staticNote = result.StaticRestored
                    ? "\n此前安装的静态补丁已一并还原。"
                    : "";
                string manifestNote = result.ManifestNote ?? "";

                switch (result.Outcome)
                {
                    case PatchOutcome.PluginDeployed:
                        MessageBox.Show(this,
                            "检测到 BepInEx，已释放去码插件到 BepInEx\\plugins\\。" +                            "重启游戏后由 BepInEx 自动注入生效（游戏内左上角会短暂显示注入状态）。\n" +                            "\n免改游戏文件：游戏更新无需重打，卸载时删除插件即完全还原。" + staticNote
                            + (manifestNote.Length > 0 ? "\n" + manifestNote : ""),
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        _statusLabel.Text = elapsed + (manifestNote.Length > 0 ? " " + manifestNote : "");
                        break;

                    case PatchOutcome.PluginFresh:
                        MessageBox.Show(this, "去码插件已是当前版本，无需重新释放。",
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        _statusLabel.Text = verb + "中止（已是目标状态）";
                        break;

                    case PatchOutcome.PluginRemoved:
                        MessageBox.Show(this, "已移除 BepInEx 去码插件，游戏完全还原原状。" + staticNote
                            + (manifestNote.Length > 0 ? "\n" + manifestNote : ""),
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        _statusLabel.Text = elapsed + (manifestNote.Length > 0 ? " " + manifestNote : "");
                        break;

                    case PatchOutcome.Succeeded:
                        MessageBox.Show(this,
                            (install ? "安装补丁成功！" : "卸载补丁成功！")
                            + (result.StaticRestored ? "\n此前残留的静态补丁状态已一并处理。" : "")
                            + (manifestNote.Length > 0 ? "\n" + manifestNote : ""),
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        _statusLabel.Text = elapsed + (manifestNote.Length > 0 ? " " + manifestNote : "");
                        break;

                    case PatchOutcome.AlreadyApplied:
                        MessageBox.Show(this, install ? "补丁已安装，请勿重复安装！" : "未找到已安装的补丁！",
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _statusLabel.Text = verb + "中止（已是目标状态）";
                        break;

                    case PatchOutcome.NotFound:
                        MessageBox.Show(this, "游戏文件异常！找不到补丁安装位置。\n" +
                            "这可能不是对应的游戏本体，或版本结构已变化。",
                            "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        _statusLabel.Text = verb + "失败（未找到补丁位置）";
                        break;

                    case PatchOutcome.VerifyOrIoFailed:
                        MessageBox.Show(this, "补丁生成失败\n错误信息：内部校验未通过，请重新安装。",
                            "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        _statusLabel.Text = verb + "失败（校验未通过）";
                        break;

                    case PatchOutcome.BlockedInUse:
                        MessageBox.Show(this, "游戏文件被占用，请先关闭游戏。",
                            "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _statusLabel.Text = verb + "中止（游戏文件被占用）";
                        break;

                    case PatchOutcome.NoGameRoot:
                        MessageBox.Show(this, "请先选择游戏目录。",
                            "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        _statusLabel.Text = "";
                        break;
                }
            }
            catch (UnauthorizedAccessException)
            {
                if (MessageBox.Show(
                        "写入游戏目录被拒绝（通常游戏在 Program Files 等受保护目录）。\n" +
                        "是否以管理员身份重新运行本工具？",
                        "需要管理员权限", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    if (Elevation.RestartAsAdmin()) Close();
                }
                _statusLabel.Text = verb + "失败（无写入权限）";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, verb + "补丁失败\n错误信息：" + ex.Message,
                    "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _statusLabel.Text = verb + "失败";
            }
            finally
            {
                Cursor = Cursors.Default;
                SetButtonsEnabled(true);   // 先全部恢复，随后 RefreshState 按实际状态校正
                RefreshState();
            }
        }

        /// <summary>
        /// 补丁工作（纯 IO/dnlib，无 UI 副作用；在线程池上执行）。
        /// 方式选择：检测到 BepInEx 框架（BepInEx/core/BepInEx.dll）时自动切换
        /// 为插件方式 —— 释放内嵌插件到 BepInEx/plugins/，不改动游戏文件；
        /// 此前若装过静态补丁则顺带还原。未检测到时走 dnlib 静态补丁流程。
        /// 附加职责：维持 _sha.txt（游戏防篡改校验清单）与 DLL 实际状态一致。
        /// </summary>
        private PatchResult PerformPatchWork(bool install)
        {
            if (!GameFiles.IsGameRoot(_gameRoot))
                return new PatchResult { Outcome = PatchOutcome.NoGameRoot };

            string dll = GameFiles.AssemblyPath(_gameRoot);
            string backup = GameFiles.BackupPath(_gameRoot);
            string temp = dll + ".tmp_aic";
            string sha = GameFiles.ShaManifestPath(_gameRoot);
            TryDeleteFile(temp);

            if (GameFiles.IsFileInUse(dll))
                return new PatchResult { Outcome = PatchOutcome.BlockedInUse };

            bool hasBepInEx = BepInExDeployer.IsFrameworkPresent(_gameRoot);

            if (install)
            {
                // ---- 安装 · BepInEx 存在 → 插件方式（内容一致则幂等跳过）----
                if (hasBepInEx)
                {
                    bool wrote = BepInExDeployer.ExtractPlugin(_gameRoot);
                    // 顺带还原残留静态补丁：MosaicOn=原版无需处理；
                    // NotFound/Error 也尝试还原（.bak 路径可救异常状态的 dll）
                    bool staticRestored = false;
                    string manifestNote = "";
                    if (MosaicPatcher.Inspect(dll) != MosaicPatcher.InspectState.MosaicOn)
                        staticRestored = TryRestoreStaticPatch(dll, backup, sha, temp, out manifestNote);
                    return new PatchResult
                    {
                        Outcome = wrote ? PatchOutcome.PluginDeployed : PatchOutcome.PluginFresh,
                        StaticRestored = staticRestored,
                        ManifestNote = manifestNote,
                    };
                }

                // ---- 安装 · 静态方式：dnlib 进程内改 IL，输出到同目录临时文件 ----
                var status = MosaicPatcher.Apply(dll, false, temp);   // false=马赛克禁用（去码）
                switch (status)
                {
                    case MosaicPatcher.PatchStatus.NotFound:
                        TryDeleteFile(temp);
                        return new PatchResult { Outcome = PatchOutcome.NotFound };
                    case MosaicPatcher.PatchStatus.AlreadyApplied:
                        TryDeleteFile(temp);
                        return new PatchResult { Outcome = PatchOutcome.AlreadyApplied };
                    case MosaicPatcher.PatchStatus.IoError:
                    case MosaicPatcher.PatchStatus.VerifyFailed:
                        TryDeleteFile(temp);
                        return new PatchResult { Outcome = PatchOutcome.VerifyOrIoFailed };
                }

                // Success：先备份原始 DLL（幂等，只备份一次），再原子替换。
                // 只在「确实是原版状态」时备份，避免把已打补丁的文件误存为 .bak。
                if (!File.Exists(backup)
                    && MosaicPatcher.Inspect(dll) == MosaicPatcher.InspectState.MosaicOn)
                {
                    File.Copy(dll, backup, false);
                }

                ReplaceAtomically(temp, dll);

                // ---- 维持校验清单一致性：登记打完补丁后的新 SHA256（非致命，失败不影响补丁；
                //      清单只改已有条目，不追加未知条目）----
                string note = "";
                string newSha = ShaManifest.ComputeFileSha256(dll);
                if (newSha != null)
                    note = DescribeManifestOutcome(ShaManifest.UpdateEntry(sha, ShaManifest.ManagedEntry, newSha));

                return new PatchResult { Outcome = PatchOutcome.Succeeded, ManifestNote = note };
            }
            else
            {
                // ---- 卸载：插件移除与静态还原两个维度各自判净，互不排斥 ----
                bool removedPlugin = hasBepInEx && BepInExDeployer.RemovePlugin(_gameRoot);

                // 静态：MosaicOn=已是原版无需处理；NotFound/Error 同样尝试还原（.bak 可救砖）
                bool staticNeedsRestore = MosaicPatcher.Inspect(dll) != MosaicPatcher.InspectState.MosaicOn;
                string restoreNote = "";
                bool staticRestored = false;
                if (staticNeedsRestore)
                    staticRestored = TryRestoreStaticPatch(dll, backup, sha, temp, out restoreNote);

                if (removedPlugin)
                    return new PatchResult { Outcome = PatchOutcome.PluginRemoved, StaticRestored = staticRestored, ManifestNote = restoreNote };
                if (staticRestored)
                    return new PatchResult { Outcome = PatchOutcome.Succeeded, ManifestNote = restoreNote };
                return new PatchResult { Outcome = PatchOutcome.AlreadyApplied };
            }
        }

        /// <summary>
        /// 还原静态补丁到原始 DLL（供插件安装顺带清理 / 卸载路径复用）。
        /// 优先进 .bak 直接还原（对未知/损坏状态的 dll 也能救砖）；
        /// 无 .bak 时用 dnlib 把补丁点翻回马赛克开启。返回是否做了实质还原。
        /// </summary>
        private static bool TryRestoreStaticPatch(string dll, string backup, string sha, string temp, out string manifestNote)
        {
            manifestNote = "";
            if (File.Exists(backup))
            {
                File.Copy(backup, temp, true);
                ReplaceAtomically(temp, dll);          // temp 被消费
                TryDeleteFile(backup);
                if (!ShaManifest.TryRestoreOriginal(sha))
                {
                    // .orig 缺失或已过期（游戏更新过清单）：退回"只把目标条目哈希改回原值"，
                    // 保住其它条目的当前版本记录，避免整份清单错位。
                    string restoredSha = ShaManifest.ComputeFileSha256(dll);
                    if (restoredSha != null)
                        manifestNote = DescribeManifestOutcome(
                            ShaManifest.UpdateEntry(sha, ShaManifest.ManagedEntry, restoredSha));
                }
                return true;
            }

            var status = MosaicPatcher.Apply(dll, true, temp);   // true=马赛克恢复
            switch (status)
            {
                case MosaicPatcher.PatchStatus.Success:
                    ReplaceAtomically(temp, dll);
                    string newSha = ShaManifest.ComputeFileSha256(dll);
                    if (newSha != null)
                        manifestNote = DescribeManifestOutcome(
                            ShaManifest.UpdateEntry(sha, ShaManifest.ManagedEntry, newSha));
                    return true;
                default:
                    TryDeleteFile(temp);
                    return false;
            }
        }

        /// <summary>关键优化 #5：用 File.Replace 做同卷近原子替换，中途断电也不会损坏游戏文件。</summary>
        private static void ReplaceAtomically(string tempFile, string targetFile)
        {
            if (File.Exists(targetFile))
                File.Replace(tempFile, targetFile, null, true);
            else
                File.Move(tempFile, targetFile);
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>
        /// 把清单更新结果翻译成状态栏/弹窗可见的提示。
        /// 成功（Updated/Unchanged）返回空串保持静默；其余给出原因，避免"静默跳过清单更新"变成暗坑。
        /// </summary>
        private static string DescribeManifestOutcome(ShaManifest.UpdateOutcome outcome)
        {
            switch (outcome)
            {
                case ShaManifest.UpdateOutcome.ManifestMissing:
                    return "（未找到 _sha.txt/hash.txt，跳过清单更新）";
                case ShaManifest.UpdateOutcome.EntryMissing:
                    return "（清单中无 Assembly-CSharp 条目，未写入）";
                case ShaManifest.UpdateOutcome.IoError:
                    return "（清单更新失败，游戏可能提示完整性校验失败）";
                default:
                    return "";
            }
        }

        private void SetButtonsEnabled(bool enabled)
        {
            _installButton.Enabled = enabled;
            _uninstallButton.Enabled = enabled;
            _bepInExButton.Enabled = enabled;   // 安装/卸载期间禁止并发触发下载
            _chooseButton.Enabled = enabled;   // 避免执行中切换游戏目录
        }

        /// <summary>
        /// 按补丁实际状态启用/禁用对应按钮。
        /// 静态方式：已补丁→只能卸载，原版→只能安装，未知→两个都允许尝试。
        /// BepInEx 方式：安装=释放/更新插件（幂等，可重复）、卸载=移除插件+还原静态；
        /// 两个维度互不排斥 → 两按钮一律可用，安装按钮换文案以提示方式差异。
        /// </summary>
        private void ApplyButtonStates(MosaicPatcher.InspectState state, bool hasBepInEx)
        {
            // ② 的文案随「已装版本 vs 已查到的最新版」切换（本方法不联网）
            UpdateBepInExButtonText();
            _bepInExButton.Enabled = true;

            if (hasBepInEx)
            {
                _installButton.Text = "③ 释放去码插件";
                _installButton.Enabled = true;
                _uninstallButton.Enabled = true;
                return;
            }
            _installButton.Text = "③ 安装去码补丁";
            switch (state)
            {
                case MosaicPatcher.InspectState.MosaicOff:    // 已补丁
                    _installButton.Enabled = false;
                    _uninstallButton.Enabled = true;
                    break;
                case MosaicPatcher.InspectState.MosaicOn:     // 原版
                    _installButton.Enabled = true;
                    _uninstallButton.Enabled = false;
                    break;
                default:                                      // 未知 → 不预判
                    _installButton.Enabled = true;
                    _uninstallButton.Enabled = true;
                    break;
            }
        }

        // ----------------------------- 状态/杂项 -----------------------------

        /// <summary>刷新补丁状态与按钮可用性（dnlib 检测在线程池上，await 后回 UI 线程）。</summary>
        private async void RefreshState()
        {
            if (!GameFiles.IsGameRoot(_gameRoot))
            {
                _stateLabel.Text = "未找到游戏";
                _installButton.Text = "③ 安装去码补丁";
                _bepInExButton.Text = "② 安装 BepInEx 框架（自动下载）";
                _bepInExButton.Enabled = false;
                return;
            }
            _stateLabel.Text = "检测中…";
            string dll = GameFiles.AssemblyPath(_gameRoot);

            MosaicPatcher.InspectState state;
            try
            {
                state = await Task.Run(() => MosaicPatcher.Inspect(dll));
            }
            catch
            {
                state = MosaicPatcher.InspectState.Error;
            }

            // BepInEx/插件存在性 = 两个 File.Exists（毫秒级），留 UI 线程即可
            bool hasBepInEx = BepInExDeployer.IsFrameworkPresent(_gameRoot);
            bool hasPlugin = hasBepInEx && BepInExDeployer.IsPluginInstalled(_gameRoot);

            string text;
            if (hasPlugin)
            {
                text = state == MosaicPatcher.InspectState.MosaicOff
                    ? "已安装插件（BepInEx 运行时去码）+ 残留静态补丁"
                    : "已安装插件（BepInEx 运行时去码）";
            }
            else if (hasBepInEx)
            {
                text = state == MosaicPatcher.InspectState.MosaicOff
                    ? "已安装补丁（去码生效）"
                    : "未安装（检测到 BepInEx：安装=释放插件）";
            }
            else switch (state)
            {
                case MosaicPatcher.InspectState.MosaicOff: text = "已安装补丁（去码生效）"; break;
                case MosaicPatcher.InspectState.MosaicOn: text = "未安装（原始状态；可点 ② 自动安装 BepInEx）"; break;
                case MosaicPatcher.InspectState.NotFound: text = "未知（未找到补丁位置）"; break;
                default: text = "未知（读取失败）"; break;
            }
            _stateLabel.Text = text;   // 已装 BepInEx 版本显示在 ② 按钮与状态栏，避免这一行被截断

            ApplyButtonStates(state, hasBepInEx);   // 状态和按钮可用性同步
        }

        private void ShowDebugSettings()
        {
            if (string.IsNullOrEmpty(_gameRoot) || !GameFiles.IsGameRoot(_gameRoot))
            {
                MessageBox.Show("请先选择游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using (var form = new DebugSettingsForm(GameFiles.DebugConfigPath(_gameRoot)))
            {
                form.ShowDialog(this);
            }
        }

        /// <summary>
        /// 完整性清单只读体检：显示实际清单路径、目标条目值、逐条 SHA256 比对结果。
        /// 只读 —— 不打补丁、不写清单，供"游戏报完整性校验失败"的用户自查。
        /// </summary>
        private void ShowShaManifestDiagnostics()
        {
            if (string.IsNullOrEmpty(_gameRoot) || !GameFiles.IsGameRoot(_gameRoot))
            {
                MessageBox.Show("请先选择游戏目录。", "错误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            using (var form = new ShaManifestForm(_gameRoot))
            {
                form.ShowDialog(this);
            }
        }

        private static void OpenUrl(string url)
        {
            try { System.Diagnostics.Process.Start(url); } catch { }
        }

        private void ShowAbout()
        {
            MessageBox.Show(
                "补丁工具版本：" + AppVersion + "（C# WinForms 单文件重写）\n" +
                "本工具仓库：dawn-lc/AliceInCradle_nomosaic_patch（fork 自 LhyCloud）\n" +
                "补丁方式：dnlib 4.5.0 进程内修改 MosaicShower.FnDrawMosaic 返回值\n" +
                "清单维护：打完静态补丁后同步 _sha.txt 已有条目（不新增条目）+ 只读体检\n" +
                "检测到 BepInEx 时改用运行时插件（免改游戏文件）\n" +
                "BepInEx 自动安装：始终取 GitHub 最新正式版，按官方 SHA256/大小校验后解压；启动时可自动检查并更新\n" +
                "兼容游戏版本：静态补丁已实测 0.23/0.24/0.27/0.28/0.29/0.30；其他版本自动定位、未逐一验证\n" +
                "不含虚拟机检测绕过（上游 v1.3.0 的该功能未移植）",
                "版本信息", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>版本检测自诊断：输出 globalgamemanagers 解析各环节状态，用于远程定位。</summary>
        private void ShowVersionDiagnostics()
        {
            string report = string.IsNullOrEmpty(_gameRoot)
                ? "请先选择游戏目录再运行诊断。"
                : GameVersion.Diagnose(_gameRoot);
            MessageBox.Show(this, report, "版本检测诊断 — " + _gameRoot,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
