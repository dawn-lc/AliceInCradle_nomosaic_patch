using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AicNoMosaic.Tests
{
    /// <summary>
    /// 发现期探测：xUnit 2.x 没有运行期动态跳过，所以用「发现时决定 Skip」的 Fact 子类，
    /// 让限流/缺环境变量在 dotnet test 汇总里显示为 Skipped，而不是伪装成通过。
    /// </summary>
    internal static class NetProbe
    {
        private static readonly Lazy<bool> DigestLazy = new Lazy<bool>(ProbeDigest);
        private static readonly Lazy<bool> ReachableLazy = new Lazy<bool>(ProbeReachable);

        public static bool DigestAvailable { get { return DigestLazy.Value; } }

        public static bool Reachable { get { return ReachableLazy.Value; } }

        private static bool ProbeDigest()
        {
            BepInExRelease.ReleaseInfo info = Fetch();
            return info != null && !string.IsNullOrEmpty(info.AssetSha256);
        }

        private static bool ProbeReachable()
        {
            return Fetch() != null;
        }

        private static BepInExRelease.ReleaseInfo Fetch()
        {
            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    Task<BepInExRelease.ReleaseInfo> task = Task.Run(
                        () => BepInExRelease.QueryLatest(false, null, cts.Token));
                    if (!task.Wait(TimeSpan.FromSeconds(30))) return null;
                    return task.Result;
                }
            }
            catch { return null; }
        }
    }

    /// <summary>需要 GitHub API 给出的官方 SHA256（限流时 Skip）。</summary>
    internal sealed class RequiresDigestChannelAttribute : FactAttribute
    {
        public RequiresDigestChannelAttribute()
        {
            if (!NetProbe.DigestAvailable)
                Skip = "GitHub API 限流：未取到官方 SHA256（设 GITHUB_TOKEN 后可复验）";
        }
    }

    /// <summary>需要能连上 GitHub（API 或兜底通道任意一条可用）。</summary>
    internal sealed class RequiresNetworkAttribute : FactAttribute
    {
        public RequiresNetworkAttribute()
        {
            if (!NetProbe.Reachable)
                Skip = "无法从 GitHub 取到最新版本（离线或限流）";
        }
    }

    /// <summary>需要 AIC_OLD_BEPINEX_CORE（旧版升级用例）。</summary>
    internal sealed class RequiresOldCoreAttribute : FactAttribute
    {
        public RequiresOldCoreAttribute()
        {
            string dir = TestEnv.OldCoreDir;
            if (dir.Length == 0 || !Directory.Exists(dir))
                Skip = "未设置 AIC_OLD_BEPINEX_CORE（指向旧版 BepInEx 的 core 目录）";
        }
    }

    /// <summary>旧版升级用例：既要能联网，也要有 AIC_OLD_BEPINEX_CORE。</summary>
    internal sealed class RequiresUpgradePreconditionsAttribute : FactAttribute
    {
        public RequiresUpgradePreconditionsAttribute()
        {
            string dir = TestEnv.OldCoreDir;
            if (!NetProbe.Reachable)
                Skip = "无法从 GitHub 取到最新版本（离线或限流）";
            else if (dir.Length == 0 || !Directory.Exists(dir))
                Skip = "未设置 AIC_OLD_BEPINEX_CORE（指向旧版 BepInEx 的 core 目录）";
        }
    }

    /// <summary>需要 AIC_GAME_ROOT（真机只读校验）。</summary>
    internal sealed class RequiresGameRootAttribute : FactAttribute
    {
        public RequiresGameRootAttribute()
        {
            string dir = TestEnv.GameRoot;
            if (dir.Length == 0 || !Directory.Exists(dir))
                Skip = "未设置 AIC_GAME_ROOT（指向真实游戏目录）";
        }
    }
}