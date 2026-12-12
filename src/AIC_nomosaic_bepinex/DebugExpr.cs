using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace AicNoMosaic.BepInEx
{
    /// <summary>
    /// 调试 RPC 用的极小反射表达式求值器（不编译 C#，纯反射链式调用）：
    ///   语法：  primary suffix*
    ///   primary: @handle | null | true | false | 数字 | "字符串" | 类型全名
    ///   suffix : .字段/属性 | .方法(参数...) | [下标]
    ///   例：    @uicfg.AAEntry[0].Count
    ///           nel.UiCFG.changeConfigValue("aic_no_mosaic", 1, @uicfg)
    ///           @uicfg.BxOut
    /// 只用于本地调试，不做类型安全之外的任何沙箱隔离。
    /// </summary>
    internal static class Expr
    {
        internal sealed class Value
        {
            public object Obj;
            public Type Static;
        }

        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>();

        internal static Type ResolveType(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            lock (TypeCache)
            {
                Type cached;
                if (TypeCache.TryGetValue(name, out cached)) return cached;
            }
            Type found = ResolveTypeUncached(name);
            if (found != null)
            {
                lock (TypeCache) TypeCache[name] = found;
            }
            return found;
        }

        private static Type ResolveTypeUncached(string name)
        {
            try
            {
                Type t = Type.GetType(name, false);
                if (t != null) return t;
            }
            catch { }

            string dotted = name.Replace('+', '.');
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                try
                {
                    Type t = asms[i].GetType(name, false);
                    if (t != null) return t;
                    if (dotted != name)
                    {
                        t = asms[i].GetType(dotted, false);
                        if (t != null) return t;
                    }
                }
                catch { }
            }

            string probe = name;
            for (int guard = 0; guard < 4; guard++)
            {
                int dot = probe.LastIndexOf('.');
                if (dot <= 0) break;
                probe = probe.Substring(0, dot) + "+" + probe.Substring(dot + 1);
                for (int i = 0; i < asms.Length; i++)
                {
                    try
                    {
                        Type t = asms[i].GetType(probe, false);
                        if (t != null) return t;
                    }
                    catch { }
                }
            }

            string shortName = name.Substring(name.LastIndexOf('.') + 1).Replace("+", "");
            Type hit = null;
            int hits = 0;
            for (int i = 0; i < asms.Length; i++)
            {
                Type[] types;
                try { types = asms[i].GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                for (int k = 0; k < types.Length; k++)
                {
                    Type t = types[k];
                    if (t == null || t.Name != shortName) continue;
                    hit = t;
                    hits++;
                }
            }
            return hits == 1 ? hit : null;
        }

        internal static Value Eval(string text, out string error)
        {
            error = null;
            try
            {
                Parser p = new Parser(text);
                Value v = p.ParseValue();
                p.SkipWs();
                if (!p.End) throw new FormatException("表达式尾部无法解析: " + p.Rest);
                return v;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        internal static string Assign(string targetText, string valueText, out string error)
        {
            error = null;
            try
            {
                int split = FindLastMemberDot(targetText);
                if (split <= 0) throw new FormatException("SET 目标必须是 <base>.<字段> 形式");
                string baseText = targetText.Substring(0, split);
                string member = targetText.Substring(split + 1).Trim();

                Parser bp = new Parser(baseText);
                Value b = bp.ParseValue();
                Value v = Eval(valueText, out error);

                if (b.Static != null)
                {
                    FieldInfo sf = b.Static.GetField(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (sf != null)
                    {
                        object conv;
                        if (!TryConvert(v == null ? null : v.Obj, sf.FieldType, out conv))
                            throw new InvalidOperationException("无法转换为 " + sf.FieldType.Name);
                        sf.SetValue(null, conv);
                        return "ok set static " + b.Static.Name + "." + member;
                    }
                    PropertyInfo sp = b.Static.GetProperty(member, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (sp != null && sp.GetSetMethod(true) != null)
                    {
                        object conv;
                        if (!TryConvert(v == null ? null : v.Obj, sp.PropertyType, out conv))
                            throw new InvalidOperationException("无法转换为 " + sp.PropertyType.Name);
                        sp.SetValue(null, conv, null);
                        return "ok set static prop " + b.Static.Name + "." + member;
                    }
                    throw new MissingMemberException("静态成员未找到: " + member);
                }

                if (b.Obj == null) throw new NullReferenceException("SET 目标为 null");
                Type bt = b.Obj.GetType();
                FieldInfo f = FindField(bt, member);
                if (f != null)
                {
                    object conv;
                    if (!TryConvert(v == null ? null : v.Obj, f.FieldType, out conv))
                        throw new InvalidOperationException("无法转换为 " + f.FieldType.Name);
                    f.SetValue(b.Obj, conv);
                    return "ok set " + bt.Name + "." + member;
                }
                PropertyInfo p = FindProperty(bt, member);
                if (p != null && p.GetSetMethod(true) != null)
                {
                    object conv;
                    if (!TryConvert(v == null ? null : v.Obj, p.PropertyType, out conv))
                        throw new InvalidOperationException("无法转换为 " + p.PropertyType.Name);
                    p.SetValue(b.Obj, conv, null);
                    return "ok set prop " + bt.Name + "." + member;
                }
                throw new MissingMemberException("可写成员未找到: " + member);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static int FindLastMemberDot(string text)
        {
            int depth = 0;
            bool inStr = false;
            int last = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inStr)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']') depth--;
                else if (c == '.' && depth == 0) last = i;
            }
            return last;
        }

        private static FieldInfo FindField(Type t, string name)
        {
            while (t != null)
            {
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null) return f;
                t = t.BaseType;
            }
            return null;
        }

        private static PropertyInfo FindProperty(Type t, string name)
        {
            while (t != null)
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (p != null) return p;
                t = t.BaseType;
            }
            return null;
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _i;

            internal Parser(string text) { _s = text ?? ""; _i = 0; }

            internal bool End { get { return _i >= _s.Length; } }
            internal string Rest { get { return _i < _s.Length ? _s.Substring(_i) : ""; } }

            internal void SkipWs()
            {
                while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
            }

            private char Cur { get { return _i < _s.Length ? _s[_i] : '\0'; } }
            private bool Eat(char c)
            {
                SkipWs();
                if (Cur != c) return false;
                _i++;
                return true;
            }

            internal Value ParseValue()
            {
                Value v = ParsePrimary();
                while (true)
                {
                    SkipWs();
                    if (End) break;
                    char c = Cur;
                    if (c == '.')
                    {
                        _i++;
                        string name = ReadIdent();
                        SkipWs();
                        if (Cur == '(')
                        {
                            List<Value> args = ParseArgs();
                            v = Invoke(v, name, args);
                        }
                        else
                        {
                            v = Member(v, name);
                        }
                    }
                    else if (c == '[')
                    {
                        _i++;
                        Value idx = ParseValue();
                        if (!Eat(']')) throw new FormatException("缺少 ]");
                        v = Index(v, idx);
                    }
                    else
                    {
                        break;
                    }
                }
                return v;
            }

            private string ReadIdent()
            {
                SkipWs();
                int start = _i;
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (char.IsLetterOrDigit(c) || c == '_' || c == (char)96) _i++;
                    else break;
                }
                if (_i == start) throw new FormatException("此处应为成员名");
                return _s.Substring(start, _i - start);
            }

            private Value ParsePrimary()
            {
                SkipWs();
                if (End) throw new FormatException("表达式为空");

                char c = Cur;
                if (c == '@')
                {
                    _i++;
                    string name = ReadIdent();
                    return new Value { Obj = DebugBridge.GetHandle(name) };
                }
                if (c == '"')
                {
                    _i++;
                    StringBuilder sb = new StringBuilder();
                    while (_i < _s.Length)
                    {
                        char ch = _s[_i++];
                        if (ch == '\\' && _i < _s.Length)
                        {
                            char esc = _s[_i++];
                            switch (esc)
                            {
                                case 'n': sb.Append('\n'); break;
                                case 't': sb.Append('\t'); break;
                                case 'r': sb.Append('\r'); break;
                                default: sb.Append(esc); break;
                            }
                        }
                        else if (ch == '"') break;
                        else sb.Append(ch);
                    }
                    return new Value { Obj = sb.ToString() };
                }
                if (char.IsDigit(c) || (c == '-' && _i + 1 < _s.Length && char.IsDigit(_s[_i + 1])))
                    return ParseNumber();

                if (c == 'n' && StartsWith("null")) { _i += 4; return new Value { Obj = null }; }
                if (c == 't' && StartsWith("true")) { _i += 4; return new Value { Obj = true }; }
                if (c == 'f' && StartsWith("false")) { _i += 5; return new Value { Obj = false }; }

                return ParseTypeToken();
            }

            private bool StartsWith(string word)
            {
                return string.Compare(_s, _i, word, 0, word.Length, StringComparison.Ordinal) == 0;
            }

            private Value ParseNumber()
            {
                int start = _i;
                if (Cur == '-') _i++;
                bool hex = false;
                if (Cur == '0' && _i + 1 < _s.Length && (_s[_i + 1] == 'x' || _s[_i + 1] == 'X'))
                {
                    hex = true;
                    _i += 2;
                }
                while (_i < _s.Length)
                {
                    char ch = _s[_i];
                    if (char.IsLetterOrDigit(ch) || ch == '.' || (ch == '+' && !hex) ||
                        (ch == '-' && !hex && (_s[_i - 1] == 'e' || _s[_i - 1] == 'E')))
                        _i++;
                    else break;
                }
                string raw = _s.Substring(start, _i - start);
                bool isFloat = raw.IndexOf('.') >= 0 || raw.IndexOf('e') >= 0 || raw.IndexOf('E') >= 0 ||
                               raw.EndsWith("f", StringComparison.OrdinalIgnoreCase) || raw.EndsWith("d", StringComparison.OrdinalIgnoreCase);
                if (isFloat)
                {
                    string clean = raw.TrimEnd('f', 'F', 'd', 'D');
                    return new Value { Obj = double.Parse(clean, CultureInfo.InvariantCulture) };
                }
                if (hex)
                {
                    bool neg = raw.StartsWith("-", StringComparison.Ordinal);
                    string digits = raw.Substring(neg ? 3 : 2);
                    long hv = long.Parse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    return new Value { Obj = neg ? -hv : hv };
                }
                long lv = long.Parse(raw, CultureInfo.InvariantCulture);
                return new Value { Obj = lv };
            }

            private Value ParseTypeToken()
            {
                int start = _i;
                while (_i < _s.Length)
                {
                    char ch = _s[_i];
                    if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '.' || ch == '+') _i++;
                    else break;
                }
                if (_i == start) throw new FormatException("无法解析的字符: " + Cur);
                string token = _s.Substring(start, _i - start);

                int dot = token.Length;
                while (dot > 0)
                {
                    string candidate = token.Substring(0, dot);
                    Type t = ResolveType(candidate);
                    if (t != null)
                    {
                        _i = start + dot;
                        return new Value { Static = t };
                    }
                    dot = token.LastIndexOf('.', dot - 1);
                }
                throw new FormatException("类型/标识符无法解析: " + token);
            }

            private List<Value> ParseArgs()
            {
                List<Value> args = new List<Value>();
                if (!Eat('(')) throw new FormatException("缺少 (");
                if (Eat(')')) return args;
                while (true)
                {
                    args.Add(ParseValue());
                    SkipWs();
                    if (Eat(')')) return args;
                    if (!Eat(',')) throw new FormatException("参数列表缺少 , 或 )");
                }
            }
        }

        private static Value Member(Value v, string name)
        {
            if (v == null) throw new NullReferenceException("空值上取成员 " + name);
            if (v.Static != null)
            {
                Type nt = v.Static.GetNestedType(name, BindingFlags.Public | BindingFlags.NonPublic);
                if (nt != null) return new Value { Static = nt };

                FieldInfo sf = v.Static.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                if (sf != null) return new Value { Obj = sf.GetValue(null) };

                PropertyInfo sp = v.Static.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                if (sp != null) return new Value { Obj = sp.GetValue(null, null) };

                throw new MissingMemberException(v.Static.Name + " 上没有静态成员 " + name);
            }

            if (v.Obj == null) throw new NullReferenceException("null 上取成员 " + name);
            Type t = v.Obj.GetType();
            FieldInfo f = FindField(t, name);
            if (f != null) return new Value { Obj = f.GetValue(v.Obj) };
            PropertyInfo p = FindProperty(t, name);
            if (p != null && p.GetGetMethod(true) != null && p.GetIndexParameters().Length == 0)
                return new Value { Obj = p.GetValue(v.Obj, null) };
            throw new MissingMemberException(t.Name + " 上没有成员 " + name);
        }

        private static Value Index(Value v, Value index)
        {
            if (v == null || v.Obj == null) throw new NullReferenceException("对 null 取下标");
            object idxObj = index == null ? null : index.Obj;
            Array arr = v.Obj as Array;
            if (arr != null) return new Value { Obj = arr.GetValue(Convert.ToInt32(idxObj)) };
            IList list = v.Obj as IList;
            if (list != null) return new Value { Obj = list[Convert.ToInt32(idxObj)] };
            throw new InvalidOperationException(v.Obj.GetType().Name + " 不支持下标");
        }

        private static Value Invoke(Value v, string name, List<Value> args)
        {
            if (v == null) throw new NullReferenceException("null 上调用 " + name);
            Type type = v.Static ?? v.Obj.GetType();
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            flags |= v.Static != null ? BindingFlags.Static : BindingFlags.Instance;

            MethodInfo best = null;
            object[] bestArgs = null;
            foreach (MethodInfo m in type.GetMethods(flags))
            {
                if (m.Name != name) continue;
                if (m.IsGenericMethodDefinition) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != args.Count) continue;
                object[] converted = new object[ps.Length];
                bool ok = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    if (ps[i].ParameterType.IsByRef) { ok = false; break; }
                    object src = args[i] == null ? null : args[i].Obj;
                    object dst;
                    if (!TryConvert(src, ps[i].ParameterType, out dst)) { ok = false; break; }
                    converted[i] = dst;
                }
                if (!ok) continue;
                best = m;
                bestArgs = converted;
                break;
            }
            if (best == null)
                throw new MissingMethodException(type.Name + " 上找不到可匹配的 " + name + "(" + args.Count + " 个参数)");

            object result = best.Invoke(v.Static != null ? null : v.Obj, bestArgs);
            return new Value { Obj = result };
        }

        internal static bool TryConvert(object src, Type dst, out object result)
        {
            result = null;
            if (dst == typeof(object)) { result = src; return true; }
            if (src == null) return !dst.IsValueType || Nullable.GetUnderlyingType(dst) != null;
            Type st = src.GetType();
            if (dst.IsAssignableFrom(st)) { result = src; return true; }
            if (dst == typeof(string)) { result = src.ToString(); return true; }
            if (dst.IsEnum)
            {
                try
                {
                    string s = src as string;
                    if (s != null) { result = Enum.Parse(dst, s, true); return true; }
                    result = Enum.ToObject(dst, Convert.ChangeType(src, Enum.GetUnderlyingType(dst), CultureInfo.InvariantCulture));
                    return true;
                }
                catch { return false; }
            }
            if (dst.IsPrimitive || dst == typeof(decimal))
            {
                try
                {
                    result = Convert.ChangeType(src, dst, CultureInfo.InvariantCulture);
                    return true;
                }
                catch { return false; }
            }
            string text = src as string;
            if (text != null)
            {
                MethodInfo parse = dst.GetMethod("Parse", new[] { typeof(string) });
                if (parse != null)
                {
                    try { result = parse.Invoke(null, new object[] { text }); return true; }
                    catch { return false; }
                }
            }
            return false;
        }
    }
}
