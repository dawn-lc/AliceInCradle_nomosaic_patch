using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace AicNoMosaic
{
    /// <summary>
    /// BepInEx 最新正式版的发现与查询。
    ///
    /// 设计原则：**代码里不出现任何具体版本号或哈希** —— 版本、资源名、大小、SHA256
    /// 全部在运行时从 GitHub 取：
    ///   1) 主通道 releases/latest（API，含 assets[].size 与 assets[].digest:sha256）；
    ///   2) 兜底通道：解析 releases/latest 的 302 Location 得到 tag，再按候选名探测资源
    ///      （覆盖 BepInEx 5 历史上的两种资源命名：_win_x64_ 与 _x64_）；
    ///   3) 元数据缓存：自动检查 6 小时内不重复联网；断网/限流时退化为旧缓存。
    ///
    /// 这样「装哪个版本」只由 GitHub 决定，工具自身不预设版本，也不会因为上游发新版而过期。
    /// </summary>
    internal static class BepInExRelease
    {
        public const string RepoOwner = "BepInEx";
        public const string RepoName = "BepInEx";
        public const string ApiLatest = "https://api.github.com/repos/BepInEx/BepInEx/releases/latest";
        public const string LatestPage = "https://github.com/BepInEx/BepInEx/releases/latest";
        public const string ReleasesPage = "https://github.com/BepInEx/BepInEx/releases";

        /// <summary>自动检查的最短联网间隔（同一版本信息在此时间内直接复用缓存）。</summary>
        public static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

        /// <summary>无 digest 的兜底结果只在内存里短期复用，绝不写盘（否则会把「无摘要」状态固化数小时）。</summary>
        private static readonly TimeSpan MemoryTtl = TimeSpan.FromMinutes(10);

        /// <summary>历史脏缓存（sha256 为空）的容忍期：超过当作废，重新联网。</summary>
        private static readonly TimeSpan DigestlessGrace = TimeSpan.FromMinutes(15);

        /// <summary>进程内缓存：只有拿不到 digest 的探测结果用得到，避免同一会话反复探测 GitHub。</summary>
        /// <remarks>internal 而非 private：测试需要置空它来单独验证磁盘缓存这条路径。</remarks>
        internal static ReleaseInfo _memoryCache;

        private const string CacheFileName = "latest-release.json";

        // ============================ 数据模型 ============================

        /// <summary>一次查询得到的「最新版」描述（也用作磁盘缓存格式）。</summary>
        [DataContract]
        internal sealed class ReleaseInfo
        {
            [DataMember(Name = "version")]
            public string Version;          // 归一化版本（点分数字，已去掉 v 前缀与后缀）

            [DataMember(Name = "tag")]
            public string Tag;              // 原始 tag（含 v 前缀与可能的后缀）

            [DataMember(Name = "asset")]
            public string AssetName;        // 资源文件名

            [DataMember(Name = "url")]
            public string AssetUrl;

            [DataMember(Name = "size")]
            public long AssetSize;

            [DataMember(Name = "sha256")]
            public string AssetSha256;      // API 未提供 digest 时为 null

            [DataMember(Name = "fetchedUtcTicks")]
            public long FetchedUtcTicks;

            public DateTime FetchedAt
            {
                get
                {
                    try { return new DateTime(FetchedUtcTicks, DateTimeKind.Utc); }
                    catch { return DateTime.MinValue; }
                }
            }

            public string Describe()
            {
                return Version + "（" + AssetName + "，" + AssetSize + " 字节）";
            }
        }

#pragma warning disable 0649   // 字段由 DataContractJsonSerializer 反射填充
        [DataContract]
        private sealed class GhRelease
        {
            [DataMember(Name = "tag_name")] public string TagName;
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "draft")] public bool Draft;
            [DataMember(Name = "prerelease")] public bool Prerelease;
            [DataMember(Name = "assets")] public GhAsset[] Assets;
        }

        [DataContract]
        private sealed class GhAsset
        {
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "size")] public long Size;
            [DataMember(Name = "digest")] public string Digest;
            [DataMember(Name = "state")] public string State;
            [DataMember(Name = "browser_download_url")] public string DownloadUrl;
        }
#pragma warning restore 0649

        /// <summary>查询失败（含限流标记，UI 据此给不同提示）。</summary>
        internal sealed class ReleaseQueryException : Exception
        {
            public bool RateLimited { get; private set; }

            public ReleaseQueryException(string message, bool rateLimited, Exception inner)
                : base(message, inner)
            {
                RateLimited = rateLimited;
            }
        }

        // ============================ 对外入口 ============================

        /// <summary>
        /// 取最新正式版信息。
        /// <paramref name="allowStaleCache"/>=true（自动检查用）时，缓存 6 小时内不联网；
        /// 无论何种模式，联网失败都会尽量退回缓存，最后才抛错。
        /// </summary>
        public static ReleaseInfo QueryLatest(bool allowStaleCache, IProgress<string> progress, CancellationToken token)
        {
            // 进程内缓存仅服务「刚探测过但拿不到 digest」的场景；带摘要的元数据另有磁盘缓存
            if (allowStaleCache && _memoryCache != null && DateTime.UtcNow - _memoryCache.FetchedAt <= MemoryTtl)
            {
                Report(progress, "复用 " + AgeText(_memoryCache) + "查询到的版本信息（" + _memoryCache.Version + "）");
                return _memoryCache;
            }

            ReleaseInfo cached;
            bool hasCache = TryGetCached(out cached);

            // 旧版本把「探测结果（无 digest）」也写进了磁盘缓存，会让 6 小时内一直拿不到官方 SHA256。
            // 这类记录只在 DigestlessGrace 内可用于显示版本，超期直接作废并重新联网。
            if (hasCache && string.IsNullOrEmpty(cached.AssetSha256) &&
                DateTime.UtcNow - cached.FetchedAt > DigestlessGrace)
            {
                DropCacheFile();
                cached = null;
                hasCache = false;
                Report(progress, "清除过期的无摘要缓存，重新联网查询…");
            }

            if (allowStaleCache && hasCache && DateTime.UtcNow - cached.FetchedAt <= CacheTtl)
            {
                Report(progress, "使用 " + AgeText(cached) + "缓存的版本信息（" + cached.Version + "）");
                return cached;
            }

            Exception apiError = null;
            bool rateLimited = false;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    ReleaseInfo info = FetchFromApi(progress, token);
                    SaveCache(info);
                    _memoryCache = null;
                    return info;
                }
                catch (ReleaseQueryException ex)
                {
                    apiError = ex;
                    if (ex.RateLimited)
                    {
                        rateLimited = true;
                        break;   // 限流重试无意义，直接走兜底
                    }
                }
                catch (Exception ex)
                {
                    apiError = ex;
                }

                if (attempt < 3) Thread.Sleep(1200 * attempt);
            }

            Exception probeError;
            try
            {
                ReleaseInfo info = ProbeFromRedirect(progress, token);

                // 探测结果没有官方 digest：不落盘，只放进程内；
                // 若磁盘上已有同版本的带 digest 记录，优先沿用（不能拿 null 覆盖可信摘要）。
                _memoryCache = info;
                if (hasCache && !string.IsNullOrEmpty(cached.AssetSha256) &&
                    CompareVersions(cached.Version, info.Version) == 0)
                {
                    Report(progress, "探测到 " + info.Version + "，沿用缓存里的官方 SHA256");
                    return cached;
                }

                Report(progress, "未取到 GitHub 官方 SHA256，改用大小 + 包内版本绑定校验");
                return info;
            }
            catch (Exception ex)
            {
                probeError = ex;
            }

            if (hasCache)
            {
                Report(progress, "在线检查失败，改用 " + AgeText(cached) + "缓存的版本信息（" + cached.Version + "）");
                return cached;
            }

            string detail = (apiError == null ? "" : "\n· " + apiError.Message) +
                            (probeError == null ? "" : "\n· " + probeError.Message);
            throw new ReleaseQueryException(
                "无法获取 BepInEx 最新版本信息（GitHub 不可达或接口受限）。" + detail +
                (rateLimited ? "\n可设置环境变量 GITHUB_TOKEN 提高 GitHub API 限额，或稍后重试。" : "") +
                "\n也可用菜单「工具 → 从本地 zip 安装 BepInEx…」离线安装。",
                rateLimited,
                apiError ?? probeError);
        }

        /// <summary>只读缓存（不联网）。</summary>
        public static bool TryGetCached(out ReleaseInfo info)
        {
            info = null;
            try
            {
                string path = CachePath;
                if (!File.Exists(path)) return false;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var serializer = new DataContractJsonSerializer(typeof(ReleaseInfo));
                    info = serializer.ReadObject(fs) as ReleaseInfo;
                }
                if (info == null || string.IsNullOrEmpty(info.Version) || string.IsNullOrEmpty(info.AssetName))
                {
                    info = null;
                    return false;
                }
                return true;
            }
            catch
            {
                info = null;
                return false;
            }
        }

        // ============================ 通道 1：API ============================

        private static ReleaseInfo FetchFromApi(IProgress<string> progress, CancellationToken token)
        {
            Report(progress, "正在查询 BepInEx 最新版本 …");

            using (HttpClient client = CreateClient(TimeSpan.FromSeconds(45)))
            {
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json");

                using (HttpResponseMessage resp = client
                    .GetAsync(ApiLatest, HttpCompletionOption.ResponseContentRead, token)
                    .GetAwaiter().GetResult())
                {
                    string body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                    if (!resp.IsSuccessStatusCode)
                    {
                        int code = (int)resp.StatusCode;
                        bool rate = code == 403 || code == 429;
                        throw new ReleaseQueryException(
                            "GitHub API 返回 " + code + " " + resp.ReasonPhrase + RateHint(resp),
                            rate, null);
                    }

                    GhRelease release = ParseJson<GhRelease>(body);
                    if (release == null || string.IsNullOrEmpty(release.TagName))
                        throw new ReleaseQueryException("GitHub API 返回内容里没有 tag_name。", false, null);
                    if (release.Draft || release.Prerelease)
                        throw new ReleaseQueryException(
                            "GitHub 把 " + release.TagName + " 标记为草稿/预发布，不作为最新正式版。", false, null);

                    GhAsset asset = PickAsset(release);
                    if (asset == null)
                        throw new ReleaseQueryException(
                            "最新版 " + release.TagName + " 里找不到 Windows x64 的 zip 资源。", false, null);

                    var info = new ReleaseInfo
                    {
                        Version = NormalizeVersion(release.TagName),
                        Tag = release.TagName,
                        AssetName = asset.Name,
                        AssetUrl = asset.DownloadUrl,
                        AssetSize = asset.Size,
                        AssetSha256 = ParseDigest(asset.Digest),
                        FetchedUtcTicks = DateTime.UtcNow.Ticks,
                    };

                    if (string.IsNullOrEmpty(info.Version) || string.IsNullOrEmpty(info.AssetUrl) || info.AssetSize <= 0)
                        throw new ReleaseQueryException("最新版信息不完整（版本/下载地址/大小）。", false, null);

                    Report(progress, "最新版：" + info.Version);
                    return info;
                }
            }
        }

        /// <summary>资源选择规则（只认规则，不认写死的文件名）。</summary>
        private static GhAsset PickAsset(GhRelease release)
        {
            if (release.Assets == null) return null;

            GhAsset best = null;
            int bestRank = int.MaxValue;

            foreach (GhAsset asset in release.Assets)
            {
                if (asset == null) continue;
                string name = asset.Name ?? "";
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                if (asset.Size <= 0 || string.IsNullOrEmpty(asset.DownloadUrl)) continue;
                if (!string.IsNullOrEmpty(asset.State) &&
                    !string.Equals(asset.State, "uploaded", StringComparison.OrdinalIgnoreCase)) continue;

                string lower = name.ToLowerInvariant();
                if (lower.Contains("patcher")) continue;                 // 补丁包，不是运行框架
                if (lower.Contains("x86")) continue;                     // 32 位（游戏本体是 x64）
                if (lower.Contains("linux") || lower.Contains("macos") ||
                    lower.Contains("unix") || lower.Contains("osx")) continue;
                if (lower.Contains("_be") || lower.Contains("bleeding")) continue;   // bleeding-edge

                int rank;
                if (lower.StartsWith("bepinex_win_x64_", StringComparison.Ordinal)) rank = 0;
                else if (lower.StartsWith("bepinex_x64_", StringComparison.Ordinal)) rank = 1;
                else continue;                                            // 其它命名一律不认

                if (rank < bestRank)
                {
                    bestRank = rank;
                    best = asset;
                }
            }

            return best;
        }

        /// <summary>GitHub 资源 digest（"sha256:…"）。格式异常直接拒绝，避免静默降级校验强度。</summary>
        private static string ParseDigest(string digest)
        {
            if (string.IsNullOrEmpty(digest)) return null;
            string value = digest.Trim();
            const string prefix = "sha256:";
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new ReleaseQueryException("GitHub 返回的哈希算法不受支持：" + value, false, null);
            string hex = value.Substring(prefix.Length).Trim().ToLowerInvariant();
            if (hex.Length != 64 || !IsHex(hex))
                throw new ReleaseQueryException("GitHub 返回的资源哈希格式异常：" + value, false, null);
            return hex;
        }

        // ============================ 通道 2：重定向 + 探测 ============================

        /// <summary>API 受限时的兜底：解析 releases/latest 的 302 得到 tag，再探测真实资源名。</summary>
        private static ReleaseInfo ProbeFromRedirect(IProgress<string> progress, CancellationToken token)
        {
            Report(progress, "API 受限，改用 releases/latest 重定向探测 …");

            string tag = null;
            using (var handler = new HttpClientHandler { AllowAutoRedirect = false })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) })
            {
                try { client.DefaultRequestHeaders.UserAgent.ParseAdd("AIC_nomosaic_tool"); } catch { }

                using (HttpResponseMessage resp = client
                    .GetAsync(LatestPage, HttpCompletionOption.ResponseHeadersRead, token)
                    .GetAwaiter().GetResult())
                {
                    Uri location = resp.Headers.Location;
                    if (location == null)
                        throw new InvalidOperationException(
                            "releases/latest 未返回重定向（HTTP " + (int)resp.StatusCode + "）。");

                    string abs = location.IsAbsoluteUri
                        ? location.ToString()
                        : new Uri(new Uri(LatestPage), location).ToString();
                    const string marker = "/releases/tag/";
                    int at = abs.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (at < 0)
                        throw new InvalidOperationException("无法从重定向地址解析版本标签：" + abs);
                    tag = abs.Substring(at + marker.Length).Trim('/', ' ');
                }
            }

            if (string.IsNullOrEmpty(tag))
                throw new InvalidOperationException("重定向地址里没有版本标签。");

            string version = NormalizeVersion(tag);
            if (string.IsNullOrEmpty(version))
                throw new InvalidOperationException("版本标签无法归一化：" + tag);

            // BepInEx 历史上资源命名有两种（_win_x64_<v>.zip 与 _x64_<v>.0.zip），所以逐个探测而不是拼死一个名字
            string[] candidates =
            {
                "BepInEx_win_x64_" + version + ".zip",
                "BepInEx_x64_" + version + ".zip",
                "BepInEx_win_x64_" + version + ".0.zip",
                "BepInEx_x64_" + version + ".0.zip",
            };

            foreach (string assetName in candidates)
            {
                string url = "https://github.com/BepInEx/BepInEx/releases/download/" + tag + "/" + assetName;
                long size = ProbeSize(url, token);
                if (size > 0)
                {
                    Report(progress, "最新版：" + version + "（探测到资源 " + assetName + "）");
                    return new ReleaseInfo
                    {
                        Version = version,
                        Tag = tag,
                        AssetName = assetName,
                        AssetUrl = url,
                        AssetSize = size,
                        AssetSha256 = null,          // 兜底通道拿不到官方 digest，改由大小+结构+版本绑定校验
                        FetchedUtcTicks = DateTime.UtcNow.Ticks,
                    };
                }
            }

            throw new InvalidOperationException("探测不到 " + tag + " 的 Windows x64 资源（候选文件名均不可用）。");
        }

        /// <summary>探测资源是否存在并取字节数：先 HEAD，失败再用 Range 请求读 Content-Range。</summary>
        private static long ProbeSize(string url, CancellationToken token)
        {
            try
            {
                using (HttpClient client = CreateClient(TimeSpan.FromSeconds(30)))
                using (var req = new HttpRequestMessage(HttpMethod.Head, url))
                using (HttpResponseMessage resp = client.SendAsync(req, token).GetAwaiter().GetResult())
                {
                    if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength > 0)
                        return resp.Content.Headers.ContentLength.Value;
                }
            }
            catch { }

            try
            {
                using (HttpClient client = CreateClient(TimeSpan.FromSeconds(30)))
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.Range = new RangeHeaderValue(0, 0);
                    using (HttpResponseMessage resp = client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token)
                                                             .GetAwaiter().GetResult())
                    {
                        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 206) return 0;
                        if (resp.Content.Headers.ContentRange != null && resp.Content.Headers.ContentRange.HasLength)
                            return resp.Content.Headers.ContentRange.Length.Value;
                        if (resp.Content.Headers.ContentLength > 0)
                            return resp.Content.Headers.ContentLength.Value;
                    }
                }
            }
            catch { }

            return 0;
        }

        // ============================ 版本比较 ============================

        /// <summary>去掉 v 前缀、预发布/构建元数据，只留点分数字。</summary>
        public static string NormalizeVersion(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Trim();
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s.Substring(1);
            int cut = s.IndexOfAny(new[] { '-', '+', ' ', '\t' });
            if (cut >= 0) s = s.Substring(0, cut);
            return s.Trim();
        }

        /// <summary>点分数字比较；缺位按 0 处理（"1.2.3" 与 "1.2.3.0" 视为相等）。</summary>
        public static int CompareVersions(string a, string b)
        {
            string[] pa = NormalizeVersion(a).Split('.');
            string[] pb = NormalizeVersion(b).Split('.');
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int va = i < pa.Length ? ParsePart(pa[i]) : 0;
                int vb = i < pb.Length ? ParsePart(pb[i]) : 0;
                if (va != vb) return va < vb ? -1 : 1;
            }
            return 0;
        }

        private static int ParsePart(string part)
        {
            int value;
            return int.TryParse((part ?? "").Trim(), out value) ? value : 0;
        }

        // ============================ 基础设施 ============================

        private static string CachePath
        {
            get { return Path.Combine(BepInExInstaller.CacheDir, CacheFileName); }
        }

        private static void SaveCache(ReleaseInfo info)
        {
            // 只缓存「带官方 SHA256」的元数据：无摘要记录一旦落盘，会在 CacheTtl 内把校验强度降级
            if (info == null || string.IsNullOrEmpty(info.AssetSha256))
            {
                DropCacheFile();
                return;
            }

            try
            {
                Directory.CreateDirectory(BepInExInstaller.CacheDir);
                string path = CachePath;
                string temp = path + ".tmp";
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    new DataContractJsonSerializer(typeof(ReleaseInfo)).WriteObject(fs, info);
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }
            catch { }   // 缓存写失败不影响安装
        }

        /// <summary>删除磁盘缓存（用于清理无摘要的历史记录）。</summary>
        private static void DropCacheFile()
        {
            try
            {
                string path = CachePath;
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }

            var client = new HttpClient { Timeout = timeout };
            try { client.DefaultRequestHeaders.UserAgent.ParseAdd("AIC_nomosaic_tool"); } catch { }

            string token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrEmpty(token))
            {
                try { client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim()); }
                catch { }
            }
            return client;
        }

        private static T ParseJson<T>(string json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var ms = new MemoryStream(bytes))
            {
                var serializer = new DataContractJsonSerializer(typeof(T));
                return serializer.ReadObject(ms) as T;
            }
        }

        private static string RateHint(HttpResponseMessage resp)
        {
            try
            {
                if (resp.Headers.RetryAfter != null && resp.Headers.RetryAfter.Delta != null)
                    return "（限流，建议 " + Math.Max(1, (int)resp.Headers.RetryAfter.Delta.Value.TotalMinutes) + " 分钟后再试）";
                foreach (var header in resp.Headers)
                {
                    if (!string.Equals(header.Key, "X-RateLimit-Reset", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (string raw in header.Value)
                    {
                        long epoch;
                        if (!long.TryParse(raw.Trim(), out epoch)) continue;
                        double minutes = (new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                            .AddSeconds(epoch) - DateTime.UtcNow).TotalMinutes;
                        return "（GitHub API 限流，" + Math.Max(1, (int)Math.Ceiling(minutes)) + " 分钟后恢复；可设 GITHUB_TOKEN）";
                    }
                }
            }
            catch { }
            return "（GitHub API 限流，可设 GITHUB_TOKEN 或稍后重试）";
        }

        private static bool IsHex(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        private static string AgeText(ReleaseInfo info)
        {
            try
            {
                TimeSpan age = DateTime.UtcNow - info.FetchedAt;
                if (age.TotalMinutes < 1) return "刚刚";
                if (age.TotalHours < 1) return ((int)age.TotalMinutes) + " 分钟前";
                if (age.TotalDays < 1) return ((int)age.TotalHours) + " 小时前";
                return ((int)age.TotalDays) + " 天前";
            }
            catch { return "此前"; }
        }

        private static void Report(IProgress<string> progress, string message)
        {
            if (progress == null) return;
            try { progress.Report(message); } catch { }
        }
    }
}
