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
    /// 内置资源替换（Harmony 双层钩子，v2.6）。
    ///
    /// 反编译 0.30（Assembly-CSharp / unsafeAssem）后的实测调用链：
    ///   XX.MTI.Load&lt;Texture&gt;(path) → AssetBundle.LoadAsset&lt;T&gt;(name) → **非泛型**
    ///   AssetBundle.LoadAsset(name, typeof(T))  → 再 new XX.MImage(texture) 缓存到 MTI.OImg；
    ///   异步分支 MTIOneImage.initializeResource 走 LoadAssetAsync&lt;Texture&gt;，回调里仍回落到
    ///   MTI.LoadImage → 同一条非泛型加载链。
    /// 因此：
    ///   1) 引擎加载层：非泛型 LoadAsset(string) / (string,Type) Postfix（同步链全覆盖），
    ///      外加 AssetBundleRequest.asset getter Postfix（异步读取 asset 的消费方也能命中）；
    ///   2) 游戏包装层：XX.MImage..ctor(Texture) Postfix 直接把包装对象里的 Tx_ 换成替换图，
    ///      get_Tx / getMtr / get_width / get_height 等全部经由该字段的访问面一起生效
    ///      （0.30 里 get_Tx 有 92 处调用，是纹理的总入口）。
    /// 两层互不依赖：引擎改版只需保住其中一层，另一层降级即可。
    /// </summary>
    internal static class ResourceReplacer
    {
        /// <summary>BepInEx/plugins 下的资源根目录名。</summary>
        internal const string ResourceRootName = "AIC_NoMosaic_Resources";

        /// <summary>替换图缓存（key=资源关键字小写）。null 为负缓存（坏图不再反复读盘）。</summary>
        private static readonly Dictionary<string, Texture2D> _cache
            = new Dictionary<string, Texture2D>();

        /// <summary>按原纹理实例 ID 缓存解析结果（null=确认无替换），避免每次访问都做关键字扫描。</summary>
        private static readonly Dictionary<int, object> _replByTextureId
            = new Dictionary<int, object>();

        /// <summary>替换映射（关键字小写 → 绝对路径），启动与开关重开时重建。仅主线程读写，无锁。</summary>
        private static List<KeyValuePair<string, string>> _map
            = new List<KeyValuePair<string, string>>();

        private static ManualLogSource _log;
        private static volatile bool _enabled;
        private static volatile bool _dump;
        private static bool _warnedNoDump;
        private static bool _warnedRuntime;
        private static int _dumpCount;

        /// <summary>单次运行最多导出多少张原生纹理（避免首次排查把磁盘写满）。</summary>
        private const int MaxDumpFiles = 400;

        // XX.MImage 的私有字段（0.30 实测：Tx_ 纹理 / dispose_texture 释放标志）
        private static FieldInfo _mimageTx;
        private static FieldInfo _mimageDispose;

        internal static string ResourceRoot
        {
            get { return Path.Combine(Paths.PluginPath, ResourceRootName); }
        }

        internal static string ReplaceDir
        {
            get { return Path.Combine(ResourceRoot, "Replace"); }
        }

        internal static string DumpDir
        {
            get { return Path.Combine(ResourceRoot, "Dump"); }
        }

        // ---------- 生命周期 ----------

        internal static void Configure(bool enabled, bool dump, ManualLogSource log)
        {
            bool wasEnabled = _enabled;
            _enabled = enabled;
            _dump = dump;
            _log = log;
            if (enabled && !wasEnabled) RefreshMap();
        }

        /// <summary>挂载资源替换的全部钩子。每个钩子独立失败，单个缺失不影响其它层。</summary>
        internal static void Install(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            try { EnsureDirectories(); }
            catch (Exception ex) { log.LogWarning("资源替换目录初始化失败：" + ex.Message); }

            // ---- 1) 引擎加载层：非泛型 LoadAsset 重载 ----
            TryPatchLoadAsset(harmony, new[] { typeof(string) });
            TryPatchLoadAsset(harmony, new[] { typeof(string), typeof(Type) });

            // ---- 2) 引擎异步层：AssetBundleRequest.asset 读取 ----
            TryPatchRequestAsset(harmony);

            // ---- 3) 游戏包装层：XX.MImage(Texture) 构造 ----
            TryPatchMImageCtor(harmony);

            int hooked = harmony.GetPatchedMethods()
                .Count(m => m != null && m.DeclaringType != null);
            log.LogInfo("资源替换就绪（Harmony 方法总数 " + hooked + "），目录：" + ReplaceDir +
                (_map.Count > 0 ? "（" + _map.Count + " 张替换图待命）" : "（当前无替换图）"));
        }

        /// <summary>重扫替换目录，重建关键字映射（按序稳定，Contains 命中第一项）。</summary>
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
            _replByTextureId.Clear();   // 映射变化后重新解析
            if (_log != null && map.Count > 0)
                _log.LogInfo("资源替换待命：" + map.Count + " 张替换图（" + ReplaceDir + "）");
        }

        private static void EnsureDirectories()
        {
            if (Directory.Exists(DumpDir) == false) Directory.CreateDirectory(DumpDir);
            if (Directory.Exists(ReplaceDir) == false)
            {
                Directory.CreateDirectory(ReplaceDir);
                try
                {
                    File.WriteAllText(Path.Combine(ReplaceDir, "README.txt"),
                        "把要替换的 PNG 放进本目录，文件名（去掉扩展名）= 资源关键字。\r\n" +
                        "游戏加载的纹理名字包含该关键字（不区分大小写子串匹配）即被替换；删除图片即还原原生资源。\r\n\r\n" +
                        "不知道资源名？（两种方式）\r\n" +
                        "1. 在插件配置 BepInEx/config/me.dawnlc.aic.nomosaic.cfg 里把" +
                        " ResourceReplace.DumpLoadedTextures 设为 true 后启动游戏，\r\n" +
                        "   加载过的原生贴图会导出到上级 Dump/ 目录，文件名即资源名；确认后请关闭该开关。\r\n" +
                        "2. 用 BepInEx 日志（LogOutput.log）搜索本插件的资源替换命中记录。\r\n\r\n" +
                        "注意：替换发生在资源进内存时，开关切换只影响之后加载的资源，\r\n" +
                        "已显示中的资源需重新加载（重进场景/重启游戏）才会还原。");
                }
                catch { }
            }
        }

        // ---------- Harmony Postfix：引擎加载层 ----------

        /// <summary>LoadAsset(string) / LoadAsset(string, Type) 的 Postfix。</summary>
        internal static void AssetPostfix(string name, ref UnityEngine.Object __result)
        {
            if (_enabled == false || string.IsNullOrEmpty(name) || __result == null) return;
            try
            {
                if (_dump) DumpMaybe(name, __result);
                TryReplaceObject(name, ref __result);
            }
            catch (Exception ex)
            {
                WarnRuntimeOnce(name, ex);
            }
        }

        /// <summary>AssetBundleRequest.asset（异步加载取资产）的 Postfix。</summary>
        internal static void RequestAssetPostfix(ref UnityEngine.Object __result)
        {
            if (_enabled == false || __result == null) return;
            try
            {
                TryReplaceObject(__result.name, ref __result);
            }
            catch (Exception ex)
            {
                WarnRuntimeOnce("AssetBundleRequest.asset", ex);
            }
        }

        /// <summary>
        /// 引擎层对象替换：Texture2D 直接换成替换图；Sprite 则用替换图重建并沿用原
        /// pivot / pixelsPerUnit（替换图分辨率不同时按比例校正，世界尺寸与锚点不变）。
        /// </summary>
        private static void TryReplaceObject(string name, ref UnityEngine.Object result)
        {
            if (string.IsNullOrEmpty(name) || result == null) return;

            Sprite old = result as Sprite;
            if (old != null)
            {
                Texture2D replForSprite = LoadByKeyword(name);
                if (replForSprite == null) return;
                float scale = (old.rect.width > 0f) ? replForSprite.width / old.rect.width : 1f;
                Sprite sp = Sprite.Create(replForSprite,
                    new Rect(0f, 0f, replForSprite.width, replForSprite.height),
                    old.pivot * scale,
                    old.pixelsPerUnit * scale);
                sp.name = name;
                result = sp;
                LogReplace(name);
                return;
            }

            Texture2D repl = ResolveReplacement(result as Texture);
            if (repl != null && !ReferenceEquals(result, repl))
            {
                result = repl;
                LogReplace(name);
            }
        }

        /// <summary>XX.MImage(Texture) 构造器 Postfix：把包装对象持有的纹理换成替换图。</summary>
        internal static void MImageCtorPostfix(object __instance)
        {
            if (_enabled == false || __instance == null || _mimageTx == null) return;
            try
            {
                Texture src = _mimageTx.GetValue(__instance) as Texture;
                Texture2D repl = ResolveReplacement(src);
                if (repl == null) return;
                if (_dump && string.IsNullOrEmpty(src.name) == false) DumpMaybe(src.name, src);

                _mimageTx.SetValue(__instance, repl);
                // 替换图是全局缓存、多实例共享，绝不能让某个 MImage.Dispose 把它 Destroy；
                // 原纹理归 AssetBundle 所有，不会因为这里改标志而泄漏。
                if (_mimageDispose != null) _mimageDispose.SetValue(__instance, false);
                LogReplace(src.name);
            }
            catch (Exception ex)
            {
                WarnRuntimeOnce("XX.MImage", ex);
            }
        }

        // ---------- 替换解析 ----------

        /// <summary>按关键字命中替换图（名字子串匹配，忽略大小写）。</summary>
        private static Texture2D LoadByKeyword(string resourceName)
        {
            if (_enabled == false || string.IsNullOrEmpty(resourceName)) return null;
            List<KeyValuePair<string, string>> map = _map;
            if (map.Count == 0) return null;

            string lower = resourceName.ToLowerInvariant();
            for (int i = 0; i < map.Count; i++)
            {
                if (lower.Contains(map[i].Key) == false) continue;
                Texture2D tex = LoadCustom(map[i].Value, map[i].Key);
                if (tex != null) return tex;
            }
            return null;
        }

        /// <summary>按纹理实例缓存解析结果（同一纹理被反复访问时不再做关键字扫描）。</summary>
        private static Texture2D ResolveReplacement(Texture source)
        {
            if (_enabled == false || source == null) return null;

            int id = source.GetInstanceID();
            object cached;
            if (_replByTextureId.TryGetValue(id, out cached))
            {
                if (cached == null) return null;                       // 负缓存：确认无替换
                Texture cachedTex = cached as Texture;
                // 使用 Unity 重载的 == 判断假 null：对象已被销毁则丢弃缓存重算
                if (cachedTex != null) return cachedTex as Texture2D;
                _replByTextureId.Remove(id);
            }

            Texture2D repl = LoadByKeyword(source.name);
            _replByTextureId[id] = repl;
            return repl;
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
            _cache[cacheKey] = null;
            return null;
        }

        /// <summary>命中记录：前若干条按 Info 落日志（用户可直接在 LogOutput.log 里确认替换生效），之后转 Debug。</summary>
        private static void LogReplace(string name)
        {
            if (_log == null) return;
            if (_hitNames.Add(name) && _hitNames.Count <= 40)
            {
                _log.LogInfo("资源替换命中：" + name);
                if (_hitNames.Count == 40) _log.LogInfo("资源替换命中过多，后续命中改记 Debug 级别。");
            }
            else
            {
                _log.LogDebug("资源替换命中：" + name);
            }
        }

        private static readonly HashSet<string> _hitNames = new HashSet<string>();

        private static void WarnRuntimeOnce(string where, Exception ex)
        {
            if (_log != null && _warnedRuntime == false)
            {
                _warnedRuntime = true;
                _log.LogWarning("资源替换处理异常（同类问题此轮不再重复报告）：" + where + "（" + ex.Message + "）");
            }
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

                if (_dumpCount >= MaxDumpFiles) return;   // 防止首次开启时把磁盘刷满
                string path = Path.Combine(DumpDir, SanitizeFileName(name) + ".png");
                if (File.Exists(path)) return;
                _dumpCount++;

                byte[] png = CaptureToPng(src, rect);
                if (png != null && png.Length > 0) File.WriteAllBytes(path, png);
            }
            catch (Exception ex)
            {
                if (_warnedNoDump == false && _log != null)
                {
                    _warnedNoDump = true;
                    _log.LogWarning("部分资源无法导出（如运行时合成纹理），示例：" + name + "（" + ex.Message + "）");
                }
            }
        }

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

        // ---------- 钩子安装 ----------

        /// <summary>
        /// 精确定位 LoadAsset 非泛型重载（引擎泛型 LoadAsset&lt;T&gt; 内部会调用
        /// 非泛型 (string, Type) 版本，所以只挂非泛型即可覆盖泛型调用链）。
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
                    if (ps[p].ParameterType != paramTypes[p]) { match = false; break; }
                if (match) return m;
            }
            return null;
        }

        private static void TryPatchLoadAsset(Harmony harmony, Type[] parameters)
        {
            MethodBase target = FindLoadAsset(parameters);
            if (target == null)
            {
                HookBootstrap.RecordFail("AssetBundle.LoadAsset(" +
                    string.Join(",", parameters.Select(p => p.Name)) + ") 非泛型重载未找到", null);
                return;
            }
            try
            {
                harmony.Patch(target, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(ResourceReplacer), nameof(AssetPostfix))));
                HookBootstrap.RecordOk("资源加载 " + HookBootstrap.Describe(target));
            }
            catch (Exception ex)
            {
                HookBootstrap.RecordFail("资源加载 " + HookBootstrap.Describe(target) + " 挂载失败：" + ex.Message, ex);
            }
        }

        private static void TryPatchRequestAsset(Harmony harmony)
        {
            PropertyInfo prop = typeof(AssetBundleRequest).GetProperty("asset",
                BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getter = prop == null ? null : prop.GetGetMethod();
            if (getter == null)
            {
                HookBootstrap.RecordFail("AssetBundleRequest.asset getter 未找到", null);
                return;
            }
            try
            {
                harmony.Patch(getter, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(ResourceReplacer), nameof(RequestAssetPostfix))));
                HookBootstrap.RecordOk("异步资产 " + HookBootstrap.Describe(getter));
            }
            catch (Exception ex)
            {
                HookBootstrap.RecordFail("异步资产 " + HookBootstrap.Describe(getter) + " 挂载失败：" + ex.Message, ex);
            }
        }

        private static void TryPatchMImageCtor(Harmony harmony)
        {
            Type type = TargetResolver.FindType("XX.MImage", "MImage");
            if (type == null)
            {
                HookBootstrap.RecordFail("XX.MImage 类型未找到（该版本可能未使用纹理包装层）", null);
                return;
            }

            ConstructorInfo ctor = AccessTools.Constructor(type, new[] { typeof(Texture) });
            if (ctor == null)
                ctor = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(c => c.GetParameters().Length == 1 &&
                                         c.GetParameters()[0].ParameterType == typeof(Texture));
            _mimageTx = AccessTools.Field(type, "Tx_");
            _mimageDispose = AccessTools.Field(type, "dispose_texture");

            if (ctor == null || _mimageTx == null)
            {
                HookBootstrap.RecordFail("XX.MImage(Texture) 构造器或 Tx_ 字段未找到", null);
                return;
            }

            try
            {
                harmony.Patch(ctor, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(ResourceReplacer), nameof(MImageCtorPostfix))));
                HookBootstrap.RecordOk("纹理包装 " + HookBootstrap.Describe(ctor));
            }
            catch (Exception ex)
            {
                HookBootstrap.RecordFail("纹理包装 " + HookBootstrap.Describe(ctor) + " 挂载失败：" + ex.Message, ex);
            }
        }

        /// <summary>
        /// 引擎跨版本桥（反射双通道）：优先 Unity 2017+ 的静态 ImageConversion API，
        /// 不可用时回落到各版本都在的 Texture2D 实例 legacy 方法。
        /// </summary>
        private static class ImageApi
        {
            private static MethodInfo _loadImage, _encodePng;
            private static bool _resolved;

            private static Type FindEngineType(string nsCls, string module)
            {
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
                catch { return false; }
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
                catch { return null; }
            }
        }
    }
}
