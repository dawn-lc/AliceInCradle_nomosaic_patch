using System;
using System.IO;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    [Collection("bepinex-chain")]
    public class InstallTests
    {
        private readonly ChainFixture _chain;

        public InstallTests(ChainFixture chain)
        {
            _chain = chain;
        }

        [RequiresNetwork]
        public void FreshInstall_WritesFramework()
        {
            string root = _chain.NewGameRoot("fresh");
            var result = BepInExInstaller.InstallFromWeb(root, null, CancellationToken.None);   // 保留这条：验证「查最新→安装」入口
            Assert.Equal(_chain.Latest.Version, result.Version);
            Assert.False(result.Updated);
            Assert.True(File.Exists(Path.Combine(root, "winhttp.dll")), "缺 winhttp.dll");
            Assert.True(File.Exists(Path.Combine(root, "BepInEx", "core", "BepInEx.dll")), "缺 BepInEx/core/BepInEx.dll");
        }

        [RequiresNetwork]
        public void Installed_ReportsVersion()
        {
            string root = _chain.NewGameRoot("installed");
            BepInExInstaller.Install(root, _chain.Latest, null, CancellationToken.None);
            string installed = BepInExInstaller.GetInstalledVersion(root);
            Assert.Equal(_chain.Latest.Version, installed);
        }

        [RequiresNetwork]
        public void CachedPackage_AvailableAfterInstall()
        {
            _chain.EnsureCachedZip();
            Assert.True(BepInExInstaller.HasCachedPackage());
        }

        [RequiresNetwork]
        public void OfflineInstall_UsesCachedZip()
        {
            _chain.EnsureCachedZip();
            string root = _chain.NewGameRoot("cached");
            var result = BepInExInstaller.InstallFromCachedZip(root, null, CancellationToken.None);
            Assert.Equal(_chain.Latest.Version, result.Version);
            Assert.True(File.Exists(Path.Combine(root, "winhttp.dll")));
        }

        [RequiresNetwork]
        public void LocalZip_ReadsVersionFromPackage()
        {
            string zip = _chain.EnsureCachedZip();
            string root = _chain.NewGameRoot("localzip");
            var result = BepInExInstaller.InstallFromLocalZip(root, zip, null, CancellationToken.None);
            Assert.Equal(_chain.Latest.Version, result.Version);
        }

        /// <summary>旧版升级：PreviousVersion 是旧版、Updated=true、config 保留。</summary>
        [RequiresUpgradePreconditions]
        public void Upgrade_FromOldVersion_KeepsConfig()
        {
            string root = _chain.NewOldVersionRoot();
            string before = BepInExInstaller.GetInstalledVersion(root);
            Assert.False(string.IsNullOrEmpty(before), "读不出旧版版本，AIC_OLD_BEPINEX_CORE 可能不对");
            var result = BepInExInstaller.Install(root, _chain.Latest, null, CancellationToken.None);
            Assert.Equal(_chain.Latest.Version, result.Version);
            Assert.Equal(before, result.PreviousVersion);
            Assert.True(result.Updated);
            Assert.Equal("KEEP", File.ReadAllText(Path.Combine(root, "BepInEx", "config", "keep.txt")));
        }

        /// <summary>版本绑定：包内版本 != 目标版本时拒绝安装（挡住「新元数据 + 旧包」的拼接）。</summary>
        [RequiresNetwork]
        public void VersionBinding_RejectsMismatchedPackage()
        {
            var latest = _chain.Latest;
            _chain.EnsureCachedZip();   // 缓存命中，不必重新下载
            var info = new BepInExRelease.ReleaseInfo
            {
                Version = "0.0.1",
                Tag = latest.Tag,
                AssetName = latest.AssetName,
                AssetUrl = latest.AssetUrl,
                AssetSize = latest.AssetSize,
                AssetSha256 = latest.AssetSha256,
            };
            string root = _chain.NewGameRoot("binding");
            var ex = Assert.Throws<InvalidOperationException>(
                () => { BepInExInstaller.Install(root, info, null, CancellationToken.None); });
            Assert.Contains("版本", ex.Message);
            Assert.Equal("", BepInExInstaller.GetInstalledVersion(root));
        }

        [Fact]
        public void CorruptZip_IsRejected()
        {
            string root = _chain.NewGameRoot("badzip");
            string bad = Path.Combine(Path.GetTempPath(), "aic_bad_" + Guid.NewGuid().ToString("N") + ".zip");
            File.WriteAllText(bad, "not a zip");
            try
            {
                var ex = Assert.Throws<InvalidOperationException>(
                    () => { BepInExInstaller.InstallFromLocalZip(root, bad, null, CancellationToken.None); });
                Assert.Contains("压缩包", ex.Message);
            }
            finally
            {
                try { File.Delete(bad); } catch { }
            }
        }
    }
}