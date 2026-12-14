using System;
using System.IO;
using System.Threading;
using Xunit;

namespace AicNoMosaic.Tests
{
    [Collection("bepinex-chain")]
    public class GameRunningTests
    {
        private readonly ChainFixture _chain;

        public GameRunningTests(ChainFixture chain)
        {
            _chain = chain;
        }

        private static string AssemblyDll(string root)
        {
            return Path.Combine(root, "AliceInCradle_Data", "Managed", "Assembly-CSharp.dll");
        }

        [Fact]
        public void LockedAssembly_IsDetectedAsRunning()
        {
            string root = _chain.NewGameRoot("running");
            using (var hold = new FileStream(AssemblyDll(root), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.True(BepInExInstaller.IsGameRunning(root));
            }
            Assert.False(BepInExInstaller.IsGameRunning(root));
        }

        [Fact]
        public void Install_IsRefusedWhileGameRunning()
        {
            string root = _chain.NewGameRoot("running2");
            using (var hold = new FileStream(AssemblyDll(root), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = Assert.Throws<InvalidOperationException>(
                    () => { BepInExInstaller.InstallFromWeb(root, null, CancellationToken.None); });
                Assert.Contains("游戏正在运行", ex.Message);
            }
            Assert.False(Directory.Exists(Path.Combine(root, "BepInEx")), "占用时不应写盘");
        }
    }
}