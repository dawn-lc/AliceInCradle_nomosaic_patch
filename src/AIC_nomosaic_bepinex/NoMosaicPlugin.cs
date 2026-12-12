using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// Alice In Cradle 去马赛克 BepInEx 插件（v2.5.2）。
    /// ① 运行时拦截 nel.MosaicShower.FnDrawMosaic —— 游戏更新免重打，删除即还原。
    /// ② 内置资源替换（ResourceReplacer）：按 Replace 目录文件名关键字，
    ///    替换 AssetBundle.LoadAsset 加载的 Texture2D/Sprite，放图即生效，删图即还原。
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class NoMosaicPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "me.dawnlc.aic.nomosaic";
        public const string PluginName = "AIC NoMosaic";
        public const string PluginVersion = "2.5.2";

        internal ConfigEntry<bool> Enabled;
        internal ConfigEntry<bool> ReplaceEnabled;
        internal ConfigEntry<bool> ReplaceDump;
        internal static NoMosaicPlugin Instance { get; private set; }

        private void Awake()
        {
            Instance = this;

            // 跨版本排障：一行环境指纹（BepInEx 程序集版本 + Unity 引擎版本）。
            // 用户回报问题时只需取此行 + 首条 Error；失败不打断初始化。
            try
            {
                Logger.LogInfo("环境：BepInEx " +
                    typeof(BaseUnityPlugin).Assembly.GetName().Version +
                    " / Unity " + UnityEngine.Application.unityVersion);
            }
            catch { /* 排障信息，非关键 */ }

            Enabled = Config.Bind(
                "General",
                "Enabled",
                true,
                "去马赛克总开关。可直接编辑 BepInEx/config/" + PluginGuid + ".cfg，" +
                "或用 BepInEx ConfigurationManager（F1）热切换。");
            NoMosaicPatch.SkipOriginal = Enabled.Value;
            Enabled.SettingChanged += (s, e) => NoMosaicPatch.SkipOriginal = Enabled.Value;

            // 内置资源替换：数据驱动（Replace 目录的文件名 = 资源关键字）
            ReplaceEnabled = Config.Bind(
                "ResourceReplace",
                "Enabled",
                true,
                "内置资源替换总开关。把 PNG 放到 BepInEx/plugins/AIC_NoMosaic_Resources/Replace/，" +
                "文件名（去扩展名）作为资源关键字，命中 AssetBundle.LoadAsset 加载的 " +
                "Texture2D/Sprite 即替换，删除图片即还原。");
            ReplaceDump = Config.Bind(
                "ResourceReplace",
                "DumpLoadedTextures",
                false,
                "排查用：把游戏经 AssetBundle.LoadAsset 加载的 Texture2D/Sprite 首次导出为 PNG 到 " +
                "BepInEx/plugins/AIC_NoMosaic_Resources/Dump/（文件名即资源名）。确认资源名后请关闭。");
            SyncResourceReplacer();
            ReplaceEnabled.SettingChanged += (s, e) => SyncResourceReplacer();
            ReplaceDump.SettingChanged += (s, e) => SyncResourceReplacer();

            // 依赖缺失补装钩子：游戏自研组件（unsafeAssem 等）走 Managed/ 目录
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                if (e.Name.StartsWith("AIC_nomosaic_bepinex")) return null;
                string probe = System.IO.Path.Combine(
                    UnityEngine.Application.dataPath, "Managed",
                    new AssemblyName(e.Name).Name + ".dll");
                return System.IO.File.Exists(probe)
                    ? Assembly.LoadFrom(probe)
                    : null;
            };

            ApplyPatch();
        }

        private void ApplyPatch()
        {
            var logger = Logger;
            var harmony = new Harmony(PluginGuid);
            try
            {
                Assembly asm = Assembly.Load("Assembly-CSharp");
                Type type = asm.GetType("nel.MosaicShower", true);
                MethodBase target = AccessTools.Method(type, "FnDrawMosaic")
                    ?? throw new MissingMethodException(type.FullName, "FnDrawMosaic");

                NoMosaicPatch.SkipOriginal = Enabled.Value;
                harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(NoMosaicPatch), nameof(NoMosaicPatch.Prefix))));

                logger.LogInfo(PluginName + " " + PluginVersion + " 已注入，去码" +
                    (Enabled.Value ? "生效" : "已停用"));
            }
            catch (Exception ex)
            {
                logger.LogError("注入失败（游戏版本可能不兼容）：" + ex.Message);
            }

            // 资源替换独立挂载：与去码互不影响，失败只记日志
            ResourceReplacer.Install(harmony, logger);
        }

        private void SyncResourceReplacer()
        {
            ResourceReplacer.Configure(ReplaceEnabled.Value, ReplaceDump.Value, Logger);
        }
    }

    internal static class NoMosaicPatch
    {
        public static volatile bool SkipOriginal;

        public static bool Prefix()
        {
            return !SkipOriginal;   // 去码开 → false 跳过原方法（不画码）；关 → 放行
        }
    }
}
