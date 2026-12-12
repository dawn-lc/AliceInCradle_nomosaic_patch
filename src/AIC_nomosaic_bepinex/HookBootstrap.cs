using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// Harmony 补丁的统一装配点（v2.6）。
    ///
    /// 设计目标（针对"手搓运行时修改"的脆弱点）：
    ///   1. 目标解析不写死程序集：先用 Type.GetType / AppDomain 扫描 / AccessTools.TypeByName
    ///      三级查找，程序集被改名或类型被移到别的 dll 也能找到；
    ///   2. 每个钩子独立 try/catch：单个目标缺失只降级该功能并写日志，不影响去码主功能；
    ///   3. 启动即为每个钩子打印"目标签名 + 结果"，并在末尾打印 Harmony.GetPatchedMethods()
    ///      的实际生效清单 —— 用户回报问题时日志即可定位是哪一层没挂上；
    ///   4. 全部手动 harmony.Patch（不用 PatchAll）：HarmonyX 的 PatchAll 对缺失目标会静默
    ///      跳过，正好和"失败必须可见"的目标相反。
    /// </summary>
    internal static class HookBootstrap
    {
        private static readonly List<string> Installed = new List<string>();
        private static readonly List<string> Failed = new List<string>();

        internal static ManualLogSource Log { get; private set; }
        internal static Harmony Harmony { get; private set; }

        internal static void Install(ManualLogSource log)
        {
            Log = log;
            Harmony = new Harmony(NoMosaicPlugin.PluginGuid);
            Installed.Clear();
            Failed.Clear();

            InstallNoMosaic();
            ResourceReplacer.Install(Harmony, log);
            SettingsUi.Install(Harmony, log);

            if (Installed.Count > 0) log.LogInfo("已挂载：" + string.Join("；", Installed));
            if (Failed.Count > 0) log.LogWarning("未挂载：" + string.Join("；", Failed));

            try
            {
                List<MethodBase> patched = Harmony.GetPatchedMethods()
                    .Where(m => m != null).Distinct().ToList();
                log.LogInfo("Harmony 生效方法 ×" + patched.Count + "：" +
                    string.Join("，", patched.Select(Describe)));
            }
            catch (Exception ex)
            {
                log.LogWarning("读取 Harmony 补丁清单失败：" + ex.Message);
            }
        }

        // ============================ 去码 ============================

        private static void InstallNoMosaic()
        {
            try
            {
                Type type = TargetResolver.FindType("nel.MosaicShower", "MosaicShower");
                if (type == null)
                {
                    RecordFail("MosaicShower 类型（nel.MosaicShower）未找到，去码不可用", null);
                    return;
                }

                MethodBase target = TargetResolver.FindMethod(type, "FnDrawMosaic", 3);
                if (target == null)
                {
                    RecordFail("MosaicShower.FnDrawMosaic(3 参) 未找到，去码不可用；该类型方法：" +
                        string.Join("，", type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                            BindingFlags.Instance | BindingFlags.Static).Select(m => m.Name).Distinct()), null);
                    return;
                }

                NoMosaicPatch.SkipOriginal = NoMosaicPlugin.Instance != null
                    ? NoMosaicPlugin.Instance.Enabled.Value
                    : true;

                Harmony.Patch(target,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(NoMosaicPatch), nameof(NoMosaicPatch.Prefix))));
                RecordOk("去码 " + Describe(target));
            }
            catch (Exception ex)
            {
                RecordFail("去码补丁挂载异常：" + ex.Message, ex);
            }
        }

        // ============================ 记录 ============================

        internal static void RecordOk(string what)
        {
            Installed.Add(what);
        }

        internal static void RecordFail(string what, Exception ex)
        {
            string text = what;
            if (ex != null && ex.InnerException != null) text += "（内层：" + ex.InnerException.Message + "）";
            Failed.Add(text);
            if (Log != null) Log.LogWarning(text);
        }

        internal static string Describe(MethodBase m)
        {
            if (m == null) return "?";
            string decl = m.DeclaringType == null ? "?" : m.DeclaringType.FullName;
            string ps = string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name));
            string ret = "(void)";
            MethodInfo mi = m as MethodInfo;
            if (mi != null) ret = mi.ReturnType.Name;
            return decl + "." + m.Name + "(" + ps + ") -> " + ret;
        }
    }

    /// <summary>
    /// 游戏类型/方法的容错定位：不依赖固定程序集名，三级回退 + 唯一性校验。
    /// 只用于本插件相关的少量目标，不做全局缓存（一次启动解析一次即可）。
    /// </summary>
    internal static class TargetResolver
    {
        /// <summary>按全名找类型：Type.GetType → 已加载程序集 → AccessTools.TypeByName → 短名后缀兜底。</summary>
        internal static Type FindType(string fullName, string shortName = null)
        {
            if (!string.IsNullOrEmpty(fullName))
            {
                Type t = null;
                try { t = Type.GetType(fullName); } catch { }
                if (t != null) return t;

                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    try { t = assemblies[i].GetType(fullName); } catch { }
                    if (t != null) return t;
                }
                try { t = AccessTools.TypeByName(fullName); } catch { }
                if (t != null) return t;
            }

            if (string.IsNullOrEmpty(shortName)) return null;
            Assembly[] all = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < all.Length; i++)
            {
                Type[] types;
                try { types = all[i].GetTypes(); } catch { continue; }
                for (int k = 0; k < types.Length; k++)
                {
                    string nm = types[k].Name;
                    if (nm == shortName || nm.EndsWith("." + shortName, StringComparison.Ordinal))
                        return types[k];
                }
            }
            return null;
        }

        /// <summary>按"名称 + 参数个数"找方法；多候选（重载）时只接受唯一命中，避免误挂。</summary>
        internal static MethodBase FindMethod(Type type, string name, int paramCount)
        {
            if (type == null) return null;
            MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            MethodInfo found = null;
            int hits = 0;
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Name != name) continue;
                if (methods[i].GetParameters().Length != paramCount) continue;
                found = methods[i];
                hits++;
            }
            return hits == 1 ? found : null;
        }
    }
}
