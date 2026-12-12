using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// 把插件配置注入游戏原生"设置"界面（v2.7）。
    ///
    /// 反编译依据（0.30，Assembly-CSharp）：
    ///   nel.UiCFG..ctor → 按 CATEG 逐页调 PrepareEntries(List&lt;CfgEntry&gt;, CATEG, ref bool)
    ///   之后 fineTabVisibility → createBoxDesignerContentMain 遍历 AAEntry[categ]，
    ///   对每个 CfgEntry 调 CreateTo() 生成标准设置行（滑块/开关）。
    ///   → 所以只需在 PrepareEntries 后往列表里追加自己的 CfgEntry，行就会由游戏自己渲染。
    ///
    ///   行值变化：aBtnMeter 的 fnChanged 回调 → UiCFG.fnChangeConfigValue(btn, pre, cur)
    ///   → UiCFG.changeConfigValue(aBtn.title, cur, this)；而 CfgEntry.CreateTo 把
    ///   DsnDataSlider.title 设成 entry.key → 在 changeConfigValue 前缀里按 key 拦截即可。
    ///
    ///   行标题：CfgEntry.getTextContentTo 会按 "Config_"+key 查 XX.TX 语言表；
    ///   前缀里确保该 key 已注册进当前语言家族（XX.TX.TxCon），标题即正常显示。
    ///
    /// 全部反射实现：插件编译期只有 Unity 5.6 存根，不能直接引用游戏类型。
    /// </summary>
    internal static class SettingsUi
    {
        private const string KeyNoMosaic = "aic_no_mosaic";
        private const string KeyReplace = "aic_replace";
        private const string KeyDump = "aic_dump";

        private const string LabelNoMosaic = "AIC NoMosaic: Remove Mosaic";
        private const string LabelReplace = "AIC NoMosaic: Replace Textures";
        private const string LabelDump = "AIC NoMosaic: Dump Textures";

        /// <summary>CATEG.general（第一个设置页）。</summary>
        private const int TabGeneral = 0;

        private static ManualLogSource _log;
        private static Type _uiCfgType;
        private static Type _cfgEntryType;
        private static Type _txType;
        private static FieldInfo _fEntryKey;
        private static FieldInfo _fEntryPTxKey;
        private static MethodInfo _mDescDisEn;
        private static MethodInfo _mFamAdd;
        private static MethodInfo _mSetContent;
        private static FieldInfo _fTxCon;
        private static bool _buildFailed;

        internal static void Install(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            try
            {
                _uiCfgType = TargetResolver.FindType("nel.UiCFG", "UiCFG");
                _cfgEntryType = TargetResolver.FindType("nel.CfgEntry", "CfgEntry");
                _txType = TargetResolver.FindType("XX.TX", "TX");
                if (_uiCfgType == null || _cfgEntryType == null)
                {
                    HookBootstrap.RecordFail("设置界面：UiCFG/CfgEntry 类型未找到，界面配置不可用", null);
                    return;
                }

                _fEntryKey = _cfgEntryType.GetField("key", BindingFlags.Public | BindingFlags.Instance);
                _fEntryPTxKey = _cfgEntryType.GetField("p_tx_key", BindingFlags.Public | BindingFlags.Instance);
                _mDescDisEn = _cfgEntryType.GetMethod("DescDisEn", Type.EmptyTypes);

                MethodInfo prepare = FindSingle(_uiCfgType, "PrepareEntries");
                MethodInfo change = FindSingle(_uiCfgType, "changeConfigValue");
                MethodInfo text = _cfgEntryType.GetMethod("getTextContentTo", BindingFlags.Public | BindingFlags.Instance);

                if (prepare == null || change == null || text == null ||
                    _fEntryKey == null || _mDescDisEn == null)
                {
                    HookBootstrap.RecordFail("设置界面：PrepareEntries/changeConfigValue/getTextContentTo 缺失，界面配置不可用", null);
                    return;
                }

                harmony.Patch(prepare, postfix: new HarmonyMethod(
                    AccessTools.Method(typeof(SettingsUi), nameof(PrepareEntriesPostfix))));
                harmony.Patch(change, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(SettingsUi), nameof(ChangeConfigValuePrefix))));
                harmony.Patch(text, prefix: new HarmonyMethod(
                    AccessTools.Method(typeof(SettingsUi), nameof(GetTextContentPrefix))));

                // 捕获设置界面实例给调试 RPC（@uicfg），不影响正常逻辑
                ConstructorInfo ctor = _uiCfgType.GetConstructor(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (ctor == null)
                {
                    ConstructorInfo[] ctors = _uiCfgType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (ctors.Length == 1) ctor = ctors[0];
                }
                if (ctor != null)
                {
                    harmony.Patch(ctor, postfix: new HarmonyMethod(
                        AccessTools.Method(typeof(SettingsUi), nameof(UiCfgCtorPostfix))));
                }

                MethodInfo createTo = _cfgEntryType.GetMethod("CreateTo", BindingFlags.Public | BindingFlags.Instance);
                if (createTo != null)
                {
                    harmony.Patch(createTo,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(SettingsUi), nameof(CreateToPrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(SettingsUi), nameof(CreateToPostfix))));
                }

                HookBootstrap.RecordOk("设置界面 " + HookBootstrap.Describe(prepare) +
                    " / " + HookBootstrap.Describe(change));
            }
            catch (Exception ex)
            {
                HookBootstrap.RecordFail("设置界面注入失败：" + ex.Message, ex);
            }
        }

        // ============================ Harmony 补丁 ============================

        private static void CreateToPrefix(object __instance)
        {
            try
            {
                string key = _fEntryKey == null || __instance == null ? null : _fEntryKey.GetValue(__instance) as string;
                if (key == KeyNoMosaic || key == KeyReplace || key == KeyDump) Trace("CreateTo 开始 " + key);
            }
            catch { }
        }

        private static void CreateToPostfix(object __instance)
        {
            try
            {
                string key = _fEntryKey == null || __instance == null ? null : _fEntryKey.GetValue(__instance) as string;
                if (key == KeyNoMosaic || key == KeyReplace || key == KeyDump) Trace("CreateTo 完成 " + key);
            }
            catch { }
        }

        /// <summary>捕获 UiCFG 实例，供调试 RPC 读取/调用（@uicfg）。</summary>
        private static void UiCfgCtorPostfix(object __instance)
        {
            try
            {
                if (__instance != null)
                {
                    DebugBridge.SetHandle("uicfg", __instance);
                    if (_log != null) _log.LogInfo("设置界面：已捕获 UiCFG 实例");
                }
            }
            catch { }
        }

        /// <summary>PrepareEntries 之后追加我们的行（只加在 general 页，幂等）。</summary>
        private static void PrepareEntriesPostfix(object A, object categ)
        {
            try
            {
                Trace("PrepareEntries postfix 进入 categ=" + (categ == null ? "null" : categ.ToString()) +
                    " type=" + (A == null ? "null" : A.GetType().Name));
                if (_buildFailed || A == null || categ == null) return;
                if (Convert.ToInt32(categ) != TabGeneral) return;

                IList list = A as IList;
                if (list == null) return;
                if (HasEntry(list, KeyNoMosaic)) return;

                Trace("构造行 1 " + KeyNoMosaic);
                object e1 = CreateEntry(KeyNoMosaic, LabelNoMosaic, GetNoMosaic);
                Trace("构造行 1 完成");
                list.Add(e1);
                Trace("已加入行 1，count=" + list.Count);

                Trace("构造行 2 " + KeyReplace);
                object e2 = CreateEntry(KeyReplace, LabelReplace, GetReplace);
                Trace("构造行 2 完成");
                list.Add(e2);

                Trace("构造行 3 " + KeyDump);
                object e3 = CreateEntry(KeyDump, LabelDump, GetDump);
                Trace("构造行 3 完成");
                list.Add(e3);

                _log.LogInfo("设置界面：已在 general 页注入 3 个插件配置行（总 " + list.Count + "）");
            }
            catch (Exception ex)
            {
                _buildFailed = true;
                HookBootstrap.RecordFail("设置界面行注入异常：" + ex.Message, ex);
            }
        }

        /// <summary>拦截我们自己行的 key，写入插件配置并跳过原方法（原方法是 key 哈希大 switch）。</summary>
        private static bool ChangeConfigValuePrefix(string key, float cur_value, ref bool __result)
        {
            try
            {
                if (key == null) return true;
                if (key != KeyNoMosaic && key != KeyReplace && key != KeyDump) return true;

                bool on = cur_value >= 0.5f;
                NoMosaicPlugin.ApplyUiToggleStatic(key, on);

                _log.LogInfo("设置界面：切换 " + key + " = " + (on ? "开" : "关"));
                __result = true;
                return false;
            }
            catch (Exception ex)
            {
                HookBootstrap.RecordFail("设置界面切换失败：" + ex.Message, ex);
                return true;
            }
        }

        /// <summary>确保 "Config_"+key 存在于当前语言家族，让游戏按标准路径渲染行标题。</summary>
        private static void GetTextContentPrefix(object __instance)
        {
            try
            {
                if (__instance == null || _txType == null || _fEntryKey == null) return;
                string key = _fEntryKey.GetValue(__instance) as string;
                if (key != KeyNoMosaic && key != KeyReplace && key != KeyDump) return;
                Trace("标题开始 " + key);
                EnsureLabel(key);
                Trace("标题完成 " + key);
            }
            catch (Exception ex)
            {
                HookBootstrap.RecordFail("设置界面标题注册失败：" + ex.Message, ex);
            }
        }

        // ============================ 构建 & 语言表 ============================

        private static object CreateEntry(string key, string label, Func<bool> getter)
        {
            ConstructorInfo ctor = _cfgEntryType.GetConstructor(
                new[] { typeof(string), typeof(float), typeof(Func<bool>) });
            if (ctor == null) throw new MissingMethodException(_cfgEntryType.FullName, ".ctor(string,float,Func<bool>)");

            object entry = ctor.Invoke(new object[] { key, 1f, getter });
            Trace("  ctor 完成 " + key);
            _mDescDisEn.Invoke(entry, null);   // Adesc_keys = {Disabled, Enabled}，同时决定开/关两档
            Trace("  DescDisEn 完成 " + key);
            if (_fEntryPTxKey != null) _fEntryPTxKey.SetValue(entry, "Config_" + key);
            return entry;
        }

        private static bool HasEntry(IList list, string key)
        {
            for (int i = 0; i < list.Count; i++)
            {
                object item = list[i];
                if (item == null) continue;
                string k = _fEntryKey.GetValue(item) as string;
                if (k == key) return true;
            }
            return false;
        }

        private static void EnsureLabel(string key)
        {
            if (_txType == null) return;
            string txKey = "Config_" + key;

            _mSetContent = _mSetContent ?? _txType.GetMethod("setContent", new[] { typeof(string) });
            if (_mSetContent == null) { Trace("TX 无 setContent"); return; }

            object cur = null;
            try
            {
                MethodInfo getCur = _txType.GetMethod("getCurrentFamily",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (getCur != null) cur = getCur.Invoke(null, null);
            }
            catch { }

            List<object> fams = CollectFamilies(cur);
            if (fams.Count == 0) { Trace("语言家族不可用 " + txKey); return; }

            for (int i = 0; i < fams.Count; i++)
            {
                object fam = fams[i];
                string tag = FamilyTag(fam);
                object tx = Activator.CreateInstance(_txType, new object[] { txKey });
                _mSetContent.Invoke(tx, new object[] { LabelFor(key, tag) });
                if (_mFamAdd == null) _mFamAdd = fam.GetType().GetMethod("Add", new[] { _txType });
                if (_mFamAdd == null) { Trace("语言家族无 Add 方法"); return; }
                _mFamAdd.Invoke(fam, new[] { tx });
                Trace("语言条目已注册 " + txKey + " [" + tag + "] -> " + LabelFor(key, tag));
            }
        }

        /// <summary>收集全部语言家族（0.30 共 6 个：en / th / ko-kr / zh-cn / zh-tc / 默认日文）。</summary>
        private static List<object> CollectFamilies(object current)
        {
            List<object> fams = new List<object>();
            if (current != null) fams.Add(current);

            try
            {
                MethodInfo whole = _txType.GetMethod("getWholeTextFamilyObject",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (whole != null)
                {
                    object dict = whole.Invoke(null, null);
                    if (dict != null)
                    {
                        Type dt = dict.GetType();
                        PropertyInfo keysProp = dt.GetProperty("Keys");
                        MethodInfo getItem = dt.GetMethod("get_Item", new[] { typeof(string) });
                        IEnumerable keys = keysProp == null ? null : keysProp.GetValue(dict, null) as IEnumerable;
                        if (keys != null && getItem != null)
                        {
                            foreach (object k in keys)
                            {
                                object fam = getItem.Invoke(dict, new object[] { k as string });
                                if (fam != null && !fams.Contains(fam)) fams.Add(fam);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { Trace("枚举语言家族失败：" + ex.Message); }

            if (_fTxCon == null)
                _fTxCon = _txType.GetField("TxCon", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo[] extras =
            {
                _fTxCon,
                _txType.GetField("TxConDef", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
                _txType.GetField("TxConEng", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            };
            for (int i = 0; i < extras.Length; i++)
            {
                if (extras[i] == null) continue;
                object v = extras[i].GetValue(null);
                if (v != null && !fams.Contains(v)) fams.Add(v);
            }
            return fams;
        }

        private static void Trace(string what)
        {
            if (!DebugBridge.Verbose || _log == null) return;
            _log.LogInfo("设置界面·" + what);
        }

        /// <summary>判断语言家族的语种标签：zh-cn / zh-tw / ja / ko / th / en。</summary>
        private static string FamilyTag(object family)
        {
            if (family == null) return "en";
            Type ft = family.GetType();
            string key = FieldString(ft, family, "key");
            string simple = FieldString(ft, family, "simple_name");
            string full = FieldString(ft, family, "full_name_");
            bool isEnglish = FieldBool(ft, family, "is_english");
            bool isDefault = FieldBool(ft, family, "is_default");
            string all = (key + "|" + simple + "|" + full).ToLowerInvariant();

            if (all.Contains("zh-cn") || all.Contains("zh_cn") || all.Contains("中文(cn")) return "zh-cn";
            if (all.Contains("zh-tw") || all.Contains("zh_tw") || all.Contains("zh-hk") || all.Contains("中文(tc")) return "zh-tw";
            if (all.Contains("日本語") || all.Contains("japanese") || key == "ja" || key == "jp") return "ja";
            if (all.Contains("한국어") || all.Contains("korean") || key == "ko" || key == "kr") return "ko";
            if (all.Contains("thai") || all.Contains("ไทย") || key == "th") return "th";
            if (isEnglish || all.Contains("english") || all.Contains("英語") || key == "en") return "en";
            return isDefault ? "ja" : "en";
        }

        private static string FieldString(Type type, object instance, string name)
        {
            FieldInfo f = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) return "";
            object v = f.GetValue(instance);
            return v == null ? "" : v.ToString();
        }

        private static bool FieldBool(Type type, object instance, string name)
        {
            FieldInfo f = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) return false;
            object v = f.GetValue(instance);
            return v is bool && (bool)v;
        }

        /// <summary>调试用：返回“语种 + 该行文案”，供 FAMS 命令核对。</summary>
        internal static string DebugFamilyLine(object family, string key)
        {
            string tag = FamilyTag(family);
            return tag + " | " + LabelFor(key, tag);
        }

        /// <summary>按语种给出该行的显示文案。</summary>
        private static string LabelFor(string key, string tag)
        {
            bool noMosaic = key == KeyNoMosaic;
            bool replace = key == KeyReplace;
            switch (tag)
            {
                case "zh-cn":
                    return noMosaic ? "AIC 去除马赛克" : replace ? "AIC 替换贴图" : "AIC 导出贴图";
                case "zh-tw":
                    return noMosaic ? "AIC 移除馬賽克" : replace ? "AIC 替換貼圖" : "AIC 匯出貼圖";
                case "ja":
                    return noMosaic ? "AIC モザイク除去" : replace ? "AIC テクスチャ置換" : "AIC テクスチャ書き出し";
                case "ko":
                    return noMosaic ? "AIC 모자이크 제거" : replace ? "AIC 텍스처 교체" : "AIC 텍스처 덤프";
                default:
                    return noMosaic ? "AIC Remove Mosaic" : replace ? "AIC Replace Textures" : "AIC Dump Textures";
            }
        }

        private static string LabelOf(string key)
        {
            if (key == KeyNoMosaic) return LabelNoMosaic;
            if (key == KeyReplace) return LabelReplace;
            if (key == KeyDump) return LabelDump;
            return key;
        }

        private static MethodInfo FindSingle(Type type, string name)
        {
            MethodInfo[] all = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            MethodInfo found = null;
            int hits = 0;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].Name != name) continue;
                found = all[i];
                hits++;
            }
            return hits == 1 ? found : null;
        }

        // ============================ 插件状态 ============================

        private static bool GetNoMosaic()
        {
            return NoMosaicPlugin.GetToggle(KeyNoMosaic);
        }

        private static bool GetReplace()
        {
            return NoMosaicPlugin.GetToggle(KeyReplace);
        }

        private static bool GetDump()
        {
            return NoMosaicPlugin.GetToggle(KeyDump);
        }
    }
}
