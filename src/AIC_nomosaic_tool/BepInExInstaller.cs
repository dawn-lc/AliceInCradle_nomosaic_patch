using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;

namespace AicNoMosaic
{
    /// <summary>
    /// BepInEx 框架的安装（v2.8：始终安装 GitHub 最新正式版）。
    ///
    /// 代码里不写任何具体版本号、资源名或哈希：版本与资源由 <see cref="BepInExRelease"/> 运行时查得，
    /// 完整性校验按「GitHub 官方 digest → 大小 + 包结构 + 版本绑定 → 缓存旁注哈希」三级退让。
    ///
    /// 发布包结构（BepInEx 5 的 Windows x64 包）：
    ///   winhttp.dll / doorstop_config.ini / .doorstop_version / changelog.txt / BepInEx/core/*
    /// 只把前三项与 BepInEx\ 落到游戏根，不改动游戏本体任何文件；BepInEx\config 与 plugins\ 不覆盖。
    /// </summary>
    internal static class BepInExInstaller
    {
        /// <summary>允许落进游戏根目录的顶层文件（其余顶层条目忽略，避免把 changelog 塞进游戏目录）。</summary>
        private static readonly string[] RootWhitelist =
        {
            "winhttp.dll",
            "doorstop_config.ini",
            ".doorstop_version",
        };

        /// <summary>缓存中最多保留几个版本的安装包（按写入时间淘汰旧的）。</summary>
        private const int CacheKeep = 3;

        internal sealed class InstallResult
        {
            public string Version;          // 实际安装的版本（从包内 BepInEx.dll 读出）
            public string PreviousVersion;  // 安装前盘上的版本（无则空）
            public bool Updated;            // 是否为升级（新版本 > 旧版本）
            public string Source;           // 来源描述（GitHub 最新版 / 本地缓存 / 本地 zip）
            public int FileCount;
        }

        public static string CacheDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AIC_NoMosaic", "cache");
            }
        }

        // ============================ 已装版本 ============================

        /// <summary>
        /// 读游戏目录里已安装的 BepInEx 版本（BepInEx\core\BepInEx.dll 的版本资源）。
        /// 读不出返回空串 —— 调用方必须把「空」当成「版本未知」，不要当成最新。
        /// </summary>
        public static string GetInstalledVersion(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot)) return "";
            try
            {
                string dll = Path.Combine(gameRoot, "BepInEx", "core", "BepInEx.dll");
                if (!File.Exists(dll)) return "";

                FileVersionInfo info = FileVersionInfo.GetVersionInfo(dll);

                string text = BepInExRelease.NormalizeVersion(info.FileVersion);
                if (IsUsable(text)) return text;

                text = BepInExRelease.NormalizeVersion(info.ProductVersion);
                if (IsUsable(text)) return text;

                string numeric = info.FileMajorPart + "." + info.FileMinorPart + "." +
                                 info.FileBuildPart + "." + info.FilePrivatePart;
                text = BepInExRelease.NormalizeVersion(numeric);
                if (IsUsable(text)) return text;

                return "";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>0.0.0.0 / 空串 这类占位版本不算有效版本。</summary>
        private static bool IsUsable(string version)
        {
            if (string.IsNullOrEmpty(version)) return false;
            bool hasDigit = false;
            for (int i = 0; i < version.Length; i++)
            {
                char c = version[i];
                if (char.IsDigit(c)) { hasDigit = true; continue; }
                if (c != '.') return false;   // 只接受点分数字
            }
            if (!hasDigit) return false;
            if (BepInExRelease.CompareVersions(version, "0.0.0.0") == 0) return false;
            return true;
        }

        // ============================ 对外入口 ============================

        /// <summary>查最新版并安装（一次性入口，测试/兼容用）。</summary>
        public static InstallResult InstallFromWeb(string gameRoot, IProgress<string> progress, CancellationToken token)
        {
            EnsureGameReady(gameRoot);
            BepInExRelease.ReleaseInfo info = BepInExRelease.QueryLatest(false, progress, token);
            return Install(gameRoot, info, progress, token);
        }

        /// <summary>按已知的最新版信息安装：缓存命中直接用，否则下载并校验。</summary>
        public static InstallResult Install(string gameRoot, BepInExRelease.ReleaseInfo info,
            IProgress<string> progress, CancellationToken token)
        {
            EnsureGameReady(gameRoot);
            if (info == null) throw new InvalidOperationException("没有可安装的版本信息。");

            string zip = EnsurePackage(info, progress, token);
            InstallResult result = InstallZip(gameRoot, zip, info.Version,
                "GitHub 最新版 " + info.Version, progress, token);
            PruneCache(CacheKeep);
            return result;
        }

        /// <summary>本地 zip 回退：网络不可用/用户已有安装包时使用（版本从包内读，不写死）。</summary>
        public static InstallResult InstallFromLocalZip(string gameRoot, string zipPath,
            IProgress<string> progress, CancellationToken token)
        {
            EnsureGameReady(gameRoot);
            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
                throw new InvalidOperationException("所选压缩包不存在。");

            Report(progress, "正在检查本地压缩包 …");
            return InstallZip(gameRoot, zipPath, null,
                "本地 zip（" + Path.GetFileName(zipPath) + "）", progress, token);
        }

        /// <summary>完全离线时用缓存里的安装包（版本取自缓存旁注/包内）。</summary>
        public static InstallResult InstallFromCachedZip(string gameRoot,
            IProgress<string> progress, CancellationToken token)
        {
            EnsureGameReady(gameRoot);
            string path;
            string version;
            if (!TryFindNewestCached(out path, out version))
                throw new InvalidOperationException("本地缓存里没有可用的 BepInEx 安装包，请联网安装或改用本地 zip。");

            return InstallZip(gameRoot, path, string.IsNullOrEmpty(version) ? null : version,
                "本地缓存 " + (string.IsNullOrEmpty(version) ? Path.GetFileName(path) : version),
                progress, token);
        }

        /// <summary>缓存里是否已有可用安装包（离线安装入口的可用性判断）。</summary>
        public static bool HasCachedPackage()
        {
            string path;
            string version;
            return TryFindNewestCached(out path, out version);
        }

        // ============================ 下载 ============================

        /// <summary>返回可用的 zip 路径：缓存有效直接复用，否则下载到缓存目录（带重试）。</summary>
        private static string EnsurePackage(BepInExRelease.ReleaseInfo info,
            IProgress<string> progress, CancellationToken token)
        {
            Directory.CreateDirectory(CacheDir);
            CleanupPartials();

            string target = Path.Combine(CacheDir, SanitizeFileName(info.AssetName));
            if (VerifyCached(target, info))
            {
                EnsureSidecar(target, info);   // 考量: digest 校验通过也补写旁注，便于日后无 digest/离线时复用
                Report(progress, "已找到本地缓存的 BepInEx " + info.Version + "，跳过下载");
                return target;
            }

            string part = target + ".part";
            Exception lastError = null;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    TryDelete(part);
                    Report(progress, "正在下载 BepInEx " + info.Version + "（第 " + attempt + "/3 次）…");
                    DownloadOnce(info, part, progress, token);

                    long size = new FileInfo(part).Length;
                    if (info.AssetSize > 0 && size != info.AssetSize)
                        throw new InvalidOperationException(
                            "下载大小不符（期望 " + info.AssetSize + " 字节，实际 " + size + " 字节），文件不完整。");

                    string sha = ComputeFileSha256(part);
                    if (!string.IsNullOrEmpty(info.AssetSha256) &&
                        !string.Equals(sha, info.AssetSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "下载内容 SHA256 与 GitHub 公布的不一致（" + sha + "），已丢弃。");
                    }

                    if (string.IsNullOrEmpty(info.AssetSha256))
                    {
                        // 没有官方 digest 时，若本地旁注记录过同版本安装包的哈希，就以它为准（防止被悄悄替换）
                        string priorSha;
                        string priorVersion;
                        if (TryReadSidecar(target, out priorSha, out priorVersion) &&
                            BepInExRelease.CompareVersions(priorVersion, info.Version) == 0 &&
                            !string.Equals(priorSha, sha, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                "下载内容的 SHA256 与本地记录的安装包哈希不一致（" + sha + "），已丢弃重试。");
                        }
                    }

                    TryDelete(target);
                    File.Move(part, target);
                    WriteSidecar(target, sha, info);
                    Report(progress, "下载完成，校验通过");
                    return target;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    TryDelete(part);
                    if (ex is OperationCanceledException) throw;
                    if (attempt < 3) Thread.Sleep(1500 * attempt);
                }
            }

            throw new InvalidOperationException(
                "无法下载 BepInEx " + info.Version + "（已重试 3 次）：" +
                (lastError == null ? "未知错误" : lastError.Message) +
                "\n可尝试：①检查代理/网络能否访问 GitHub 或设置 GITHUB_TOKEN；" +
                "②在菜单「工具 → 从本地 zip 安装 BepInEx…」离线安装。",
                lastError);
        }

        private static void DownloadOnce(BepInExRelease.ReleaseInfo info, string destPath,
            IProgress<string> progress, CancellationToken token)
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                try { client.DefaultRequestHeaders.UserAgent.ParseAdd("AIC_nomosaic_tool"); } catch { }

                using (var response = client
                    .GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, token)
                    .GetAwaiter().GetResult())
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(
                            "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase + "（" + info.AssetUrl + "）");
                    }

                    long total = response.Content.Headers.ContentLength ?? info.AssetSize;
                    int lastPercent = -1;

                    using (Stream src = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buffer = new byte[64 * 1024];
                        long read = 0;
                        int n;
                        while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            dst.Write(buffer, 0, n);
                            read += n;

                            int percent = (int)Math.Min(100, read * 100 / Math.Max(1, total));
                            if (percent != lastPercent && percent % 10 == 0)
                            {
                                lastPercent = percent;
                                Report(progress, "正在下载 BepInEx " + info.Version + " … " + percent + "%");
                            }
                        }
                    }
                }
            }
        }

        // ============================ 缓存校验 ============================

        private static bool VerifyCached(string path, BepInExRelease.ReleaseInfo info)
        {
            try
            {
                if (!File.Exists(path)) return false;

                long size = new FileInfo(path).Length;
                if (info.AssetSize > 0 && size != info.AssetSize) return false;

                string sha = ComputeFileSha256(path);

                if (!string.IsNullOrEmpty(info.AssetSha256))
                    return string.Equals(sha, info.AssetSha256, StringComparison.OrdinalIgnoreCase);

                // API 未给 digest：要求与首次下载时记录的旁注哈希一致（缓存内容不得被替换）
                string sidecarSha;
                string sidecarVersion;
                if (!TryReadSidecar(path, out sidecarSha, out sidecarVersion)) return false;
                if (!string.Equals(sha, sidecarSha, StringComparison.OrdinalIgnoreCase)) return false;
                return BepInExRelease.CompareVersions(sidecarVersion, info.Version) == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>旁注缺失/版本不符时补写（内容取自当前文件实测哈希）。</summary>
        private static void EnsureSidecar(string zipPath, BepInExRelease.ReleaseInfo info)
        {
            try
            {
                string sha;
                string version;
                if (TryReadSidecar(zipPath, out sha, out version) &&
                    BepInExRelease.CompareVersions(version, info.Version) == 0)
                {
                    return;
                }
                WriteSidecar(zipPath, ComputeFileSha256(zipPath), info);
            }
            catch { }
        }

        private static void WriteSidecar(string zipPath, string sha256, BepInExRelease.ReleaseInfo info)
        {
            try
            {
                File.WriteAllText(zipPath + ".sha256",
                    sha256 + "\n" + (info.AssetName ?? "") + "\n" + (info.Version ?? "") + "\n" +
                    DateTime.UtcNow.Ticks + "\n");
            }
            catch { }
        }

        private static bool TryReadSidecar(string zipPath, out string sha256, out string version)
        {
            sha256 = null;
            version = null;
            try
            {
                string path = zipPath + ".sha256";
                if (!File.Exists(path)) return false;
                string[] lines = File.ReadAllLines(path);
                if (lines.Length < 3) return false;
                sha256 = lines[0].Trim();
                version = lines[2].Trim();
                return sha256.Length == 64;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryFindNewestCached(out string path, out string version)
        {
            path = null;
            version = null;
            try
            {
                if (!Directory.Exists(CacheDir)) return false;
                FileInfo[] files = new DirectoryInfo(CacheDir).GetFiles("*.zip");
                Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

                foreach (FileInfo file in files)
                {
                    string sha;
                    string ver;
                    if (!TryReadSidecar(file.FullName, out sha, out ver)) continue;
                    if (!string.Equals(sha, ComputeFileSha256(file.FullName), StringComparison.OrdinalIgnoreCase)) continue;

                    path = file.FullName;
                    version = ver;
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void PruneCache(int keep)
        {
            try
            {
                if (!Directory.Exists(CacheDir)) return;
                FileInfo[] files = new DirectoryInfo(CacheDir).GetFiles("*.zip");
                Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (int i = keep; i < files.Length; i++)
                {
                    TryDelete(files[i].FullName);
                    TryDelete(files[i].FullName + ".sha256");
                }
            }
            catch { }
        }

        private static void CleanupPartials()
        {
            try
            {
                if (!Directory.Exists(CacheDir)) return;
                foreach (string part in Directory.GetFiles(CacheDir, "*.part"))
                {
                    // 只清理 1 小时以上的残留，避免打断并发下载
                    try
                    {
                        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(part) > TimeSpan.FromHours(1))
                            File.Delete(part);
                    }
                    catch { }
                }
            }
            catch { }
        }

        // ============================ 解压/落位 ============================

        private static InstallResult InstallZip(string gameRoot, string zipPath, string expectedVersion,
            string source, IProgress<string> progress, CancellationToken token)
        {
            EnsureGameClosed(gameRoot);

            string tempDir = Path.Combine(Path.GetTempPath(), "AIC_BepInEx_" + Guid.NewGuid().ToString("N"));
            int extracted = 0;

            try
            {
                Directory.CreateDirectory(tempDir);
                Report(progress, "正在解压 BepInEx …");

                try
                {
                    using (ZipArchive zip = ZipFile.OpenRead(zipPath))
                    {
                        foreach (ZipArchiveEntry entry in zip.Entries)
                        {
                            token.ThrowIfCancellationRequested();
                            string name = (entry.FullName ?? "").Replace('\\', '/');
                            if (name.Length == 0 || name.EndsWith("/", StringComparison.Ordinal)) continue;
                            if (!ShouldInstall(name)) continue;

                            string target = Path.GetFullPath(Path.Combine(tempDir, name));
                            if (!target.StartsWith(tempDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                continue;   // 防目录穿越

                            string dir = Path.GetDirectoryName(target);
                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                            entry.ExtractToFile(target, true);
                            extracted++;
                        }
                    }
                }
                catch (InvalidDataException)
                {
                    throw new InvalidOperationException(
                        "压缩包损坏或不是有效的 BepInEx zip（" + Path.GetFileName(zipPath) + "），请重新下载后重试。");
                }

                string coreDll = Path.Combine(tempDir, "BepInEx", "core", "BepInEx.dll");
                if (!File.Exists(coreDll))
                    throw new InvalidOperationException(
                        "这个压缩包里找不到 BepInEx\\core\\BepInEx.dll，不是 BepInEx 5 的 Windows x64 发布包。");

                // 版本绑定：包内版本必须等于要安装的版本（防「最新版元数据 + 其它包」被拼装）
                string packageVersion = GetInstalledVersion(tempDir);
                if (packageVersion.Length == 0)
                    throw new InvalidOperationException(
                        "安装包里的 BepInEx\\core\\BepInEx.dll 读不出版本，无法确认装的是哪个版本，已中止。");

                if (!string.IsNullOrEmpty(expectedVersion) &&
                    BepInExRelease.CompareVersions(packageVersion, expectedVersion) != 0)
                {
                    throw new InvalidOperationException(
                        "安装包版本（" + packageVersion + "）与目标版本（" + expectedVersion + "）不一致，已中止以免装错版本。");
                }

                string previousVersion = GetInstalledVersion(gameRoot);

                Report(progress, "正在写入游戏目录（" + extracted + " 个文件）…");
                CopyTree(tempDir, gameRoot, token);

                Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "plugins"));
                Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "config"));

                if (!File.Exists(Path.Combine(gameRoot, "winhttp.dll")))
                    throw new InvalidOperationException(
                        "写入后校验失败：winhttp.dll 不存在。\n" +
                        "请确认游戏目录可写（Program Files 等受保护目录需要以管理员运行本工具）。");

                string onDisk = GetInstalledVersion(gameRoot);
                if (onDisk.Length == 0)
                    throw new InvalidOperationException(
                        "写入后校验失败：读不到 BepInEx\\core\\BepInEx.dll 的版本，安装可能不完整。");
                if (BepInExRelease.CompareVersions(onDisk, packageVersion) != 0)
                    throw new InvalidOperationException(
                        "写入后校验失败：盘上版本 " + onDisk + " 与安装包版本 " + packageVersion + " 不一致。");

                return new InstallResult
                {
                    Version = packageVersion,
                    PreviousVersion = previousVersion,
                    Updated = previousVersion.Length > 0 &&
                              BepInExRelease.CompareVersions(packageVersion, previousVersion) > 0,
                    Source = source,
                    FileCount = extracted,
                };
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        /// <summary>顶层白名单 + BepInEx\ 子树。</summary>
        private static bool ShouldInstall(string zipEntryName)
        {
            for (int i = 0; i < RootWhitelist.Length; i++)
            {
                if (string.Equals(zipEntryName, RootWhitelist[i], StringComparison.OrdinalIgnoreCase)) return true;
            }
            return zipEntryName.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase);
        }

        private static void CopyTree(string fromDir, string toDir, CancellationToken token)
        {
            Directory.CreateDirectory(toDir);

            foreach (string file in Directory.GetFiles(fromDir))
            {
                token.ThrowIfCancellationRequested();
                string target = Path.Combine(toDir, Path.GetFileName(file));
                try
                {
                    // 已存在且内容一致时跳过，减少对自改配置/文件的扰动
                    if (File.Exists(target) && FilesEqual(file, target)) continue;
                    File.Copy(file, target, true);
                }
                catch (IOException ex)
                {
                    throw new IOException("写入 " + target + " 失败（文件可能被游戏占用）：" + ex.Message, ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new UnauthorizedAccessException(
                        "写入 " + target + " 被拒绝，请以管理员身份运行本工具，或把游戏移出 Program Files。", ex);
                }
            }

            foreach (string dir in Directory.GetDirectories(fromDir))
                CopyTree(dir, Path.Combine(toDir, Path.GetFileName(dir)), token);
        }

        private static bool FilesEqual(string a, string b)
        {
            try
            {
                var fa = new FileInfo(a);
                var fb = new FileInfo(b);
                if (fa.Length != fb.Length) return false;
                if (fa.Length > 8 * 1024 * 1024) return false;   // 大文件不做逐字节比较

                byte[] ba = File.ReadAllBytes(a);
                byte[] bb = File.ReadAllBytes(b);
                if (ba.Length != bb.Length) return false;
                for (int i = 0; i < ba.Length; i++) if (ba[i] != bb[i]) return false;
                return true;
            }
            catch { return false; }
        }

        // ============================ 校验/守卫 ============================

        private static void EnsureGameReady(string gameRoot)
        {
            if (!GameFiles.IsGameRoot(gameRoot))
                throw new InvalidOperationException("请先选择游戏目录（未找到 AliceInCradle_Data\\Managed\\Assembly-CSharp.dll）。");
            EnsureGameClosed(gameRoot);

            string winhttp = Path.Combine(gameRoot, "winhttp.dll");
            if (File.Exists(winhttp) && GameFiles.IsFileInUse(winhttp))
                throw new InvalidOperationException("winhttp.dll 被占用（游戏正在运行），请关闭游戏后重试。");
        }

        private static void EnsureGameClosed(string gameRoot)
        {
            if (GameFiles.IsFileInUse(GameFiles.AssemblyPath(gameRoot)))
                throw new InvalidOperationException("游戏正在运行，请先关闭游戏再安装 BepInEx。");
        }

        /// <summary>游戏是否正在占用（供 UI 在自动更新前判断，避免触发异常）。</summary>
        public static bool IsGameRunning(string gameRoot)
        {
            if (string.IsNullOrEmpty(gameRoot)) return false;
            try
            {
                if (GameFiles.IsFileInUse(GameFiles.AssemblyPath(gameRoot))) return true;
                string winhttp = Path.Combine(gameRoot, "winhttp.dll");
                return File.Exists(winhttp) && GameFiles.IsFileInUse(winhttp);
            }
            catch { return false; }
        }

        public static string ComputeFileSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new System.Text.StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "BepInEx.zip";
            string cleaned = name;
            foreach (char bad in Path.GetInvalidFileNameChars())
                cleaned = cleaned.Replace(bad, '_');
            return cleaned;
        }

        private static void Report(IProgress<string> progress, string message)
        {
            if (progress == null) return;
            try { progress.Report(message); } catch { }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
