using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// Alice In Cradle 去马赛克 BepInEx 插件（v2.10.0）。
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
        public const string PluginVersion = "2.10.0";

        internal ConfigEntry<bool> Enabled;
        internal ConfigEntry<bool> ReplaceEnabled;
        internal ConfigEntry<bool> ReplaceDump;
        internal static NoMosaicPlugin Instance { get; private set; }

        // 静态引用：插件 MonoBehaviour 可能随场景切换被销毁，而设置界面/补丁仍需读写配置，
        // 所以配置项本身（BepInEx ConfigEntry）用静态字段持有，不依赖对象实例存活。
        internal static ConfigEntry<bool> StaticEnabled;
        internal static ConfigEntry<bool> StaticReplace;
        internal static ConfigEntry<bool> StaticDump;
        internal static ConfigFile StaticConfig;
        internal static ManualLogSource StaticLog;

        private void Awake()
        {
            Instance = this;
            StaticConfig = Config;
            StaticLog = Logger;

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
            StaticEnabled = Enabled;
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
            StaticReplace = ReplaceEnabled;
            StaticDump = ReplaceDump;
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

            // 调试用本地 RPC（默认关闭；开启后可在不依赖截图的情况下读状态/调方法）
            DebugBridge.Start(Config, Logger);
        }



        /// <summary>
        /// 游戏内设置界面（SettingsUi 注入的行）回调：把开关写回插件配置并立即生效，
        /// 同时落盘到 BepInEx 配置文件，下次启动保持一致。
        /// </summary>
        internal void ApplyUiToggle(string key, bool on)
        {
            ApplyUiToggleStatic(key, on);
        }

        /// <summary>读取某个开关的当前值（不依赖插件对象存活）。</summary>
        internal static bool GetToggle(string key)
        {
            if (key == "aic_no_mosaic") return StaticEnabled != null && StaticEnabled.Value;
            if (key == "aic_replace") return StaticReplace != null && StaticReplace.Value;
            if (key == "aic_dump") return StaticDump != null && StaticDump.Value;
            return false;
        }

        /// <summary>设置界面回调：写入配置、立即生效、并落盘（不依赖插件对象存活）。</summary>
        internal static bool ApplyUiToggleStatic(string key, bool on)
        {
            ConfigEntry<bool> entry;
            if (key == "aic_no_mosaic")
            {
                entry = StaticEnabled;
                NoMosaicPatch.SkipOriginal = on;
            }
            else if (key == "aic_replace")
            {
                entry = StaticReplace;
            }
            else if (key == "aic_dump")
            {
                entry = StaticDump;
            }
            else
            {
                return false;
            }

            if (entry != null) entry.Value = on;

            if (key == "aic_replace" || key == "aic_dump")
                ResourceReplacer.Configure(GetToggle("aic_replace"), GetToggle("aic_dump"), StaticLog);

            try
            {
                if (StaticConfig != null) StaticConfig.Save();
            }
            catch (Exception ex)
            {
                if (StaticLog != null) StaticLog.LogWarning("设置界面保存配置失败：" + ex.Message);
            }
            return true;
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
