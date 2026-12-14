using Xunit;

namespace AicNoMosaic.Tests
{
    /// <summary>版本比较规则（纯函数，不联网）。夹具是中性数字，与线上实际版本无关。</summary>
    public class VersionTests
    {
        [Theory]
        [InlineData("v1.2.3", "1.2.3.0", 0)]      // 缺位按 0
        [InlineData("1.2.3", "1.2.4", -1)]        // 常规大小
        [InlineData("v1.2.3", "1.2.3", 0)]        // v 前缀
        [InlineData("1.2.4", "1.2.3", 1)]         // 反向
        [InlineData("1.2.10", "1.2.9", 1)]        // 数字序而非字典序
        [InlineData("2.0.0-be.1", "2.0.0", 0)]    // 预发布后缀
        [InlineData("1.2.3+abc123", "1.2.3", 0)]  // 构建元数据
        public void CompareVersions(string a, string b, int expected)
        {
            Assert.Equal(expected, BepInExRelease.CompareVersions(a, b));
            Assert.Equal(-expected, BepInExRelease.CompareVersions(b, a));
        }

        [Fact]
        public void Normalize_StripsPrefixAndSuffix()
        {
            Assert.Equal("1.2.3", BepInExRelease.NormalizeVersion("v1.2.3"));
            Assert.Equal("1.2.3", BepInExRelease.NormalizeVersion("1.2.3+build.7"));
            Assert.Equal("2.0.0", BepInExRelease.NormalizeVersion("v2.0.0-beta.1"));
        }
    }
}