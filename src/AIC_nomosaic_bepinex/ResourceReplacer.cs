using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// 内置资源替换（参考 XiaoMiaoICa mod 的 MultiImagePatchHandler，通用化实现）。
    ///
    /// 原理：Harmony Postfix 拦截 AssetBundle.LoadAsset 两个非泛型重载 —— 加载结果为
    /// Texture2D / Sprite 且资源名命中替换目录里的文件名关键字时，用磁盘 PNG 重建纹理顶掉原资源。
    ///
    /// 与参考实现的差异：
    ///  - 关键字不硬编码：扫描 Replace 目录，文件名（去扩展名）即关键字，放图即生效、删图即还原；
    ///  - Sprite 重建时沿用原资源的 pivot/pixelsPerUnit，替换图为任意分辨率（如高清重制）时
    ///    世界显示尺寸与锚点保持不变；参考实现固定 pivot(0.5,0.5)/PPP=100，等尺寸替换时两者等价；
    ///  - 自带 Dump 能力（导出原生资源为 PNG 定位资源名），替代参考 mod 的 GUI 全类目调试导出。
    ///
    /// 与本插件既有的坑位结论对齐：Postfix 回调只读静态域快照（不触 BaseUnityPlugin 实例，
    /// 见 NoMosaicPlugin v2.1 的 Unity 假 null 教训）；手动 harmony.Patch（不走 PatchAll 约定）。
    /// </summary>
    internal static class ResourceReplacer
    {
        /// <summary>BepInEx/plugins 下的资源根目录名。</summary>
        internal const string ResourceRootName = "AIC_NoMosaic_Resources";

        /// <summary>替换图缓存（key=资源关键字小写）。null 为负缓存（坏图不再反复读盘）。</summary>
        private static readonly Dictionary<string, Texture2D> _cache
            = new Dictionary<string, Texture2D>();

        /// <summary>替换映射（关键字小写 → 绝对路径），启动与开关重开时重建。仅主线程读写，无锁。</summary>
        private static List<KeyValuePair<string, string>> _map
            = new List<KeyValuePair<string, string>>();

        private static ManualLogSource _log;
        private static volatile bool _enabled;
        private static volatile bool _dump;
        private static bool _warnedNoDump;
        private static bool _warnedRuntime;

        internal static string ResourceRoot
        {
            get { return Path.Combine(Paths.PluginPath, ResourceRootName); }
        }

        /// <summary>用户替换图目录：文件名（去扩展名）= 资源关键字。</summary>
        internal static string ReplaceDir
        {
            get { return Path.Combine(ResourceRoot, "Replace"); }
        }

        /// <summary>原生资源导出目录（DumpLoadedTextures 开关产生，用于排查资源名）。</summary>
        internal static string DumpDir
        {
            get { return Path.Combine(ResourceRoot, "Dump"); }
        }

        // ---------- 生命周期 ----------

        /// <summary>同步配置快照（Awake 绑定后与 SettingChanged 时调用，遵循静态域范式）。</summary>
        internal static void Configure(bool enabled, bool dump, ManualLogSource log)
        {
            bool wasEnabled = _enabled;
            _enabled = enabled;
            _dump = dump;
            _log = log;
            if (enabled && !wasEnabled) RefreshMap();   // 关→开：重扫目录，纳入新放/新删的替换图
        }

        /// <summary>挂载 LoadAsset 补丁。手动 Patch（参考 PatchAll 静默跳过坑），失败不影响去码主功能。</summary>
        internal static void Install(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            try
            {
                EnsureDirectories();

                // 泛型 LoadAsset<T> 不挂：Harmony 对泛型方法只能作用于泛型定义，
                // 且参考 mod 实机已证实游戏主加载路径走非泛型重载
                TryPatch(harmony, new[] { typeof(string) });
                TryPatch(harmony, new[] { typeof(string), typeof(Type) });

                int hooked = harmony.GetPatchedMethods()
                    .Count(m => m != null && m.DeclaringType == typeof(AssetBundle));
                log.LogInfo("资源替换已挂载 AssetBundle.LoadAsset ×" + hooked +
                    (hooked < 2 ? "（部分重载在本引擎版本缺失）" : "") +
                    "，替换目录：" + ReplaceDir +
                    (_map.Count > 0 ? "（" + _map.Count + " 张替换图待命）" : "（当前无替换图）"));
            }
            catch (Exception ex)
            {
                log.LogError("资源替换初始化失败：" + ex.Message);
            }
        }

        /// <summary>重扫替换目录，重建关键字映射（关键字按序好稳定，Contains 命中第一项）。</summary>
        private static void RefreshMap()
        {
            var map = new List<KeyValuePair<string, string>>();
            try
            {
                if (Directory.Exists(ReplaceDir))
                {
                    foreach (string file in Directory.EnumerateFiles(ReplaceDir))
                    {
                        string ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") continue;
                        string key = Path.GetFileNameWithoutExtension(file);
                        if (string.IsNullOrEmpty(key)) continue;
                        map.Add(new KeyValuePair<string, string>(key.ToLowerInvariant(), file));
                    }
                    map.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                }
            }
            catch (Exception ex)
            {
                if (_log != null) _log.LogWarning("扫描替换目录失败：" + ex.Message);
            }
            _map = map;
            if (_log != null && map.Count > 0)
                _log.LogInfo("资源替换待命：" + map.Count + " 张替换图（" + ReplaceDir + "）");
        }

        /// <summary>首次运行创建目录，并放一份用法说明，替换目录为空时开箱可用。</summary>
        private static void EnsureDirectories()
        {
            if (Directory.Exists(DumpDir) == false)
                Directory.CreateDirectory(DumpDir);
            if (Directory.Exists(ReplaceDir) == false)
            {
                Directory.CreateDirectory(ReplaceDir);
                try
                {
                    File.WriteAllText(Path.Combine(ReplaceDir, "README.txt"),
                        "把要替换的 PNG 放进本目录，文件名（去掉扩展名）= 资源关键字。\r\n" +
                        "游戏经 AssetBundle.LoadAsset 加载的 Texture2D/Sprite 名字包含该关键字" +
                        "（不区分大小写子串匹配）即被替换；删除图片即还原原生资源。\r\n\r\n" +
                        "不知道资源名？（两种方式）\r\n" +
                        "1. 在插件配置 BepInEx/config/me.dawnlc.aic.nomosaic.cfg 里把" +
                        " ResourceReplace.DumpLoadedTextures 设为 true 后启动游戏，\r\n" +
                        "   加载过的原生贴图会导出到上级 Dump/ 目录，文件名即资源名；确认后请关闭该开关。\r\n" +
                        "2. 用 BepInEx 日志（LogOutput.log）搜索本插件的资源替换命中记录。\r\n\r\n" +
                        "注意：替换发生在资源进入内存的时机，开关切换只影响之后加载的资源，\r\n" +
                        "已显示中的资源需重新加载（重进场景/重启游戏）才会还原。");
                }
                catch
                {
                    // 说明文件写失败不影响功能
                }
            }
        }

        // ---------- Harmony Postfix ----------
        // 参考形态：静态方法 + ref UnityEngine.Object __result（XiaoMiaoICa 的 PostfixSync 同构）。
        // 参数只依赖形参 name（两个重载均有）与 __result（Harmony 机制）。
        // 不接 Type 形参：Unity 第二参实名 systemTypeInstance，按名注入会绑定失败。
        // 回调零开销路径：开关关闭或结果非纹理/精灵时仅一次 bool 判断即返回，对游戏加载无感。

        internal static void Postfix(string name, ref UnityEngine.Object __result)
        {
            OnLoaded(name, ref __result);
        }

        private static void OnLoaded(string name, ref UnityEngine.Object result)
        {
            if (_enabled == false || string.IsNullOrEmpty(name) || result == null) return;
            if (!(result is Texture2D) && !(result is Sprite)) return;

            // 跨版本兜底：Postfix 抛异常会直接打断游戏自身的资源加载。
            // 整体吞异常 + 一次性告警（后续同类静默），绝不让替换失败演变成游戏加载失败。
            try
            {
                // Dump 先于替换执行：导出的是游戏原生内容
                if (_dump) DumpMaybe(name, result);
                Replace(name, ref result);
            }
            catch (Exception ex)
            {
                if (_log != null && _warnedRuntime == false)
                {
                    _warnedRuntime = true;
                    _log.LogWarning("资源替换处理异常（同类问题此轮不再重复报告）：" +
                        name + "（" + ex.Message + "）");
                }
            }
        }

        private static void Replace(string name, ref UnityEngine.Object result)
        {
            List<KeyValuePair<string, string>> map = _map;
            if (map.Count == 0) return;

            string lower = name.ToLowerInvariant();
            for (int i = 0; i < map.Count; i++)
            {
                if (lower.Contains(map[i].Key) == false) continue;

                Texture2D tex = LoadCustom(map[i].Value, map[i].Key);
                if (tex == null) continue;   // 坏图：尝试下一个候选关键字

                Sprite old = result as Sprite;
                if (old != null)
                {
                    // 沿用原 sprite 的渲染参数；替换图分辨率不同（高清重制）时按比例校正，
                    // 保证世界显示尺寸与锚点与原资源一致
                    float scale = (old.rect.width > 0f) ? tex.width / old.rect.width : 1f;
                    Sprite sp = Sprite.Create(tex,
                        new Rect(0f, 0f, tex.width, tex.height),
                        old.pivot * scale,
                        old.pixelsPerUnit * scale);
                    sp.name = name;
                    result = sp;
                }
                else
                {
                    result = tex;
                    result.name = name;   // 保留加载名：部分脚本按资源名二次查找
                }
                if (_log != null)
                    _log.LogDebug("资源替换：" + name + " ← " + Path.GetFileName(map[i].Value));
                return;
            }
        }

        private static Texture2D LoadCustom(string path, string cacheKey)
        {
            Texture2D tex;
            if (_cache.TryGetValue(cacheKey, out tex)) return tex;

            try
            {
                tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (ImageApi.LoadImage(tex, File.ReadAllBytes(path)))
                {
                    tex.name = cacheKey;
                    _cache[cacheKey] = tex;
                    return tex;
                }
                UnityEngine.Object.Destroy(tex);
                if (_log != null) _log.LogWarning("替换图解码失败：" + path);
            }
            catch (Exception ex)
            {
                if (_log != null) _log.LogWarning("替换图读取失败：" + path + "（" + ex.Message + "）");
            }
            _cache[cacheKey] = null;   // 负缓存
            return null;
        }

        // ---------- Dump：导出原生资源为 PNG，定位资源名 ----------

        private static void DumpMaybe(string name, UnityEngine.Object result)
        {
            try
            {
                Texture2D src;
                Rect rect;
                Sprite sprite = result as Sprite;
                if (sprite != null && sprite.texture != null)
                {
                    src = sprite.texture;
                    rect = sprite.rect;
                }
                else
                {
                    Texture2D t = result as Texture2D;
                    if (t == null) return;
                    src = t;
                    rect = new Rect(0f, 0f, t.width, t.height);
                }

                string path = Path.Combine(DumpDir, SanitizeFileName(name) + ".png");
                if (File.Exists(path)) return;   // 同次存档期间同名资源只导一次

                byte[] png = CaptureToPng(src, rect);
                if (png != null && png.Length > 0)
                    File.WriteAllBytes(path, png);
            }
            catch (Exception ex)
            {
                // Dump 是调试辅助，任何单张失败静默降级（每资源类型只提示一次，避免日志刷屏）
                if (_warnedNoDump == false && _log != null)
                {
                    _warnedNoDump = true;
                    _log.LogWarning("部分资源无法导出（如运行时合成纹理），示例：" + name + "（" + ex.Message + "）");
                }
            }
        }

        /// <summary>统一走 GPU blit 取回像素：对压缩/不可读纹理同样适用（直接 GetPixels 会抛异常）。</summary>
        private static byte[] CaptureToPng(Texture2D src, Rect rect)
        {
            int w = Mathf.Max(1, (int)rect.width);
            int h = Mathf.Max(1, (int)rect.height);

            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0);
            Graphics.Blit(src, rt);
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = rt;
            Texture2D capture = new Texture2D(w, h, TextureFormat.RGBA32, false);
            capture.ReadPixels(new Rect(0f, 0f, w, h), 0, 0);
            capture.Apply(false, false);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);

            byte[] png = ImageApi.EncodeToPNG(capture);
            UnityEngine.Object.Destroy(capture);
            return png;
        }

        private static string SanitizeFileName(string name)
        {
            char[] chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                bool safe = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                            (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.';
                if (safe == false) chars[i] = '_';
            }
            return new string(chars);
        }

        /// <summary>
        /// 精确定位 LoadAsset 非泛型重载。2.5.0 实机坑：AccessTools.Method 带参数匹配时
        /// 会把签名同为 (string) / (string, Type) 的泛型定义 LoadAsset<T> 一并认定为候选
        /// → "Ambiguous match found."；此处遍历后排除泛型定义再逐参比对，结果唯一。
        /// </summary>
        private static MethodBase FindLoadAsset(Type[] paramTypes)
        {
            MethodInfo[] methods = typeof(AssetBundle).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "LoadAsset" || m.IsGenericMethod) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != paramTypes.Length) continue;
                bool match = true;
                for (int p = 0; p < ps.Length; p++)
                {
                    if (ps[p].ParameterType != paramTypes[p]) { match = false; break; }
                }
                if (match) return m;
            }
            return null;
        }

        private static void TryPatch(Harmony harmony, Type[] parameters)
        {
            MethodBase target = FindLoadAsset(parameters);
            if (target == null)
            {
                if (_log != null)
                    _log.LogWarning("未找到 AssetBundle.LoadAsset(" +
                        string.Join(", ", parameters.Select(p => p.Name)) + ") 非泛型重载，已跳过");
                return;
            }
            try
            {
                harmony.Patch(target,
                    postfix: new HarmonyMethod(AccessTools.Method(
                        typeof(ResourceReplacer), nameof(Postfix))));
            }
            catch (Exception ex)
            {
                if (_log != null)
                    _log.LogWarning("挂载 LoadAsset(" +
                        string.Join(", ", parameters.Select(p => p.Name)) + ") 失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 引擎跨版本桥（反射双通道）：优先 Unity 2017+ 的静态 ImageConversion API，
        /// 不可用时回落到各版本都在的 Texture2D 实例 legacy 方法；全程反射调用，
        /// 同时规避旧存根包上直调实例 API 的 obsolete 编译告警。结果首次使用时解析并缓存。
        /// </summary>
        private static class ImageApi
        {
            private static MethodInfo _loadImage, _encodePng;
            private static bool _resolved;

            private static Type FindEngineType(string nsCls, string module)
            {
                // 引擎模块程序集通常已随引擎初始化驻留；AQN 直查失败时全域扫描兜底
                Type t = Type.GetType(nsCls + ", " + module);
                if (t != null) return t;
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    if (loaded[i].GetName().Name == module)
                        return loaded[i].GetType(nsCls);
                }
                return null;
            }

            private static void Resolve()
            {
                if (_resolved) return;
                _resolved = true;

                Type conv = FindEngineType("UnityEngine.ImageConversion", "UnityEngine.ImageConversionModule");
                if (conv != null)
                {
                    _loadImage = conv.GetMethod("LoadImage", new[] { typeof(Texture2D), typeof(byte[]) });
                    _encodePng = conv.GetMethod("EncodeToPNG", new[] { typeof(Texture2D) });
                }
                if (_loadImage == null)
                    _loadImage = typeof(Texture2D).GetMethod("LoadImage", new[] { typeof(byte[]) });
                if (_encodePng == null)
                    _encodePng = typeof(Texture2D).GetMethod("EncodeToPNG", Type.EmptyTypes);
            }

            /// <returns>false = 解码失败（调用方已另有告警兜底）。</returns>
            internal static bool LoadImage(Texture2D tex, byte[] data)
            {
                Resolve();
                if (_loadImage == null) return false;
                try
                {
                    if (_loadImage.IsStatic)
                        return (bool)_loadImage.Invoke(null, new object[] { tex, data });
                    return (bool)_loadImage.Invoke(tex, new object[] { data });
                }
                catch
                {
                    return false;
                }
            }

            internal static byte[] EncodeToPNG(Texture2D tex)
            {
                Resolve();
                if (_encodePng == null) return null;
                try
                {
                    object r = _encodePng.IsStatic
                        ? _encodePng.Invoke(null, new object[] { tex })
                        : _encodePng.Invoke(tex, null);
                    return r as byte[];
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
