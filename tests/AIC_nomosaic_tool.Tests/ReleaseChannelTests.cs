using System.IO;
using System.Reflection;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    [Collection("bepinex-chain")]
    public class ReleaseChannelTests
    {
        private readonly ChainFixture _chain;

        public ReleaseChannelTests(ChainFixture chain)
        {
            _chain = chain;
        }

        /// <summary>API 主通道：版本、资源名、大小、官方 SHA256 都由 GitHub 给。</summary>
        [RequiresDigestChannel]
        public void ApiChannel_YieldsOfficialDigest()
        {
            var info = BepInExRelease.QueryLatest(false, null, CancellationToken.None);
            Assert.False(string.IsNullOrEmpty(info.Version));
            Assert.False(string.IsNullOrEmpty(info.AssetName));
            Assert.True(info.AssetSize > 0);
            Assert.Matches("^[0-9a-f]{64}$", info.AssetSha256);
        }

        /// <summary>元数据缓存只应保存带 digest 的记录（v2.8.1 的缺陷：无摘要也会落盘）。</summary>
        [RequiresDigestChannel]
        public void MetadataCache_HoldsDigestOnly()
        {
            var info = BepInExRelease.QueryLatest(false, null, CancellationToken.None);
            string cachePath = Path.Combine(BepInExInstaller.CacheDir, "latest-release.json");
            Assert.True(File.Exists(cachePath));
            string json = File.ReadAllText(cachePath);
            Assert.DoesNotContain("\"sha256\":null", json);
            Assert.Contains("\"sha256\":\"" + info.AssetSha256.Substring(0, 8), json);
        }

        /// <summary>兜底通道：解析 releases/latest 的 302 拿 tag，再探测资源名。</summary>
        [RequiresNetwork]
        public void RedirectProbe_MatchesApiVersion()
        {
            var latest = _chain.Latest;
            MethodInfo probe = typeof(BepInExRelease).GetMethod("ProbeFromRedirect",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.True(probe != null, "找不到 ProbeFromRedirect，测试需要同步更新");
            var probed = (BepInExRelease.ReleaseInfo)probe.Invoke(null, new object[] { null, CancellationToken.None });
            Assert.NotNull(probed);
            Assert.Equal(latest.Version, probed.Version);
            Assert.True(probed.AssetSize > 0);
        }
    }
}