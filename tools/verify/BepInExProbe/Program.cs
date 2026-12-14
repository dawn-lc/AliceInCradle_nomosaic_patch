using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Reflection;
using System.Threading;

namespace BepInst
{
    internal sealed class P : IProgress<string>
    {
        public void Report(string value) { Console.WriteLine("   [p] " + value); }
    }

    internal sealed class One : IProgress<string>
    {
        public string Last;
        public int Count;
        public void Report(string value) { Last = value; Count++; }
    }

    internal static class Program
    {
        private static Assembly _tool;
        private static Type _release;
        private static Type _installer;

        private static object Field(object obj, string name)
        {
            Type t = obj.GetType();
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f == null) throw new InvalidOperationException("no field " + name + " on " + t);
            return f.GetValue(obj);
        }

        private static object Call(Type type, string name, params object[] args)
        {
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.Name != name) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length != args.Length) continue;
                try { return m.Invoke(null, args); }
                catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
            }
            throw new InvalidOperationException("no method " + type.Name + "." + name + "/" + args.Length);
        }

        private static string Static(Type type, string name)
        {
            PropertyInfo p = type.GetProperty(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null) return Convert.ToString(p.GetValue(null, null));
            FieldInfo f = type.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null) return Convert.ToString(f.GetValue(null));
            throw new InvalidOperationException("no static " + name);
        }

        private static int Main(string[] args)
        {
            _tool = Assembly.LoadFrom(args[0]);
            _release = _tool.GetType("AicNoMosaic.BepInExRelease", true);
            _installer = _tool.GetType("AicNoMosaic.BepInExInstaller", true);

            string mode = args.Length > 1 ? args[1] : "help";
            var progress = new P();

            try
            {
                switch (mode)
                {
                    case "ver":
                        VerTable();
                        return 0;

                    case "latest":
                        {
                            object info = Call(_release, "QueryLatest", false, progress, CancellationToken.None);
                            Dump(info);
                            return 0;
                        }

                    case "probe":
                        {
                            // 直接验证兜底通道：解析 releases/latest 的 302 + 探测资源名
                            MethodInfo m = _release.GetMethod("ProbeFromRedirect", BindingFlags.Static | BindingFlags.NonPublic);
                            object info = null;
                            try { info = m.Invoke(null, new object[] { progress, CancellationToken.None }); }
                            catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
                            Dump(info);
                            return 0;
                        }

                    case "sidecar":
                        {
                            // 无 digest 时，若本地旁注记录的哈希与下载内容不符 -> 必须拒绝（防止安装包被替换）
                            object live = Call(_release, "QueryLatest", false, progress, CancellationToken.None);
                            string asset = (string)Field(live, "AssetName");
                            string version = (string)Field(live, "Version");

                            Type infoType2 = _tool.GetType("AicNoMosaic.BepInExRelease+ReleaseInfo", true);
                            object info2 = Activator.CreateInstance(infoType2);
                            infoType2.GetField("Version").SetValue(info2, version);
                            infoType2.GetField("Tag").SetValue(info2, Field(live, "Tag"));
                            infoType2.GetField("AssetName").SetValue(info2, asset);
                            infoType2.GetField("AssetSize").SetValue(info2, Field(live, "AssetSize"));
                            infoType2.GetField("AssetUrl").SetValue(info2, Field(live, "AssetUrl"));
                            infoType2.GetField("AssetSha256").SetValue(info2, null);   // 模拟兜底通道：拿不到官方摘要

                            string dir3 = (string)_installer.GetProperty("CacheDir").GetValue(null, null);
                            string target3 = Path.Combine(dir3, asset);
                            if (File.Exists(target3)) File.Delete(target3);
                            File.WriteAllText(target3 + ".sha256",
                                new string((char)48, 64) + "\n" + asset + "\n" + version + "\n" + DateTime.UtcNow.Ticks + "\n",
                                new UTF8Encoding(false));
                            Console.WriteLine("bogus sidecar written, cached zip removed");

                            MethodInfo ensure = _installer.GetMethod("EnsurePackage", BindingFlags.Static | BindingFlags.NonPublic);
                            string verdict = "FAIL(no exception)";
                            try
                            {
                                ensure.Invoke(null, new object[] { info2, progress, CancellationToken.None });
                            }
                            catch (TargetInvocationException ex)
                            {
                                Exception inner = ex.InnerException ?? ex;
                                string msg = inner.Message ?? "";
                                Console.WriteLine("EXCTYPE=" + inner.GetType().Name +
                                                  " idxSHA256=" + msg.IndexOf("SHA256", StringComparison.Ordinal) +
                                                  " idxGitHub=" + msg.IndexOf("GitHub", StringComparison.Ordinal));
                                // 守卫的专属标记是「本地记录的安装包哈希」；官方摘要不符的文案里才出现「GitHub 公布」
                                if (msg.IndexOf("本地记录的安装包哈希", StringComparison.Ordinal) >= 0)
                                    verdict = "OK(" + inner.GetType().Name + ")";
                                else
                                    verdict = "FAIL";
                            }
                            Console.WriteLine("RESULT sidecar_guard=" + verdict);

                            // 清掉伪造旁注与残留 zip，避免污染后续用例（否则之后的下载都会被守卫拒绝）
                            try { File.Delete(target3 + ".sha256"); } catch { }
                            try { if (File.Exists(target3)) File.Delete(target3); } catch { }
                            return 0;
                        }

                    case "dirty":
                        {
                            // 旧版本留下的脏缓存：sha256=null、2 小时前写入 -> 必须作废并重新联网拿到 digest
                            object live2 = Call(_release, "QueryLatest", false, progress, CancellationToken.None);
                            string asset2 = (string)Field(live2, "AssetName");
                            string version2 = (string)Field(live2, "Version");
                            string tag2 = (string)Field(live2, "Tag");
                            string url2 = (string)Field(live2, "AssetUrl");
                            long size2 = Convert.ToInt64(Field(live2, "AssetSize"));

                            string dir = (string)_installer.GetProperty("CacheDir").GetValue(null, null);
                            string path = Path.Combine(dir, "latest-release.json");
                            Directory.CreateDirectory(dir);
                            string json = "{\"asset\":\"" + asset2 + "\",\"fetchedUtcTicks\":"
                                + DateTime.UtcNow.AddHours(-2).Ticks
                                + ",\"sha256\":null,\"size\":" + size2 + ",\"tag\":\"" + tag2 + "\","
                                + "\"url\":\"" + url2 + "\",\"version\":\"" + version2 + "\"}";
                            File.WriteAllText(path, json, new UTF8Encoding(false));
                            Console.WriteLine("wrote dirty cache: sha256=null, 2h old");

                            // 清掉进程内缓存，隔离出「磁盘缓存」这一条路径（否则会直接命中内存里的刚查结果）
                            FieldInfo memField = _release.GetField("_memoryCache", BindingFlags.Static | BindingFlags.NonPublic);
                            if (memField != null) memField.SetValue(null, null);

                            object info = Call(_release, "QueryLatest", true, progress, CancellationToken.None);
                            Dump(info);

                            string afterText = File.Exists(path) ? File.ReadAllText(path) : "(deleted)";
                            Console.WriteLine("cache after: " + afterText);

                            // 真正的不变量：磁盘上不得残留「无摘要」记录（API 可用时会被重写成带摘要版本，
                            // 限流时该记录应被删除）。API 是否限流不影响这条断言。
                            bool staleNull = File.Exists(path) && File.ReadAllText(path).Contains("\"sha256\":null");
                            Console.WriteLine("RESULT dirty_no_nullcache=" + (staleNull ? "FAIL" : "OK"));
                            bool hasDigest = !string.IsNullOrEmpty((string)Field(info, "AssetSha256"));
                            Console.WriteLine("RESULT dirty_digest=" + (hasDigest ? "OK" : "SKIP"));
                            return 0;
                        }

                    case "fallback":
                        {
                            // 强制 API 失败（坏 token）-> 兜底通道：结果不得落盘，且同会话第二次查询走内存缓存
                            string dir2 = (string)_installer.GetProperty("CacheDir").GetValue(null, null);
                            string path2 = Path.Combine(dir2, "latest-release.json");
                            if (File.Exists(path2)) File.Delete(path2);
                            Environment.SetEnvironmentVariable("GITHUB_TOKEN", "invalid-token-for-test");
                            object first = Call(_release, "QueryLatest", true, progress, CancellationToken.None);
                            Dump(first);
                            Console.WriteLine("RESULT fallback_nocache=" + (File.Exists(path2) ? "FAIL" : "OK"));

                            var reuse = new One();
                            var sw = Stopwatch.StartNew();
                            object second = Call(_release, "QueryLatest", true, reuse, CancellationToken.None);
                            sw.Stop();
                            Console.WriteLine("second version=" + Field(second, "Version") +
                                              " msgs=" + reuse.Count + " elapsed_ms=" + sw.ElapsedMilliseconds);
                            Console.WriteLine("RESULT fallback_reuse=" +
                                (reuse.Count == 1 && sw.ElapsedMilliseconds < 500 ? "OK" : "FAIL"));
                            return 0;
                        }

                    case "verifycache":
                        {
                            // 用「无 digest」的 ReleaseInfo 直连 VerifyCached，验证旁注兜底
                            Type infoType = _tool.GetType("AicNoMosaic.BepInExRelease+ReleaseInfo", true);
                            object info = Activator.CreateInstance(infoType);
                            infoType.GetField("Version").SetValue(info, args[3]);
                            infoType.GetField("AssetSize").SetValue(info, long.Parse(args[4]));
                            infoType.GetField("AssetName").SetValue(info, Path.GetFileName(args[2]));
                            infoType.GetField("AssetSha256").SetValue(info, null);
                            MethodInfo m = _installer.GetMethod("VerifyCached", BindingFlags.Static | BindingFlags.NonPublic);
                            Console.WriteLine("VerifyCached(no digest)=" + m.Invoke(null, new object[] { args[2], info }));
                            return 0;
                        }

                    case "cacheinfo":
                        {
                            object info;
                            object[] pa = { null };
                            bool ok = (bool)Call(_release, "TryGetCached", pa);
                            Console.WriteLine("TryGetCached=" + ok);
                            if (ok) Dump(pa[0]);
                            return 0;
                        }

                    case "installed":
                        {
                            Console.WriteLine("installed=" + Call(_installer, "GetInstalledVersion", args[2]));
                            return 0;
                        }

                    case "web":
                        {
                            object r = Call(_installer, "InstallFromWeb", args[2], progress, CancellationToken.None);
                            DumpResult(r);
                            return 0;
                        }

                    case "zip":
                        {
                            object r = Call(_installer, "InstallFromLocalZip", args[2], args[3], progress, CancellationToken.None);
                            DumpResult(r);
                            return 0;
                        }

                    case "cached":
                        {
                            object r = Call(_installer, "InstallFromCachedZip", args[2], progress, CancellationToken.None);
                            DumpResult(r);
                            return 0;
                        }

                    case "installzip":
                        {
                            // 直连私有 InstallZip：用「期望版本」验证版本绑定校验
                            MethodInfo m = _installer.GetMethod("InstallZip", BindingFlags.Static | BindingFlags.NonPublic);
                            if (m == null) throw new InvalidOperationException("no InstallZip");
                            object r;
                            try { r = m.Invoke(null, new object[] { args[2], args[3], args[4], "测试", progress, CancellationToken.None }); }
                            catch (TargetInvocationException ex) { throw ex.InnerException ?? ex; }
                            DumpResult(r);
                            return 0;
                        }

                    case "hascache":
                        Console.WriteLine("HasCachedPackage=" + Call(_installer, "HasCachedPackage"));
                        return 0;

                    case "running":
                        Console.WriteLine("IsGameRunning=" + Call(_installer, "IsGameRunning", args[2]));
                        return 0;

                    default:
                        Console.WriteLine("modes: ver latest cacheinfo installed web zip cached hascache running");
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        private static void VerTable()
        {
            string[][] cases =
            {
                // 纯夹具：只验证比较规则，与线上实际版本无关（工具本身不预设版本）
                new[] { "v1.2.3", "1.2.3.0" },          // 缺位按 0
                new[] { "1.2.3", "1.2.4" },              // 常规大小
                new[] { "v1.2.3", "1.2.3" },             // v 前缀
                new[] { "1.2.4", "1.2.3" },              // 反向
                new[] { "1.2.10", "1.2.9" },             // 数字而非字典序
                new[] { "2.0.0-be.1", "2.0.0" },         // 预发布后缀
                new[] { "1.2.3+abc123", "1.2.3" },       // 构建元数据
                new[] { "", "0" },
            };
            foreach (string[] c in cases)
            {
                object cmp = Call(_release, "CompareVersions", c[0], c[1]);
                Console.WriteLine(("[" + c[0] + "] vs [" + c[1] + "] => " + cmp).PadRight(46) +
                                  " normA=[" + Call(_release, "NormalizeVersion", c[0]) + "]");
            }
        }

        private static void Dump(object info)
        {
            if (info == null) { Console.WriteLine("<null>"); return; }
            foreach (string f in new[] { "Version", "Tag", "AssetName", "AssetUrl", "AssetSize", "AssetSha256", "FetchedUtcTicks" })
            {
                object v = Field(info, f);
                if (f == "AssetSha256" && v != null) v = ((string)v).Substring(0, 12) + "…";
                Console.WriteLine("   " + f + " = " + v);
            }
        }

        private static void DumpResult(object r)
        {
            foreach (string f in new[] { "Version", "PreviousVersion", "Updated", "Source", "FileCount" })
                Console.WriteLine("   " + f + " = " + Field(r, f));
        }
    }
}