using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;

namespace AicNoMosaic
{
    /// <summary>
    /// BepInEx 框架的自动下载与安装（v2.7）。
    ///
    /// 玩家不再需要手动去 GitHub 下载解压：工具从官方 release 下载固定版本的
    /// Windows x64 包，先比对 SHA256（固定值，防止镜像/劫持被投毒），
    /// 再只把 winhttp.dll / doorstop_config.ini / BepInEx\ 解压进游戏目录。
    ///
    /// 网络不可达时提供两条回退：本地缓存 zip 复用、用户手动选择已下载的 zip。
    ///
    /// 关键事实（实测 5.4.23.6 的发布包结构）：
    ///   winhttp.dll / doorstop_config.ini / .doorstop_version / changelog.txt / BepInEx/core/*
    /// 因此安装只需要把前三项与 BepInEx\ 落到游戏根目录，不改动游戏本体任何文件。
    /// </summary>
    internal static class BepInExInstaller
    {
        /// <summary>固定版本：与本项目实测通过的 BepInEx 5.4.23.x 对齐。</summary>
        public const string PinVersion = "5.4.23.6";

        private const string AssetName = "BepInEx_win_x64_5.4.23.6.zip";
        private const string DownloadUrl =
            "https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip";

        /// <summary>发布包 SHA256（实测 642076 字节）。哈希不符一律拒绝写入。</summary>
        private const string ExpectedSha256 = "6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755";
        private const long ExpectedSize = 642076;

        public const string ReleasesUrl = "https://github.com/BepInEx/BepInEx/releases";

        /// <summary>允许落进游戏根目录的顶层文件（其余顶层条目忽略，避免把 changelog 塞进游戏目录）。</summary>
        private static readonly string[] RootWhitelist =
        {
            "winhttp.dll",
            "doorstop_config.ini",
            ".doorstop_version",
        };

        internal sealed class InstallResult
        {
            public string Version;
            public string Source;
            public string Note;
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

        public static string CachedZipPath
        {
            get { return Path.Combine(CacheDir, AssetName); }
        }

        /// <summary>缓存里是否已有一份完整、哈希正确的安装包。</summary>
        public static bool HasValidCache()
        {
            try
            {
                string path = CachedZipPath;
                if (!File.Exists(path)) return false;
                string sha = ComputeFileSha256(path);
                return string.Equals(sha, ExpectedSha256, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// 自动安装入口：优先用本地缓存 → 否则从 GitHub 下载并校验 → 解压落位。
        /// 完成后 BepInEx\core\BepInEx.dll 与 winhttp.dll 必须存在，否则视为失败。
        /// </summary>
        public static InstallResult InstallFromWeb(string gameRoot, IProgress<string> progress, CancellationToken token)
        {
            EnsureGameReady(gameRoot);
            string source;
            string zip = EnsureZipAvailable(progress, token, out source);
            return InstallZip(gameRoot, zip, source, progress, token);
        }

        /// <summary>本地 zip 回退：网络不可用/用户已有安装包时使用（不强制哈希，但会校验包内结构）。</summary>
        public static InstallResult InstallFromLocalZip(string gameRoot, string zipPath,
            IProgress<string> progress, CancellationToken token)
        {
            EnsureGameReady(gameRoot);
            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
                throw new InvalidOperationException("所选压缩包不存在。");

            string note = "";
            string sha = ComputeFileSha256(zipPath);
            if (string.Equals(sha, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                note = "（本地包哈希与官方 " + PinVersion + " 一致）";
            }
            else
            {
                long len = new FileInfo(zipPath).Length;
                note = "（未匹配官方哈希，按包内结构校验兜底：文件 " + len + " 字节）";
            }
            Report(progress, "正在检查本地压缩包 …");
            return InstallZip(gameRoot, zipPath, "本地 zip" + note, progress, token);
        }

        // ============================ 下载 ============================

        /// <summary>返回可用的 zip 路径：缓存命中直接复用，否则下载到缓存目录（带重试）。</summary>
        private static string EnsureZipAvailable(IProgress<string> progress, CancellationToken token, out string source)
        {
            if (HasValidCache())
            {
                source = "本地缓存";
                Report(progress, "已找到本地缓存的 BepInEx " + PinVersion + " 安装包，跳过下载");
                return CachedZipPath;
            }

            Directory.CreateDirectory(CacheDir);
            string part = CachedZipPath + ".part";
            Exception lastError = null;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    if (File.Exists(part)) File.Delete(part);
                    Report(progress, "正在下载 BepInEx " + PinVersion + "（第 " + attempt + "/3 次）…");
                    DownloadOnce(DownloadUrl, part, progress, token);

                    string sha = ComputeFileSha256(part);
                    long size = new FileInfo(part).Length;
                    if (size != ExpectedSize || !string.Equals(sha, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(part);
                        throw new InvalidOperationException(
                            "下载内容校验失败（大小 " + size + " 字节，SHA256 " + sha + "）。\n" +
                            "可能被网络中间层篡改或下载不完整，已丢弃该文件。");
                    }

                    if (File.Exists(CachedZipPath)) File.Delete(CachedZipPath);
                    File.Move(part, CachedZipPath);
                    source = "网络下载";
                    Report(progress, "下载完成，SHA256 校验通过");
                    return CachedZipPath;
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
                "无法下载 BepInEx（已重试 3 次）：" + (lastError == null ? "未知错误" : lastError.Message) +
                "\n可尝试：①检查代理/网络能否访问 GitHub；②用真实浏览器下载 " + AssetName +
                " 后，在菜单「工具 → 从本地 zip 安装 BepInEx」离线安装。",
                lastError);
        }

        private static void DownloadOnce(string url, string destPath, IProgress<string> progress, CancellationToken token)
        {
            // net48 默认可能仍协商 TLS 1.0；GitHub release 必须 TLS 1.2+
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }

            using (var client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromMinutes(10);
                try { client.DefaultRequestHeaders.UserAgent.ParseAdd("AIC_nomosaic_tool/" + PinVersion); } catch { }

                using (var response = client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                                             .GetAwaiter().GetResult())
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException(
                            "HTTP " + (int)response.StatusCode + " " + response.ReasonPhrase + "（" + url + "）");
                    }

                    long total = response.Content.Headers.ContentLength ?? ExpectedSize;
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
                                Report(progress, "正在下载 BepInEx " + PinVersion + " … " + percent + "%");
                            }
                        }
                    }
                }
            }
        }

        // ============================ 解压/落位 ============================

        private static InstallResult InstallZip(string gameRoot, string zipPath, string source,
            IProgress<string> progress, CancellationToken token)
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

                Report(progress, "正在写入游戏目录（" + extracted + " 个文件）…");
                CopyTree(tempDir, gameRoot, token);

                Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "plugins"));
                Directory.CreateDirectory(Path.Combine(gameRoot, "BepInEx", "config"));

                if (!File.Exists(Path.Combine(gameRoot, "winhttp.dll")) ||
                    !BepInExDeployer.IsFrameworkPresent(gameRoot))
                {
                    throw new InvalidOperationException(
                        "写入后校验失败：winhttp.dll 或 BepInEx\\core\\BepInEx.dll 缺失。\n" +
                        "请确认游戏目录可写（Program Files 等受保护目录需要以管理员运行本工具）。");
                }

                return new InstallResult
                {
                    Version = PinVersion,
                    Source = source,
                    FileCount = extracted,
                    Note = "",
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
            {
                CopyTree(dir, Path.Combine(toDir, Path.GetFileName(dir)), token);
            }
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
            if (GameFiles.IsFileInUse(GameFiles.AssemblyPath(gameRoot)))
                throw new InvalidOperationException("游戏正在运行，请先关闭游戏再安装 BepInEx。");
            string winhttp = Path.Combine(gameRoot, "winhttp.dll");
            if (File.Exists(winhttp) && GameFiles.IsFileInUse(winhttp))
                throw new InvalidOperationException("winhttp.dll 被占用（游戏正在运行），请关闭游戏后重试。");
        }

        private static void EnsureGameClosed(string gameRoot)
        {
            if (GameFiles.IsFileInUse(GameFiles.AssemblyPath(gameRoot)))
                throw new InvalidOperationException("游戏正在运行，请先关闭游戏再安装 BepInEx。");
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
