using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    [Collection("bepinex-chain")]
    public class IntegrityTests
    {
        private readonly ChainFixture _chain;

        public IntegrityTests(ChainFixture chain)
        {
            _chain = chain;
        }

        private static string CacheJsonPath
        {
            get { return Path.Combine(BepInExInstaller.CacheDir, "latest-release.json"); }
        }

        private static BepInExRelease.ReleaseInfo WithoutDigest(BepInExRelease.ReleaseInfo src)
        {
            return new BepInExRelease.ReleaseInfo
            {
                Version = src.Version,
                Tag = src.Tag,
                AssetName = src.AssetName,
                AssetUrl = src.AssetUrl,
                AssetSize = src.AssetSize,
                AssetSha256 = null,
            };
        }

        /// <summary>无 digest 时若旁注哈希与下载内容不符，必须拒绝（防止安装包被替换）。</summary>
        [RequiresNetwork]
        public void SidecarGuard_RejectsMismatchedPackage()
        {
            var latest = _chain.Latest;
            string zip = _chain.EnsureCachedZip();
            string sidecar = zip + ".sha256";
            try
            {
                if (File.Exists(zip)) File.Delete(zip);
                File.WriteAllText(sidecar,
                    new string('0', 64) + "\n" + latest.AssetName + "\n" + latest.Version + "\n"
                    + DateTime.UtcNow.Ticks + "\n");

                string root = _chain.NewGameRoot("sidecar");
                var ex = Assert.Throws<InvalidOperationException>(
                    () => { BepInExInstaller.Install(root, WithoutDigest(latest), null, CancellationToken.None); });
                Assert.Contains("安装包哈希", ex.Message);
                Assert.False(File.Exists(zip));
            }
            finally
            {
                try { if (File.Exists(sidecar)) File.Delete(sidecar); } catch { }
                _chain.EnsureCachedZip();   // 恢复缓存，避免污染后续用例
            }
        }

        [RequiresNetwork]
        public void CacheWithoutSidecar_IsNotReusable()
        {
            string zip = _chain.EnsureCachedZip();
            string sidecar = zip + ".sha256";
            string parked = sidecar + ".parked";
            File.Move(sidecar, parked);
            try
            {
                Assert.False(BepInExInstaller.HasCachedPackage());
            }
            finally
            {
                File.Move(parked, sidecar);
            }
        }

        [RequiresNetwork]
        public void CacheWithSidecar_IsReusable()
        {
            _chain.EnsureCachedZip();
            Assert.True(BepInExInstaller.HasCachedPackage());
        }

        /// <summary>旧版本可能把「无 digest 的探测结果」写进缓存，这条记录不得被继续复用。</summary>
        [RequiresNetwork]
        public void DirtyCache_IsDroppedInsteadOfReused()
        {
            WriteDirtyCache(_chain.Latest);
            BepInExRelease._memoryCache = null;   // 隔离出磁盘缓存这条路径

            BepInExRelease.QueryLatest(true, null, CancellationToken.None);

            string after = File.Exists(CacheJsonPath) ? File.ReadAllText(CacheJsonPath) : "";
            Assert.DoesNotContain("\"sha256\":null", after);
        }

        [RequiresDigestChannel]
        public void DirtyCache_IsRefreshedWithDigest()
        {
            WriteDirtyCache(_chain.Latest);
            BepInExRelease._memoryCache = null;

            var info = BepInExRelease.QueryLatest(true, null, CancellationToken.None);
            Assert.False(string.IsNullOrEmpty(info.AssetSha256));
            string json = File.ReadAllText(CacheJsonPath);
            Assert.Contains("\"sha256\":\"" + info.AssetSha256.Substring(0, 8), json);
        }

        /// <summary>兜底通道拿不到 digest：不得落盘，且同进程内第二次查询走内存缓存。</summary>
        [RequiresNetwork]
        public void Fallback_DoesNotPersistDigestlessMetadata()
        {
            if (File.Exists(CacheJsonPath)) File.Delete(CacheJsonPath);
            BepInExRelease._memoryCache = null;

            string tokenBefore = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", "invalid-token-for-tests");
            try
            {
                var first = BepInExRelease.QueryLatest(true, null, CancellationToken.None);
                Assert.False(File.Exists(CacheJsonPath), "无 digest 的结果不应写进磁盘缓存");

                var watch = Stopwatch.StartNew();
                var second = BepInExRelease.QueryLatest(true, null, CancellationToken.None);
                watch.Stop();
                Assert.Equal(first.Version, second.Version);
                Assert.True(watch.ElapsedMilliseconds < 500,
                    "第二次查询应命中进程内缓存，实际耗时 " + watch.ElapsedMilliseconds + "ms");
            }
            finally
            {
                Environment.SetEnvironmentVariable("GITHUB_TOKEN", tokenBefore);
            }
        }

        private static void WriteDirtyCache(BepInExRelease.ReleaseInfo latest)
        {
            string cachePath = Path.Combine(BepInExInstaller.CacheDir, "latest-release.json");
            Directory.CreateDirectory(BepInExInstaller.CacheDir);
            string dirty = "{\"asset\":\"" + latest.AssetName + "\",\"fetchedUtcTicks\":"
                + DateTime.UtcNow.AddHours(-2).Ticks
                + ",\"sha256\":null,\"size\":" + latest.AssetSize
                + ",\"tag\":\"" + latest.Tag + "\",\"url\":\"" + latest.AssetUrl
                + "\",\"version\":\"" + latest.Version + "\"}";
            File.WriteAllText(cachePath, dirty);
        }
    }
}