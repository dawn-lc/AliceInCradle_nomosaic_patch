using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AicNoMosaic
{
    /// <summary>
    /// 维护游戏的防篡改校验清单（与 _debug.txt 同目录 StreamingAssets/）与补丁状态的一致性。
    ///
    /// 文件格式（实测 AIC 0.30 真实安装，与上游 v1.3.0 ShaRecalcWindow.h 头注释一致）：
    ///   * 路径行 + 哈希行 交替（路径相对 AliceInCradle_Data，如 "Managed/Assembly-CSharp.dll"）；
    ///   * 哈希 = 64 位小写 hex SHA256；
    ///   * 无 BOM、LF 换行、文件末尾有换行；
    ///   * 0.30 真实样本：31 条目 / 62 行 / 2824 字节，含 Managed/Assembly-CSharp.dll
    ///     与 Managed/unsafeAssem.dll（引用该清单做启动校验的程序集是 unsafeAssem.dll）。
    ///
    /// 本类职责：
    ///   * 打补丁/卸载后把 Assembly-CSharp.dll 的新 SHA256 回写到清单（**只改已有条目，绝不追加**：
    ///     清单是游戏完整性校验的输入，凭空插入未知条目反而可能触发校验失败；
    ///     真实 0.30 清单恒包含该条目，所以补齐分支在本项目里没有存在意义）；
    ///   * 首次改动前把原始清单备份为 [清单].orig，卸载还原时恢复原始哈希记录；
    ///   * 只读体检（Inspect）：逐条比对清单与磁盘实际 SHA256，供"游戏报完整性校验失败"时自查，
    ///     **不写任何文件**；
    ///   * 清单文件名双名回退：优先 _sha.txt，缺失时回退 hash.txt（防御性设计；
    ///     0.30 实测只有 _sha.txt）。
    /// 其余条目行原样保留，只重写目标键那一行。
    /// </summary>
    internal static class ShaManifest
    {
        public const string ManagedEntry = "Managed/Assembly-CSharp.dll";

        /// <summary>清单主名（0.30 实测）。</summary>
        public const string ManifestFileName = "_sha.txt";

        /// <summary>清单备名（上游兼容写法，0.30 实测不存在）。</summary>
        public const string ManifestFallbackFileName = "hash.txt";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>清单更新结果。调用方据 Updated/Unchanged 静默，其余给出可见提示。</summary>
        internal enum UpdateOutcome
        {
            Updated,         // 已改写清单（含 .orig 首次备份）
            Unchanged,       // 目标条目哈希已等于目标值，未触碰文件
            EntryMissing,    // 清单里没有该条目 —— 按约定不追加，未写入
            ManifestMissing, // 清单文件不存在（老版本游戏不做完整性校验）
            IoError,         // 读取/写回失败
        }

        /// <summary>只读体检报告（字段在 Inspect 内逐步填充，仅统计用）。</summary>
        internal sealed class ManifestReport
        {
            public bool Found;               // 清单文件存在且可解析
            public string ManifestPath;      // 实际使用的清单路径（双名回退后的结果）
            public string DataDir;           // 基准目录（AliceInCradle_Data）
            public int EntryCount;           // 条目数（路径行+哈希行成对计数）
            public int MismatchedCount;      // 哈希与磁盘不一致的条目数
            public int UnreadableCount;      // 清单里有、但文件打不开/不存在的条目数
            public int InvalidCount;         // 非法条目数（路径越界/绝对路径/哈希格式错误）
            public bool OddTrailingLine;     // 行数为奇数（末行按原样保留，不参与配对）
            public bool TargetEntryPresent;  // 清单里是否有 Managed/Assembly-CSharp.dll
            public string TargetEntryHash;   // 清单记录的该条目哈希（无则 null）
            public string TargetEntryActualHash; // 磁盘实际哈希（无/不可读则 null）
            public readonly List<string> Mismatched = new List<string>();
            public readonly List<string> Unreadable = new List<string>();
            public readonly List<string> Invalid = new List<string>();
        }

        /// <summary>明细列表最多记录多少条（避免超大清单撑爆报告文本）。</summary>
        private const int MaxDetailLines = 200;

        // ============================== 路径解析 ==============================

        /// <summary>
        /// 解析清单路径：优先 [dataDir]/_sha.txt；不存在时回退 [dataDir]/hash.txt；
        /// 两者都不存在时返回 _sha.txt 的（不存在）路径，由调用方按 ManifestMissing 处理。
        /// </summary>
        internal static string FindManifestPath(string dataDir)
        {
            string dir = dataDir ?? "";
            string primary = Path.Combine(dir, ManifestFileName);
            if (File.Exists(primary)) return primary;

            string fallback = Path.Combine(dir, ManifestFallbackFileName);
            if (File.Exists(fallback)) return fallback;

            return primary;
        }

        // ============================== 哈希计算 ==============================

        /// <summary>
        /// 计算文件 SHA256（64 位小写 hex）。文件缺失/不可读返回 null。
        /// 以 FileShare.ReadWrite|Delete 打开：游戏运行中也能体检（清单校验发生在启动期，
        /// 用户往往是在游戏已运行时才来看报告的）。
        /// </summary>
        public static string ComputeFileSha256(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                using (var sha = SHA256.Create())
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    var sb = new StringBuilder(64);
                    foreach (byte b in sha.ComputeHash(fs))
                        sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                    return sb.ToString();
                }
            }
            catch { return null; }
        }

        // ============================== 清单更新 ==============================

        /// <summary>
        /// 把 entryPath 对应条目的哈希更新为 newSha（newSha 由 ComputeFileSha256 得到，64 位 hex）。
        /// 语义：**只改不增** —— 清单没有该条目时返回 EntryMissing 且不写任何东西。
        /// 写前首次把原始清单备份为 .orig（只备份一次）；写回为 UTF-8 无 BOM + LF 原子替换。
        /// 目标哈希已等于 newSha（大小写不敏感）时返回 Unchanged，不触碰文件（保 mtime）。
        /// </summary>
        internal static UpdateOutcome UpdateEntry(string manifestPath, string entryPath, string newSha)
        {
            if (string.IsNullOrEmpty(manifestPath) || string.IsNullOrEmpty(entryPath) || newSha == null)
                return UpdateOutcome.IoError;

            if (!File.Exists(manifestPath)) return UpdateOutcome.ManifestMissing;

            string[] lines;
            try { lines = File.ReadAllLines(manifestPath, Utf8NoBom); }
            catch { return UpdateOutcome.IoError; }

            // 找目标条目（两行一组；奇数尾行不参与配对，原样保留）
            int targetPathLine = -1;
            for (int i = 0; i + 1 < lines.Length; i += 2)
            {
                if (string.Equals(lines[i].Trim(), entryPath, StringComparison.OrdinalIgnoreCase))
                {
                    targetPathLine = i;
                    break;
                }
            }
            if (targetPathLine < 0) return UpdateOutcome.EntryMissing;

            string normalized = newSha.Trim().ToLowerInvariant();
            if (string.Equals(lines[targetPathLine + 1].Trim(), normalized, StringComparison.OrdinalIgnoreCase))
                return UpdateOutcome.Unchanged;

            // ---- 首次改动前备份原始清单（.orig 若已过期则刷新）----
            string orig = manifestPath + ".orig";
            if (!File.Exists(orig))
            {
                try { File.Copy(manifestPath, orig, false); }
                catch { /* 备份失败不阻断主流程，但更新照常进行 */ }
            }
            else if (!IsSameManifestExceptTarget(manifestPath, orig))
            {
                // .orig 是旧版本清单（游戏更新过）：继续留着它会让卸载时还原出与新版本不匹配的清单，
                // 因此用当前清单覆盖备份，保证 .orig 永远对应"这份清单被改之前"的状态。
                try { File.Copy(manifestPath, orig, true); } catch { }
            }

            var result = new List<string>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                if (i == targetPathLine + 1) result.Add(normalized);   // 仅替换目标哈希行
                else result.Add(lines[i]);                              // 其余行（含路径行/奇数尾行）原样
            }

            string tmp = manifestPath + ".tmp_aic_sha";
            try
            {
                File.WriteAllText(tmp, string.Join("\n", result) + "\n", Utf8NoBom);
                File.Replace(tmp, manifestPath, null, true);
                return UpdateOutcome.Updated;
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                return UpdateOutcome.IoError;
            }
        }

        /// <summary>
        /// 从 .orig 恢复原始清单（卸载还原配套）。.orig 不存在返回 false。
        /// 若 .orig 与当前清单除目标哈希行外不一致（说明游戏更新过、备份已过期），**拒绝还原**：
        /// 拿旧版本清单覆盖新版本清单会让整份校验表错位，比不还原更危险；此时由调用方退回
        /// "只把目标条目哈希改回原 DLL 的值"。
        /// </summary>
        public static bool TryRestoreOriginal(string manifestPath)
        {
            if (string.IsNullOrEmpty(manifestPath)) return false;
            string orig = manifestPath + ".orig";
            try
            {
                if (!File.Exists(orig)) return false;
                if (!IsSameManifestExceptTarget(manifestPath, orig)) return false;
                File.Copy(orig, manifestPath, true);
                File.Delete(orig);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// 判断两份清单是否"除目标条目的哈希行之外完全相同"（即 .orig 仍然对应当前这份清单）。
        /// 行数不同、目标条目位置不同、或任意其它行有差异都视为过期。
        /// </summary>
        private static bool IsSameManifestExceptTarget(string manifestPath, string origPath)
        {
            try
            {
                string[] cur = File.ReadAllLines(manifestPath, Utf8NoBom);
                string[] old = File.ReadAllLines(origPath, Utf8NoBom);
                if (cur.Length != old.Length) return false;

                int targetHashLine = -1;
                for (int i = 0; i + 1 < cur.Length; i += 2)
                {
                    if (string.Equals(cur[i].Trim(), ManagedEntry, StringComparison.OrdinalIgnoreCase))
                    {
                        targetHashLine = i + 1;
                        break;
                    }
                }

                for (int i = 0; i < cur.Length; i++)
                {
                    if (i == targetHashLine) continue;   // 目标哈希行允许不同
                    if (!string.Equals(cur[i], old[i], StringComparison.Ordinal)) return false;
                }
                return true;
            }
            catch { return false; }
        }

        // ============================== 只读体检 ==============================

        /// <summary>
        /// 逐条比对清单与磁盘实际 SHA256（只读，绝不写文件）。
        /// 清单不存在/读取失败时返回 Found=false 的报告；其余异常一律降级为空报告，不抛。
        /// 非法条目（绝对路径 / 含冒号 / 含 .. 段 / 越出 dataDir）只计数、绝不读取。
        /// </summary>
        internal static ManifestReport Inspect(string manifestPath, string dataDir)
        {
            var report = new ManifestReport { ManifestPath = manifestPath, DataDir = dataDir };
            try
            {
                if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath)) return report;

                string[] lines = File.ReadAllLines(manifestPath, Utf8NoBom);
                report.Found = true;
                report.OddTrailingLine = (lines.Length % 2) != 0;
                report.EntryCount = lines.Length / 2;

                for (int i = 0; i + 1 < lines.Length; i += 2)
                {
                    string rel = lines[i].Trim();
                    string expected = lines[i + 1].Trim();

                    if (!IsSafeRelativePath(rel))
                    {
                        report.InvalidCount++;
                        AddDetail(report.Invalid, rel + "（路径非法）");
                        continue;
                    }
                    if (!IsSha256Hex(expected))
                    {
                        report.InvalidCount++;
                        AddDetail(report.Invalid, rel + "（哈希格式非法）");
                        continue;
                    }

                    string full;
                    if (!TryResolveUnder(rel, dataDir, out full))
                    {
                        report.InvalidCount++;
                        AddDetail(report.Invalid, rel + "（越出基准目录）");
                        continue;
                    }

                    bool isTarget = string.Equals(rel, ManagedEntry, StringComparison.OrdinalIgnoreCase);
                    string actual = ComputeFileSha256(full);
                    if (actual == null)
                    {
                        report.UnreadableCount++;
                        AddDetail(report.Unreadable, rel);
                        if (isTarget) { report.TargetEntryPresent = true; report.TargetEntryHash = expected; }
                        continue;
                    }

                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        report.MismatchedCount++;
                        AddDetail(report.Mismatched, rel);
                    }

                    if (isTarget)
                    {
                        report.TargetEntryPresent = true;
                        report.TargetEntryHash = expected;
                        report.TargetEntryActualHash = actual;
                    }
                }
                return report;
            }
            catch
            {
                return report;
            }
        }

        // ============================== 工具函数 ==============================

        private static void AddDetail(List<string> list, string text)
        {
            if (list.Count < MaxDetailLines) list.Add(text);
        }

        /// <summary>路径必须是相对、无盘符/UNC、且不包含 .. 段（防止体检时读出游戏目录）。</summary>
        private static bool IsSafeRelativePath(string rel)
        {
            if (string.IsNullOrEmpty(rel)) return false;
            if (rel[0] == '/' || rel[0] == '\\') return false;                  // 已 rooted（含 UNC）
            if (rel.IndexOf(':') >= 0) return false;                              // 盘符/ADS
            string[] segs = rel.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) return false;
            foreach (string s in segs) if (s == "..") return false;
            return true;
        }

        /// <summary>把清单里的相对路径解析为绝对路径，并校验确实位于 dataDir 之下。</summary>
        private static bool TryResolveUnder(string rel, string dataDir, out string full)
        {
            full = null;
            try
            {
                if (string.IsNullOrEmpty(dataDir)) return false;
                string baseDir = Path.GetFullPath(dataDir);
                if (!baseDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    baseDir += Path.DirectorySeparatorChar;

                string candidate = Path.GetFullPath(Path.Combine(baseDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)) return false;
                full = candidate;
                return true;
            }
            catch { return false; }
        }

        private static bool IsSha256Hex(string s)
        {
            if (s == null || s.Length != 64) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }
    }
}
