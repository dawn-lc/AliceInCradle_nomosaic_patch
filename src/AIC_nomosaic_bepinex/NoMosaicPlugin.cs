using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// Alice In Cradle 去马赛克 BepInEx 插件（v2.6.0）。
    ///
    /// 运行期修改全部走 Harmony（见 HookBootstrap / ResourceReplacer）：
    ///  - 去码：Prefix 短路 nel.MosaicShower.FnDrawMosaic（游戏更新免重打，删除即还原）；
    ///  - 资源替换：引擎加载层（AssetBundle.LoadAsset 非泛型重载、AssetBundleRequest.asset）
    ///    + 游戏包装层（XX.MImage 构造器换纹理）双层拦截，放图即生效、删图即还原。
    ///
    /// 目标定位不做"手搓扫描"：TargetResolver 三级回退（Type.GetType / 已加载程序集 /
    /// AccessTools.TypeByName / 短名后缀），每个钩子独立失败并打印目标签名，缺失只降级不影响其它功能。
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class NoMosaicPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "me.dawnlc.aic.nomosaic";
        public const string PluginName = "AIC NoMosaic";
        public const string PluginVersion = "2.6.0";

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
                "文件名（去扩展名）作为资源关键字，命中被加载的 Texture2D/Texture 即替换，删除图片即还原。");
            ReplaceDump = Config.Bind(
                "ResourceReplace",
                "DumpLoadedTextures",
                false,
                "排查用：把游戏加载的 Texture2D/Sprite 首次导出为 PNG 到 " +
                "BepInEx/plugins/AIC_NoMosaic_Resources/Dump/（文件名即资源名）。确认资源名后请关闭。");
            ResourceReplacer.Configure(ReplaceEnabled.Value, ReplaceDump.Value, Logger);
            ReplaceEnabled.SettingChanged += (s, e) => ResourceReplacer.Configure(ReplaceEnabled.Value, ReplaceDump.Value, Logger);
            ReplaceDump.SettingChanged += (s, e) => ResourceReplacer.Configure(ReplaceEnabled.Value, ReplaceDump.Value, Logger);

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

            HookBootstrap.Install(Logger);
        }
    }

    /// <summary>去码 Prefix：开 → 返回 false 跳过原方法（不画码）；关 → 放行原逻辑。</summary>
    internal static class NoMosaicPatch
    {
        public static volatile bool SkipOriginal;

        public static bool Prefix()
        {
            return !SkipOriginal;
        }
    }
}
