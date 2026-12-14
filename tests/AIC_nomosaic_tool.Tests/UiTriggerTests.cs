using System.IO;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    /// <summary>
    /// 四个 UI 触发点。窗口离屏运行（-6000,-6000、不进任务栏），不点任何模态框。
    /// 每次运行前都会重写 settings.txt，夹具在集合结束时还原用户真实配置。
    /// </summary>
    [Collection("bepinex-chain")]
    public class UiTriggerTests
    {
        private readonly ChainFixture _chain;

        public UiTriggerTests(ChainFixture chain)
        {
            _chain = chain;
        }

        [RequiresNetwork]
        public void FreshRoot_ShowsInstallAndWritesNothing()
        {
            string root = _chain.NewGameRoot("ui_fresh");
            var snap = UiHost.Run(root, true, null, 6);
            Assert.Contains("安装 BepInEx", snap.ButtonText);
            Assert.True(snap.AutoUpdateChecked);
            Assert.False(Directory.Exists(Path.Combine(root, "BepInEx")), "未装时不应自动联网安装");
        }

        [RequiresNetwork]
        public void InstalledLatest_ReportsUpToDate()
        {
            string root = _chain.NewGameRoot("ui_latest");
            BepInExInstaller.Install(root, _chain.Latest, null, CancellationToken.None);
            var snap = UiHost.Run(root, true, null, 60);
            Assert.Contains("已是最新", snap.StatusText);
            Assert.Contains("已是最新", snap.ButtonText);
        }

        [RequiresNetwork]
        public void AutoUpdateDisabled_DoesNotCheck()
        {
            string root = _chain.NewGameRoot("ui_off");
            BepInExInstaller.Install(root, _chain.Latest, null, CancellationToken.None);
            var snap = UiHost.Run(root, false, null, 6);
            Assert.Equal("", snap.StatusText);
            Assert.Contains("点击检查更新", snap.ButtonText);
            Assert.False(snap.AutoUpdateChecked);
        }

        /// <summary>中途切换目录也要重新检查（v2.8.1 漏过这条：只重置标志、不触发检查）。</summary>
        [RequiresNetwork]
        public void SwitchingRoot_TriggersFreshCheck()
        {
            string installed = _chain.NewGameRoot("ui_switch_to");
            BepInExInstaller.Install(installed, _chain.Latest, null, CancellationToken.None);
            string other = _chain.NewGameRoot("ui_switch_from");
            var snap = UiHost.Run(other, true, installed, 60);
            Assert.Contains("已是最新", snap.StatusText);
        }
    }
}