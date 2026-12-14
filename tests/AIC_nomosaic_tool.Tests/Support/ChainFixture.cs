using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    [CollectionDefinition("bepinex-chain", DisableParallelization = true)]
    public sealed class BepInExChainCollection : ICollectionFixture<ChainFixture>
    {
    }

    /// <summary>
    /// 共享夹具：隔离开发机的真实缓存与设置，并提供「最新版信息」「已缓存的安装包」「临时游戏根」。
    /// 缓存目录用「整体改名 + 结束时还原」而不是删除，测试崩溃也不会丢开发机缓存。
    /// </summary>
    public sealed class ChainFixture : IDisposable
    {
        private readonly List<string> _roots = new List<string>();
        private readonly string _cacheBackup;
        private readonly string _settingsBackup;
        private readonly bool _settingsExisted;
        private BepInExRelease.ReleaseInfo _latest;
        private string _cachedZip;

        public ChainFixture()
        {
            try
            {
                string cache = BepInExInstaller.CacheDir;
                if (Directory.Exists(cache))
                {
                    _cacheBackup = cache + ".xunit-backup-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    Directory.Move(cache, _cacheBackup);
                }
            }
            catch { _cacheBackup = null; }

            try
            {
                _settingsExisted = File.Exists(TestEnv.SettingsPath);
                if (_settingsExisted) _settingsBackup = File.ReadAllText(TestEnv.SettingsPath);
            }
            catch { }
        }

        /// <summary>最新正式版信息（每次运行只查一次）。</summary>
        internal BepInExRelease.ReleaseInfo Latest
        {
            get
            {
                if (_latest == null) _latest = BepInExRelease.QueryLatest(false, null, CancellationToken.None);
                return _latest;
            }
        }

        internal string NewGameRoot(string tag)
        {
            string root = TestEnv.NewGameRoot(tag);
            _roots.Add(root);
            return root;
        }

        /// <summary>造一个装着旧版 BepInEx 的游戏根（需要 AIC_OLD_BEPINEX_CORE）。</summary>
        internal string NewOldVersionRoot()
        {
            string root = NewGameRoot("old");
            string src = TestEnv.OldCoreDir;
            string dst = Path.Combine(root, "BepInEx", "core");
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
            Directory.CreateDirectory(Path.Combine(root, "BepInEx", "config"));
            File.WriteAllText(Path.Combine(root, "BepInEx", "config", "keep.txt"), "KEEP");
            return root;
        }

        /// <summary>确保缓存目录里有一个已校验过的安装包，返回其路径。</summary>
        internal string EnsureCachedZip()
        {
            if (_cachedZip != null && File.Exists(_cachedZip)) return _cachedZip;
            string root = NewGameRoot("seed");
            BepInExInstaller.Install(root, Latest, null, CancellationToken.None);   // 复用已查到的元数据，少一次联网
            string[] zips = Directory.GetFiles(BepInExInstaller.CacheDir, "*.zip");
            if (zips.Length == 0) throw new InvalidOperationException("安装成功但缓存目录里没有 zip");
            _cachedZip = zips[0];
            return _cachedZip;
        }

        public void Dispose()
        {
            foreach (string root in _roots) TestEnv.DeleteTree(root);

            try
            {
                string cache = BepInExInstaller.CacheDir;
                if (Directory.Exists(cache)) Directory.Delete(cache, true);
                if (_cacheBackup != null && Directory.Exists(_cacheBackup)) Directory.Move(_cacheBackup, cache);
            }
            catch { }

            try
            {
                if (_settingsExisted)
                {
                    string dir = Path.GetDirectoryName(TestEnv.SettingsPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(TestEnv.SettingsPath, _settingsBackup);
                }
                else if (File.Exists(TestEnv.SettingsPath))
                {
                    File.Delete(TestEnv.SettingsPath);
                }
            }
            catch { }
        }
    }
}