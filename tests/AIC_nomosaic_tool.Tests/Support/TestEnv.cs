using System;
using System.IO;

namespace AicNoMosaic.Tests
{
    /// <summary>测试用的路径与临时游戏根。</summary>
    internal static class TestEnv
    {
        public static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AIC_nomosaic_tool", "settings.txt");

        /// <summary>旧版 BepInEx 的 core 目录（升级用例）；未设置则该用例 Skip。</summary>
        public static string OldCoreDir
        {
            get { return (Environment.GetEnvironmentVariable("AIC_OLD_BEPINEX_CORE") ?? "").Trim(); }
        }

        /// <summary>真实游戏目录（只读校验）；未设置则该用例 Skip。</summary>
        public static string GameRoot
        {
            get { return (Environment.GetEnvironmentVariable("AIC_GAME_ROOT") ?? "").Trim(); }
        }

        /// <summary>造一个只含 Assembly-CSharp.dll 的最小游戏目录。</summary>
        public static string NewGameRoot(string tag)
        {
            string root = Path.Combine(Path.GetTempPath(),
                "aic_xunit_" + tag + "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(Path.Combine(root, "AliceInCradle_Data", "Managed"));
            File.WriteAllBytes(Path.Combine(root, "AliceInCradle_Data", "Managed", "Assembly-CSharp.dll"),
                new byte[] { 0x46 });
            return root;
        }

        /// <summary>写 settings.txt（工具启动时读它决定游戏路径与是否自动更新）。</summary>
        public static void WriteSettings(string gameRoot, bool autoUpdate)
        {
            string dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(SettingsPath,
                "GamePath=" + gameRoot + "\r\n" +
                "AutoUpdateBepInEx=" + (autoUpdate ? "1" : "0") + "\r\n" +
                "LastBepInExCheckUtc=0\r\n");
        }

        public static void DeleteTree(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch { }
        }
    }
}
