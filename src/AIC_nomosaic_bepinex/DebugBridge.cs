using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// 本地调试文件桥（默认关闭，只在 BepInEx/config 里显式开启时启动）。
    ///
    /// 目的：不靠截图/鼠标自动化，直接读游戏内部状态、调用游戏方法、求值反射表达式，
    /// 用来定位"设置界面渲染崩溃"这类只能看运行期状态的问题。
    ///
    /// 安全边界：不开端口、不起线程，全部在 Unity 主线程执行（配置默认 false）。
    ///
    /// 协议：文件桥。每 10 帧读一次 AIC_debug_cmd.txt（读后即删），逐行执行后把结果
    /// 写进 AIC_debug_out.txt，以单独一行 "##END##" 结束；AIC_debug_state.txt 是心跳。
    /// 命令参考见 docs/DEBUG.md。
    /// </summary>
    internal static class DebugBridge
    {
        private static ManualLogSource _log;
        private static bool _enabled;
        private static string _cmdPath;
        private static string _outPath;
        private static string _statePath;
        private static int _execCount;
        internal static bool Verbose;
        private static string _waitPath;
        private static bool _waitingCfg;
        private static float _waitDeadline;
        private static readonly Dictionary<string, object> Handles = new Dictionary<string, object>();

        internal static bool IsRunning { get { return _enabled; } }

        /// <summary>
        /// 挂在独立 DontDestroyOnLoad 对象上的主线程泵：不依赖 BepInEx 插件对象的生命周期
        /// （插件对象可能随场景切换被销毁，但 Harmony 补丁仍在，RPC 必须继续可用）。
        /// </summary>
        internal sealed class PumpBehaviour : MonoBehaviour
        {
            private void Update()
            {
                Pump();
            }

            private void OnApplicationQuit()
            {
                Stop();
            }
        }

        internal static void Start(ConfigFile cfg, ManualLogSource log)
        {
            _log = log;
            if (cfg == null) return;

            ConfigEntry<bool> verboseEntry = cfg.Bind("Debug", "Verbose", false,
                "排查用：打印设置界面注入/行构建等详细日志。普通玩家请保持关闭。");
            Verbose = verboseEntry.Value;

            ConfigEntry<bool> enabled = cfg.Bind("Debug", "EnableFileBridge", false,
                "调试用文件桥（BepInEx/AIC_debug_cmd.txt -> AIC_debug_out.txt）。不用网络、不起线程；" +
                "开启后可在不依赖截图的情况下读取/调用游戏内部状态。普通玩家请保持关闭。");
            if (!enabled.Value) return;

            try
            {
                string root = global::BepInEx.Paths.BepInExRootPath;
                _cmdPath = Path.Combine(root, "AIC_debug_cmd.txt");
                _outPath = Path.Combine(root, "AIC_debug_out.txt");
                _statePath = Path.Combine(root, "AIC_debug_state.txt");
                _waitPath = Path.Combine(root, "AIC_debug_wait.txt");
                _enabled = true;

                GameObject go = new GameObject("AIC_NoMosaic_DebugPump");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                go.AddComponent<PumpBehaviour>();

                File.WriteAllText(_statePath, "ready\nplugin=" + NoMosaicPlugin.PluginVersion + "\n");
                log.LogInfo("调试文件桥已启动：" + _cmdPath);
            }
            catch (Exception ex)
            {
                log.LogWarning("调试文件桥启动失败：" + ex.Message);
                _enabled = false;
            }
        }

        internal static void Stop()
        {
            _enabled = false;
        }

        /// <summary>Unity 主线程泵：每 N 帧看一次命令文件，执行后写回结果文件。</summary>
        internal static void Pump()
        {
            if (!_enabled || _log == null) return;
            if (Time.frameCount % 10 != 0) return;

            if (_waitingCfg) TryCompleteWait();

            try
            {
                if (!File.Exists(_cmdPath)) return;

                string[] lines;
                try { lines = File.ReadAllLines(_cmdPath); }
                catch { return; }
                try { File.Delete(_cmdPath); }
                catch { }

                StringBuilder o = new StringBuilder();
                o.AppendLine("frame=" + Time.frameCount + " time=" + Time.realtimeSinceStartup.ToString("F2", CultureInfo.InvariantCulture));
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (string.IsNullOrEmpty(line)) continue;
                    o.AppendLine(">>> " + line);
                    try { Execute(line, o); }
                    catch (Exception ex) { AppendException(o, ex); }
                }
                o.AppendLine("##END##");
                _execCount++;
                File.WriteAllText(_outPath, o.ToString());
                File.WriteAllText(_statePath, "ready\nexec=" + _execCount + "\nframe=" + Time.frameCount + "\n");
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(_outPath, "#ERR " + ex.Message + "\n##END##\n"); } catch { }
            }
        }

        internal static void SetHandle(string name, object value)
        {
            lock (Handles) Handles[name] = value;
        }

        internal static object GetHandle(string name)
        {
            lock (Handles)
            {
                object v;
                return Handles.TryGetValue(name, out v) ? v : null;
            }
        }

        // ============================ 命令分发 ============================

        private static void Execute(string line, StringBuilder o)
        {
            string cmd, rest;
            SplitCommand(line, out cmd, out rest);
            switch (cmd.ToUpperInvariant())
            {
                case "HELP":
                    o.AppendLine("HELP | PING | STATE | HANDLES | FRAME | LOG <text>");
                    o.AppendLine("TYPES <substr> [limit] | MEMBERS <TypeFullName> | FIND <TypeName>");
                    o.AppendLine("GET <expr> | SET <expr> = <expr> | DUMP <expr> | HANDLE <name> <expr>");
                    o.AppendLine("UI.STATE | UI.ENTRIES <categ> | UI.BUILD <categ> | UI.CLICK <key> | UI.OPEN [@obj] <state>");
                    o.AppendLine("SHOT <绝对路径> | SHOT.FILE <绝对路径>   （截图走游戏自身渲染，不依赖窗口位置）");
                    o.AppendLine("UI.CFG  自动找标题控制器并打开游戏设置界面");
                    o.AppendLine("FAMS  列出所有语言家族与该行文案的注册情况");
                    o.AppendLine("UI.SET <key> <值>  走控件自身 setValueAndCallFunc（等同玩家操作，含重绘）");
                    o.AppendLine("表达式：@handle、TypeFullName、@h.field、@h.method(arg)、静态 Type.Member、数组[i]");
                    break;
                case "PING":
                    o.AppendLine("pong " + NoMosaicPlugin.PluginName + " " + NoMosaicPlugin.PluginVersion);
                    break;
                case "FRAME":
                    o.AppendLine("frame=" + Time.frameCount + " time=" + Time.realtimeSinceStartup.ToString("F2", CultureInfo.InvariantCulture));
                    break;
                case "LOG":
                    if (_log != null) _log.LogInfo("[debug-rpc] " + rest);
                    o.AppendLine("ok");
                    break;
                case "STATE":
                    DumpState(o);
                    break;
                case "HANDLES":
                    lock (Handles)
                    {
                        foreach (KeyValuePair<string, object> kv in Handles)
                            o.AppendLine("@" + kv.Key + " = " + Describe(kv.Value));
                    }
                    break;
                case "HANDLE":
                {
                    int nameEnd = rest.IndexOf(' ');
                    if (nameEnd <= 0) { o.AppendLine("#ERR 用法: HANDLE <name> <expr>"); break; }
                    string name = rest.Substring(0, nameEnd).TrimStart('@');
                    string expr = rest.Substring(nameEnd + 1);
                    string herr;
                    Expr.Value hv = Expr.Eval(expr, out herr);
                    if (herr != null) { o.AppendLine("#ERR " + herr); break; }
                    SetHandle(name, hv.Obj);
                    o.AppendLine("@" + name + " = " + Describe(hv.Obj));
                    break;
                }
                case "TYPES":
                    DumpTypes(o, rest);
                    break;
                case "MEMBERS":
                    DumpMembers(o, rest.Trim());
                    break;
                case "FIND":
                    DumpUnityObjects(o, rest.Trim());
                    break;
                case "GET":
                case "CALL":
                {
                    string err;
                    Expr.Value v = Expr.Eval(rest, out err);
                    o.AppendLine(err != null ? "#ERR " + err : Describe(v.Obj));
                    break;
                }
                case "SET":
                {
                    int eq = rest.IndexOf(" = ", StringComparison.Ordinal);
                    if (eq < 0) { o.AppendLine("#ERR 用法: SET <expr> = <expr>"); break; }
                    string err;
                    string msg = Expr.Assign(rest.Substring(0, eq), rest.Substring(eq + 3), out err);
                    o.AppendLine(err != null ? "#ERR " + err : msg);
                    break;
                }
                case "DUMP":
                {
                    string err;
                    Expr.Value v = Expr.Eval(rest, out err);
                    if (err != null) { o.AppendLine("#ERR " + err); break; }
                    DumpValue(o, v, rest, 2);
                    break;
                }
                case "UI.STATE":
                    DumpUiState(o);
                    break;
                case "UI.ENTRIES":
                    DumpUiEntries(o, rest.Trim());
                    break;
                case "UI.BUILD":
                    UiBuild(o, rest.Trim());
                    break;
                case "UI.OPEN":
                    UiOpen(o, rest.Trim());
                    break;
                case "UI.CFG":
                    UiOpenCfg(o);
                    break;
                case "UI.TAB":
                {
                    object ui = GetHandle("uicfg");
                    if (ui == null) { o.AppendLine("#ERR 还没有 UiCFG 实例（设置页没打开过？）"); break; }
                    if (string.IsNullOrEmpty(rest))
                    {
                        FieldInfo fk = null;
                        for (Type t = ui.GetType(); t != null && fk == null; t = t.BaseType)
                            fk = t.GetField("Atab_keys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                        string[] ks = fk == null ? null : fk.GetValue(ui) as string[];
                        o.AppendLine("Atab_keys=" + (ks == null ? "null" : string.Join(",", ks)));
                        o.AppendLine("用法: UI.TAB aic 打开插件设置页 / UI.TAB back 返回");
                        break;
                    }
                    string tabKey = rest.Trim();
                    if (tabKey == "aic" || tabKey == "aiccfg")
                    {
                        SettingsUi.DebugOpenPage(ui);
                        o.AppendLine("ok 打开插件设置页");
                    }
                    else if (tabKey == "back")
                    {
                        SettingsUi.DebugBackPage();
                        o.AppendLine("ok 返回 general 页");
                    }
                    else
                    {
                        o.AppendLine("#ERR 未知页签 " + tabKey + "（只支持 aic / back）");
                    }
                    break;
                }
                case "UI.SET":
                {
                    int gap = rest.IndexOf(' ');
                    if (gap <= 0) { o.AppendLine("#ERR 用法: UI.SET <key> <值>"); break; }
                    string rowKey = rest.Substring(0, gap).Trim();
                    float rowValue;
                    if (!float.TryParse(rest.Substring(gap + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rowValue))
                    {
                        o.AppendLine("#ERR 值不是数字");
                        break;
                    }

                    Type meterType = null;
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        meterType = asm.GetType("XX.aBtnMeter");
                        if (meterType != null) break;
                    }
                    if (meterType == null) { o.AppendLine("#ERR 找不到 XX.aBtnMeter"); break; }

                    FieldInfo fTitle = meterType.GetField("title", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo setAndCall = meterType.GetMethod("setValueAndCallFunc", new[] { typeof(float), typeof(bool) });
                    if (setAndCall == null) { o.AppendLine("#ERR 找不到 setValueAndCallFunc"); break; }

                    object target = null;
                    Type[] searchTypes = { meterType };
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type nt = asm.GetType("nel.aBtnMeterNel");
                        if (nt != null) { searchTypes = new[] { meterType, nt }; break; }
                    }
                    for (int ti = 0; ti < searchTypes.Length && target == null; ti++)
                    {
                        UnityEngine.Object[] meters = Resources.FindObjectsOfTypeAll(searchTypes[ti]);
                        for (int i = 0; i < meters.Length; i++)
                        {
                            object m = meters[i];
                            if (m == null) continue;
                            if (fTitle != null && (fTitle.GetValue(m) as string) == rowKey) { target = m; break; }
                        }
                    }
                    if (target == null) { o.AppendLine("#ERR 没找到行控件 " + rowKey + "（设置页是否已打开？）"); break; }

                    object ret = setAndCall.Invoke(target, new object[] { rowValue, true });
                    o.AppendLine("ok " + rowKey + " -> " + rowValue.ToString(CultureInfo.InvariantCulture) + " ret=" + Describe(ret));
                    break;
                }
                case "WAIT.CFG":
                {
                    double ms = 180000;
                    if (rest.Trim().Length > 0) double.TryParse(rest.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out ms);
                    _waitDeadline = Time.realtimeSinceStartup + (float)(ms / 1000.0);
                    _waitingCfg = true;
                    try { if (File.Exists(_waitPath)) File.Delete(_waitPath); } catch { }
                    o.AppendLine("waiting cfg up to " + ms + "ms -> " + _waitPath);
                    break;
                }
                case "FAMS":
                {
                    Type tx = null;
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        tx = asm.GetType("XX.TX");
                        if (tx != null) break;
                    }
                    if (tx == null) { o.AppendLine("#ERR 找不到 XX.TX"); break; }
                    MethodInfo all = tx.GetMethod("getWholeTextFamilyObject",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                    if (all == null) { o.AppendLine("#ERR 找不到 getWholeTextFamilyObject"); break; }
                    object dict = all.Invoke(null, null);
                    Type dictType = dict.GetType();
                    System.Reflection.PropertyInfo keysProp = dictType.GetProperty("Keys");
                    MethodInfo getItem = dictType.GetMethod("get_Item", new[] { typeof(string) });
                    if (keysProp == null || getItem == null) { o.AppendLine("#ERR BDic 结构不符"); break; }
                    System.Collections.IEnumerable keys = keysProp.GetValue(dict, null) as System.Collections.IEnumerable;
                    if (keys == null) { o.AppendLine("#ERR 无 Keys"); break; }
                    MethodInfo famGet = null;
                    foreach (object k in keys)
                    {
                        string kk = k as string;
                        object fam = getItem.Invoke(dict, new object[] { kk });
                        if (fam == null) continue;
                        Type ft = fam.GetType();
                        if (famGet == null) famGet = ft.GetMethod("Get", new[] { typeof(string) });
                        string registered = "";
                        if (famGet != null)
                        {
                            object txo = famGet.Invoke(fam, new object[] { "Config_aic_no_mosaic" });
                            if (txo != null)
                            {
                                MethodInfo getText = txo.GetType().GetMethod("Get", Type.EmptyTypes);
                                if (getText == null) getText = txo.GetType().GetMethod("get_text", Type.EmptyTypes);
                                if (getText != null) registered = SafeToString(getText.Invoke(txo, null));
                            }
                        }
                        FieldInfo fSimple = ft.GetField("simple_name", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo fFull = ft.GetField("full_name_", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo fEn = ft.GetField("is_english", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo fDef = ft.GetField("is_default", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        o.AppendLine(kk + " | simple=" + (fSimple == null ? "?" : SafeToString(fSimple.GetValue(fam))) +
                            " | full=" + (fFull == null ? "?" : SafeToString(fFull.GetValue(fam))) +
                            " | is_en=" + (fEn == null ? "?" : SafeToString(fEn.GetValue(fam))) +
                            " | is_def=" + (fDef == null ? "?" : SafeToString(fDef.GetValue(fam))) +
                            " | " + SettingsUi.DebugFamilyLine(fam, "aic_no_mosaic") +
                            " | registered=" + registered);
                    }
                    break;
                }
                case "SHOT":
                {
                    string path = rest.Trim();
                    if (path.Length == 0) path = Path.Combine(Path.GetTempPath(), "aic_shot.png");
                    try
                    {
                        MethodInfo api = null;
                        Type sc = typeof(Camera).Assembly.GetType("UnityEngine.ScreenCapture");
                        if (sc == null)
                        {
                            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                            {
                                sc = asm.GetType("UnityEngine.ScreenCapture");
                                if (sc != null) break;
                            }
                        }
                        if (sc != null) api = sc.GetMethod("CaptureScreenshot", new[] { typeof(string) });
                        if (api == null) { o.AppendLine("#ERR 没有可用的 ScreenCapture.CaptureScreenshot"); break; }
                        api.Invoke(null, new object[] { path });
                        o.AppendLine("ok queued=" + path + " via=" + api.DeclaringType.Name + "." + api.Name +
                            " screen=" + Screen.width + "x" + Screen.height);
                    }
                    catch (Exception ex)
                    {
                        Exception inner = ex;
                        while (inner is TargetInvocationException && inner.InnerException != null) inner = inner.InnerException;
                        o.AppendLine("#ERR " + inner.GetType().FullName + ": " + inner.Message);
                        o.AppendLine(SafeToString(inner.StackTrace));
                    }
                    break;
                }
                case "SHOT.FILE":
                {
                    string path = rest.Trim();
                    if (path.Length == 0) { o.AppendLine("#ERR 用法: SHOT.FILE <path>"); break; }
                    if (File.Exists(path))
                    {
                        FileInfo fi = new FileInfo(path);
                        o.AppendLine("exists bytes=" + fi.Length + " mtime=" + fi.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture));
                    }
                    else o.AppendLine("missing " + path);
                    break;
                }
                case "UI.CLICK":
                    UiClick(o, rest.Trim());
                    break;
                case "UI.CREATE":
                    UiCreate(o, rest.Trim());
                    break;
                default:
                    o.AppendLine("#ERR 未知命令: " + cmd + "（HELP 查看）");
                    break;
            }
        }

        private static void AppendException(StringBuilder o, Exception ex)
        {
            for (int depth = 0; ex != null && depth < 4; depth++)
            {
                o.AppendLine("#ERR " + ex.GetType().Name + ": " + ex.Message);
                if (ex is TargetInvocationException && ex.InnerException != null)
                {
                    ex = ex.InnerException;
                    continue;
                }
                break;
            }
            o.AppendLine(ex == null ? "" : ex.StackTrace);
        }

        private static void SplitCommand(string line, out string cmd, out string rest)
        {
            int sp = line.IndexOf(' ');
            if (sp < 0) { cmd = line; rest = ""; }
            else { cmd = line.Substring(0, sp); rest = line.Substring(sp + 1).Trim(); }
        }

        // ============================ 状态输出 ============================

        private static void DumpState(StringBuilder o)
        {
            o.AppendLine("plugin=" + NoMosaicPlugin.PluginName + " " + NoMosaicPlugin.PluginVersion);
            o.AppendLine("unity=" + Application.unityVersion + " scene=" +
                UnityEngine.SceneManagement.SceneManager.GetActiveScene().name +
                " frame=" + Time.frameCount);
            NoMosaicPlugin p = NoMosaicPlugin.Instance;
            if (p != null)
            {
                o.AppendLine("cfg.Enabled=" + p.Enabled.Value);
                o.AppendLine("cfg.ReplaceEnabled=" + p.ReplaceEnabled.Value);
                o.AppendLine("cfg.ReplaceDump=" + p.ReplaceDump.Value);
            }
            o.AppendLine("harmony.patched=" + (HookBootstrap.Harmony == null ? "?" : HookBootstrap.Harmony.GetPatchedMethods().Count().ToString()));
            lock (Handles)
            {
                foreach (KeyValuePair<string, object> kv in Handles)
                    o.AppendLine("@" + kv.Key + " = " + Describe(kv.Value));
            }
        }

        private static void DumpTypes(StringBuilder o, string rest)
        {
            string[] parts = rest.Split(new[] { ' ' }, 2);
            string needle = parts[0];
            int limit = 200;
            if (parts.Length > 1) int.TryParse(parts[1], out limit);
            int n = 0;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types; } catch { continue; }
                foreach (Type t in types)
                {
                    if (t == null) continue;
                    if (t.FullName == null) continue;
                    if (t.FullName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    o.AppendLine(t.FullName + "  [" + asm.GetName().Name + "]");
                    if (++n >= limit) { o.AppendLine("... (截断)"); return; }
                }
            }
            o.AppendLine("count=" + n);
        }

        private static void DumpMembers(StringBuilder o, string name)
        {
            Type t = Expr.ResolveType(name);
            if (t == null) { o.AppendLine("#ERR 类型未找到: " + name); return; }
            o.AppendLine("TYPE " + t.FullName + " base=" + (t.BaseType == null ? "-" : t.BaseType.FullName));
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                o.AppendLine("  field " + (f.IsStatic ? "static " : "") + f.FieldType.Name + " " + f.Name);
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                o.AppendLine("  prop " + p.PropertyType.Name + " " + p.Name + " get=" + (p.GetGetMethod(true) != null) + " set=" + (p.GetSetMethod(true) != null));
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                o.AppendLine("  method " + (m.IsStatic ? "static " : "") + m.ReturnType.Name + " " + m.Name +
                    "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), x => x.ParameterType.Name + " " + x.Name)) + ")");
            foreach (Type nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                o.AppendLine("  nested " + nt.Name);
        }

        private static void DumpUnityObjects(StringBuilder o, string name)
        {
            Type t = Expr.ResolveType(name);
            if (t == null) { o.AppendLine("#ERR 类型未找到: " + name); return; }
            UnityEngine.Object[] objs = Resources.FindObjectsOfTypeAll(t);
            o.AppendLine("count=" + objs.Length);
            int bound = 0;
            for (int i = 0; i < objs.Length && i < 200; i++)
            {
                UnityEngine.Object uo = objs[i];
                if (uo == null) continue;
                GameObject go = uo as GameObject;
                Component c = uo as Component;
                if (go == null && c != null) go = c.gameObject;
                string handle = "obj" + bound;
                SetHandle(handle, uo);
                bound++;
                o.AppendLine("  @" + handle + " id=" + uo.GetInstanceID() + " type=" + uo.GetType().FullName + " " +
                    (go != null ? PathOf(go) : uo.name) + " active=" + (go != null ? go.activeInHierarchy.ToString() : "?"));
            }
        }

        private static string PathOf(GameObject go)
        {
            string path = go.name;
            Transform tr = go.transform.parent;
            int depth = 0;
            while (tr != null && depth < 8) { path = tr.name + "/" + path; tr = tr.parent; depth++; }
            return path;
        }

        private static void DumpValue(StringBuilder o, Expr.Value v, string expr, int depth)
        {
            if (v == null || (v.Obj == null && v.Static == null)) { o.AppendLine("null"); return; }
            o.AppendLine(expr + " => " + Describe(v));
            object obj = v.Obj;
            if (obj == null || depth <= 0) return;

            Type t = obj.GetType();
            o.AppendLine("  type=" + t.FullName);
            if (obj is IList)
            {
                IList list = (IList)obj;
                o.AppendLine("  count=" + list.Count);
                for (int i = 0; i < list.Count && i < 60; i++)
                    o.AppendLine("  [" + i + "] " + Describe(list[i]));
                return;
            }
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object val;
                try { val = f.GetValue(obj); } catch { continue; }
                o.AppendLine("  ." + f.Name + " = " + Describe(val));
            }
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (p.GetIndexParameters().Length != 0) continue;
                object val;
                try { val = p.GetValue(obj, null); } catch { continue; }
                o.AppendLine("  ." + p.Name + " = " + Describe(val));
            }
        }

        private static string Describe(object v)
        {
            if (v == null) return "null";
            Type t = v as Type;
            if (t != null) return "type:" + t.FullName;
            string s = v as string;
            if (s != null) return "\"" + s + "\"";
            UnityEngine.Object uo = v as UnityEngine.Object;
            if (uo != null) return (uo == null ? "<destroyed " + v.GetType().Name + ">" : uo.GetType().Name + "(" + uo.name + ",id=" + uo.GetInstanceID() + ")");
            IList list = v as IList;
            if (list != null && !(v is string))
            {
                StringBuilder sb = new StringBuilder("[");
                for (int i = 0; i < list.Count && i < 12; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(Describe(list[i]));
                }
                if (list.Count > 12) sb.Append(", ...");
                sb.Append("] count=" + list.Count);
                return sb.ToString();
            }
            return v.GetType().Name + "{" + SafeToString(v) + "}";
        }

        private static string SafeToString(object v)
        {
            try { return v.ToString(); } catch { return "<ToString threw>"; }
        }

        // ============================ UI 相关 ============================

        private static object Ui()
        {
            return GetHandle("uicfg");
        }

        private static void DumpUiState(StringBuilder o)
        {
            object ui = Ui();
            if (ui == null) { o.AppendLine("#ERR 还没有 UiCFG 实例（请在游戏里打开一次设置界面）"); return; }
            Type t = ui.GetType();
            o.AppendLine("UiCFG " + Describe(ui));
            foreach (string f in new[] { "state", "is_title", "use_keycon", "show_difficulty", "enable_fullscreen" })
            {
                FieldInfo fi = t.GetField(f, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi != null) o.AppendLine("  ." + f + " = " + Describe(fi.GetValue(ui)));
            }
            FieldInfo fTabs = t.GetField("ATabCateg", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo fEntries = t.GetField("AAEntry", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Array tabs = fTabs == null ? null : fTabs.GetValue(ui) as Array;
            Array entries = fEntries == null ? null : fEntries.GetValue(ui) as Array;
            o.AppendLine("  tabs=" + (tabs == null ? "?" : tabs.Length.ToString()) +
                " entryGroups=" + (entries == null ? "?" : entries.Length.ToString()));
            if (entries != null)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    IList list = entries.GetValue(i) as IList;
                    o.AppendLine("  AAEntry[" + i + "] count=" + (list == null ? "null" : list.Count.ToString()));
                }
            }
            FieldInfo fCur = t.GetField("CurShowingTab", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fCur != null) o.AppendLine("  CurShowingTab = " + Describe(fCur.GetValue(ui)));
        }

        private static void DumpUiEntries(StringBuilder o, string categText)
        {
            object ui = Ui();
            if (ui == null) { o.AppendLine("#ERR 还没有 UiCFG 实例"); return; }
            int categ;
            if (!int.TryParse(categText, out categ)) { o.AppendLine("#ERR 用法: UI.ENTRIES <categ 数字>"); return; }
            Type t = ui.GetType();
            FieldInfo fEntries = t.GetField("AAEntry", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Array entries = (Array)fEntries.GetValue(ui);
            IList list = entries.GetValue(categ) as IList;
            if (list == null) { o.AppendLine("#ERR AAEntry[" + categ + "] = null"); return; }
            o.AppendLine("AAEntry[" + categ + "] count=" + list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                object e = list[i];
                if (e == null) { o.AppendLine("  [" + i + "] null"); continue; }
                Type et = e.GetType();
                FieldInfo fk = et.GetField("key");
                FieldInfo fp = et.GetField("p_tx_key");
                FieldInfo fb = et.GetField("checkbox_mode");
                FieldInfo fa = et.GetField("Adesc_keys");
                FieldInfo fmx = et.GetField("mx");
                FieldInfo fmn = et.GetField("mn");
                FieldInfo fvi = et.GetField("valintv");
                o.AppendLine("  [" + i + "] key=" + Describe(fk.GetValue(e)) +
                    " p_tx_key=" + Describe(fp.GetValue(e)) +
                    " checkbox=" + fb.GetValue(e) + " mx=" + fmx.GetValue(e) + " mn=" + fmn.GetValue(e) +
                    " valintv=" + fvi.GetValue(e) + " Adesc=" + Describe(fa.GetValue(e)));
            }
        }

        private static void UiBuild(StringBuilder o, string categText)
        {
            object ui = Ui();
            if (ui == null) { o.AppendLine("#ERR 还没有 UiCFG 实例"); return; }
            int categ;
            if (!int.TryParse(categText, out categ)) { o.AppendLine("#ERR 用法: UI.BUILD <categ 数字>"); return; }
            Type t = ui.GetType();
            FieldInfo fTabs = t.GetField("ATabCateg", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Array tabs = (Array)fTabs.GetValue(ui);
            object tab = tabs.GetValue(categ);
            Type categType = t.GetNestedType("CATEG", BindingFlags.Public | BindingFlags.NonPublic);
            object categValue = Enum.ToObject(categType, categ);
            MethodInfo m = t.GetMethod("createBoxDesignerContentMain", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (m == null) { o.AppendLine("#ERR createBoxDesignerContentMain 未找到"); return; }
            try
            {
                m.Invoke(ui, new[] { tab, categValue });
                o.AppendLine("ok createBoxDesignerContentMain(" + categ + ")");
            }
            catch (TargetInvocationException ex)
            {
                o.AppendLine("#ERR " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message);
                o.AppendLine(ex.InnerException.StackTrace);
            }
        }

        /// <summary>单独调用某个 CfgEntry.CreateTo，用来隔离"哪一行/哪一步炸"。</summary>
        private static void UiCreate(StringBuilder o, string arg)
        {
            object ui = Ui();
            if (ui == null) { o.AppendLine("#ERR 还没有 UiCFG 实例"); return; }
            string[] parts = arg.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int categ, index;
            if (parts.Length < 2 || !int.TryParse(parts[0], out categ) || !int.TryParse(parts[1], out index))
            {
                o.AppendLine("#ERR 用法: UI.CREATE <categ> <index>");
                return;
            }
            Type t = ui.GetType();
            Array tabs = (Array)t.GetField("ATabCateg", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(ui);
            Array groups = (Array)t.GetField("AAEntry", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(ui);
            IList list = groups.GetValue(categ) as IList;
            if (list == null || index < 0 || index >= list.Count) { o.AppendLine("#ERR 索引越界"); return; }
            object entry = list[index];
            object tab = tabs.GetValue(categ);
            object showDesc = t.GetField("FD_fnShowDesc", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(ui);
            object change = t.GetField("FD_fnChangeConfigValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(ui);
            MethodInfo m = entry.GetType().GetMethod("CreateTo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            o.AppendLine("calling " + entry.GetType().Name + ".CreateTo on " + Describe(entry));
            try
            {
                object meter = m.Invoke(entry, new object[] { ui, t.GetField("BxOut", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetValue(ui), tab, showDesc, change });
                o.AppendLine("ok => " + Describe(meter));
            }
            catch (TargetInvocationException ex)
            {
                AppendException(o, ex);
            }
        }

        private static void TryCompleteWait()
        {
            string message;
            bool ok;
            try { ok = TryOpenCfg(out message); }
            catch (Exception ex) { ok = false; message = ex.GetType().Name + ": " + ex.Message; }
            if (ok)
            {
                _waitingCfg = false;
                WriteWaitFile("ok " + message);
            }
            else if (Time.realtimeSinceStartup > _waitDeadline)
            {
                _waitingCfg = false;
                WriteWaitFile("#TIMEOUT " + message);
            }
        }

        private static void WriteWaitFile(string text)
        {
            try
            {
                if (_waitPath != null) File.WriteAllText(_waitPath, text + "\n##END##\n");
            }
            catch { }
        }

        private static void UiOpenCfg(StringBuilder o)
        {
            string message;
            bool ok;
            try { ok = TryOpenCfg(out message); }
            catch (Exception ex) { ok = false; message = ex.GetType().Name + ": " + ex.Message; }
            if (ok) o.AppendLine("ok " + message);
            else o.AppendLine("#ERR " + message);
        }

        /// <summary>标题控制器就绪（state == TOP）时打开游戏设置界面；未就绪返回 false，供 WAIT.CFG 轮询。</summary>
        private static bool TryOpenCfg(out string message)
        {
            message = "";
            object inst = GetHandle("title");
            if (inst == null)
            {
                Type t = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    t = asm.GetType("nel.title.SceneTitleTemp");
                    if (t != null) break;
                }
                if (t == null) { message = "找不到 nel.title.SceneTitleTemp 类型"; return false; }
                UnityEngine.Object[] objs = Resources.FindObjectsOfTypeAll(t);
                for (int i = 0; i < objs.Length; i++)
                {
                    if (objs[i] == null) continue;
                    GameObject go = objs[i] as GameObject;
                    Component c = objs[i] as Component;
                    if (go == null && c != null) go = c.gameObject;
                    if (go != null && !go.activeInHierarchy) continue;
                    SetHandle("title", objs[i]);
                    inst = objs[i];
                    break;
                }
                if (inst == null) { message = "标题控制器还没加载出来"; return false; }
            }

            Type it = inst.GetType();
            FieldInfo fState = it.GetField("state", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (fState != null)
            {
                object stateValue = fState.GetValue(inst);
                string stateName = stateValue == null ? "?" : stateValue.ToString();
                if (stateName != "TOP")
                {
                    message = "标题还在加载（state=" + stateName + "）";
                    return false;
                }
            }

            MethodInfo change = null;
            foreach (MethodInfo candidate in it.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (candidate.Name != "changeState") continue;
                ParameterInfo[] ps = candidate.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType.IsEnum) { change = candidate; break; }
            }
            if (change == null) { message = "找不到 changeState(enum)"; return false; }

            object arg = Enum.Parse(change.GetParameters()[0].ParameterType, "CONFIG", true);
            change.Invoke(inst, new object[] { arg });
            message = "changeState(CONFIG) ok";
            return true;
        }


        private static void UiOpen(StringBuilder o, string stateText)
        {
            string stateName = stateText;
            object inst = null;

            int handleSep = stateName.IndexOf(' ');
            if (handleSep > 0 && stateName.StartsWith("@"))
            {
                inst = GetHandle(stateName.Substring(1, handleSep - 1));
                stateName = stateName.Substring(handleSep + 1).Trim();
                if (inst == null) { o.AppendLine("#ERR 句柄无值：" + stateText); return; }
            }
            else
            {
                inst = GetHandle("title");
                if (inst == null)
                {
                    string err;
                    Expr.Value v = Expr.Eval("nel.title.SceneTitleTemp.Instance", out err);
                    if (err == null) inst = v.Obj;
                    if (inst != null) SetHandle("title", inst);
                }
            }
            if (inst == null) { o.AppendLine("#ERR 没有标题控制器对象（先用 FIND SceneTitleTemp 得到 @objN）"); return; }

            int stateValue;
            bool numeric = int.TryParse(stateName, out stateValue);

            Type t = inst.GetType();
            MethodInfo m = null;
            foreach (MethodInfo candidate in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (candidate.Name != "changeState") continue;
                ParameterInfo[] ps = candidate.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType.IsEnum) { m = candidate; break; }
            }
            if (m == null) { o.AppendLine("#ERR 找不到 changeState(enum)"); return; }

            ParameterInfo param = m.GetParameters()[0];
            object arg;
            try
            {
                arg = numeric ? Enum.ToObject(param.ParameterType, stateValue) : Enum.Parse(param.ParameterType, stateName, true);
            }
            catch (Exception ex)
            {
                o.AppendLine("#ERR 无法解析 " + stateName + " 为 " + param.ParameterType.Name + "：" + ex.Message);
                return;
            }
            try
            {
                object ret = m.Invoke(inst, new object[] { arg });
                o.AppendLine("ok " + t.Name + ".changeState(" + arg + ") => " + Describe(ret));
            }
            catch (TargetInvocationException ex)
            {
                AppendException(o, ex);
            }
        }

        private static void UiClick(StringBuilder o, string key)
        {
            object ui = Ui();
            if (ui == null) { o.AppendLine("#ERR 还没有 UiCFG 实例"); return; }
            bool current = NoMosaicPlugin.GetToggle(key);
            float next = current ? 0f : 1f;
            Type t = ui.GetType();
            MethodInfo m = t.GetMethod("changeConfigValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (m == null) { o.AppendLine("#ERR changeConfigValue 未找到"); return; }
            try
            {
                object r = m.Invoke(null, new object[] { key, next, ui });
                o.AppendLine("ok changeConfigValue(" + key + "," + next + ") => " + Describe(r));
            }
            catch (TargetInvocationException ex)
            {
                o.AppendLine("#ERR " + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message);
            }
        }
    }
}
