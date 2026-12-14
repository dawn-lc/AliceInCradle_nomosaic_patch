using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    /// <summary>
    /// 真机只读校验：只查版本、比对关键文件 mtime，绝不写真实游戏目录。
    /// 刻意不在这里跑自动更新流程，避免上游真发新版时测试去动玩家的游戏。
    /// </summary>
    [Collection("bepinex-chain")]
    public class RealGameTests
    {
        public RealGameTests(ChainFixture chain)
        {
        }

        [RequiresGameRoot]
        public void InstalledVersion_IsReadable()
        {
            string version = BepInExInstaller.GetInstalledVersion(TestEnv.GameRoot);
            Assert.False(string.IsNullOrEmpty(version));
            Assert.NotEqual("0.0.0.0", version);
        }

        [RequiresGameRoot]
        public void VersionCheck_DoesNotTouchGameFiles()
        {
            List<string> before = Snapshot(TestEnv.GameRoot);
            BepInExRelease.QueryLatest(true, null, CancellationToken.None);
            List<string> after = Snapshot(TestEnv.GameRoot);
            Assert.Equal(before, after);
        }

        private static List<string> Snapshot(string gameRoot)
        {
            var snapshot = new List<string>();
            string[] relatives =
            {
                "winhttp.dll",
                "doorstop_config.ini",
                Path.Combine("BepInEx", "core", "BepInEx.dll"),
                Path.Combine("BepInEx", "plugins", "AIC_nomosaic_bepinex.dll"),
            };
            foreach (string rel in relatives)
            {
                string path = Path.Combine(gameRoot, rel);
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    snapshot.Add(rel + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks);
                }
                else
                {
                    snapshot.Add(rel + "|missing");
                }
            }
            return snapshot;
        }
    }
}
